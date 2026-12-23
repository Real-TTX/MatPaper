using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using MatPaper.Configuration;
using MatPlatform;

namespace MatPaper.Services.Ai;

/// <inheritdoc cref="IAiGateway"/>
/// <remarks>The variables win over what was entered by hand, as everywhere in the Mat apps. A key entered by hand only ever goes to the address it was entered for.</remarks>
public sealed class MatAiGateway(
    AppConfig config,
    MatBindings bindings,
    AiKeyStore keys,
    ChatCompletionsClient client,
    ILogger<MatAiGateway> logger,
    TimeProvider? clock = null) : IAiGateway
{
    /// <summary>Failures in a row after which the server is left alone.</summary>
    public const int FailuresBeforePause = 3;

    public static readonly TimeSpan ShortPause = TimeSpan.FromMinutes(10);

    /// <summary>For what does not go away by itself: a refused key, an unknown model, a used-up budget.</summary>
    public static readonly TimeSpan LongPause = TimeSpan.FromHours(1);

    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan UsualWait = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ModelsTimeout = TimeSpan.FromSeconds(20);

    private const int MaxDetail = 300;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private AiGatewayStatus _status = new(null, null);
    private (string Url, IReadOnlyList<string> Names) _models = (string.Empty, []);
    private TaskCompletionSource _reset = NewSignal();
    private int _failures;

    /// <summary>Counts the settings: an answer that was asked for under the old ones says nothing about the new ones.</summary>
    private int _version;

    public AiConnection Connection
    {
        get
        {
            var variables = bindings.FromVariables(MatCapabilities.AiOpenAi);
            if (variables.IsBound)
            {
                return new AiConnection(AiConnectionSource.Variables, variables.Url, variables["model"] ?? AiConfig.DefaultModel, AiKeyState.Saved);
            }

            var own = config.Ai;
            var state = keys.State;
            return new AiConnection(keys.KeyFor(own.Url) is null ? AiConnectionSource.None : AiConnectionSource.ByHand, own.Url, own.Model, state);
        }
    }

    public bool IsAvailable => config.Ai.Enabled && Endpoint() is not null;

    public AiGatewayStatus Status
    {
        get
        {
            lock (_lock)
            {
                return _status.PausedUntilUtc <= Now ? _status with { PausedUntilUtc = null } : _status;
            }
        }
    }

    public IReadOnlyList<string> Models
    {
        get
        {
            var url = Connection.Url;
            lock (_lock)
            {
                return _models.Url == url ? _models.Names : [];
            }
        }
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    /// <summary>
    /// The address as it is kept: with a scheme, <c>/v1</c> when it names no path, without a slash at the end. Null when it is no address, or carries a user, a
    /// query or a fragment.
    /// </summary>
    public static string? NormalizeUrl(string? input)
    {
        var text = (input ?? string.Empty).Trim();
        if (text.Length > 0 && !text.Contains("://", StringComparison.Ordinal))
        {
            text = "https://" + text;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || uri.Host.Length == 0 || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            return null;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^"/chat/completions".Length];
        }

        return uri.GetLeftPart(UriPartial.Authority) + (path.Length == 0 ? "/v1" : path);
    }

    /// <summary>True when the text of the documents and the key would cross the internet for everybody to read: http to a host that is not in the house.</summary>
    public static bool IsOpenToTheWorld(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp || uri.IsLoopback)
        {
            return false;
        }

        if (!IPAddress.TryParse(uri.IdnHost, out var address))
        {
            // a name without a dot (a container, a machine) or of a network at home
            return uri.Host.Contains('.') && !HomeNames.Any(end => uri.Host.EndsWith(end, StringComparison.OrdinalIgnoreCase));
        }

        var b = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetworkV6
            ? !address.IsIPv6UniqueLocal && !address.IsIPv6LinkLocal
            : !(b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 100 && b[1] is >= 64 and <= 127));
    }

    private static readonly string[] HomeNames = [".local", ".lan", ".home", ".internal", ".home.arpa", ".fritz.box"];

    public async Task<AiResponse> AskAsync(AiRequest request, CancellationToken ct)
    {
        if (!config.Ai.Enabled || Endpoint() is not { } endpoint)
        {
            return AiResponse.Failed(AiFailure.Off);
        }

        if (Status.PausedUntilUtc is not null)
        {
            return AiResponse.Failed(AiFailure.Paused);
        }

        var version = Volatile.Read(ref _version);
        var response = await AskAsync(endpoint, request, ct);
        Record(response, endpoint, version);
        return response;
    }

    public async Task<AiResponse> TestAsync(CancellationToken ct)
    {
        if (Endpoint() is not { } endpoint)
        {
            return AiResponse.Failed(AiFailure.Off);
        }

        var version = Volatile.Read(ref _version);
        var (models, _) = await client.ModelsAsync(endpoint, ModelsTimeout, ct);
        var response = await AskAsync(endpoint, TestRequest(), ct);
        if (response.Ok)
        {
            Reset();
            version = Volatile.Read(ref _version);
        }

        Record(response, endpoint, version);
        lock (_lock)
        {
            _models = (endpoint.Url, models ?? []);
        }

        return response;
    }

    public void Reset()
    {
        TaskCompletionSource waiting;
        lock (_lock)
        {
            _version++;
            _failures = 0;
            _status = new AiGatewayStatus(null, null);
            (waiting, _reset) = (_reset, NewSignal());
        }

        waiting.SetResult();
    }

    public async Task ResumedAsync(CancellationToken ct)
    {
        while (true)
        {
            TimeSpan left;
            Task reset;
            lock (_lock)
            {
                if (_status.PausedUntilUtc is not { } until || until <= Now)
                {
                    return;
                }

                (left, reset) = (until - Now, _reset.Task);
            }

            try
            {
                await reset.WaitAsync(left, _clock, ct);
            }
            catch (TimeoutException)
            {
                // the pause is over
            }
        }
    }

    /// <summary>Asks, and once more when the answer holds no JSON object. After that the answer is given up.</summary>
    private async Task<AiResponse> AskAsync(AiEndpoint endpoint, AiRequest request, CancellationToken ct)
    {
        var properties = ((JsonObject)request.Schema["properties"]!).Select(p => p.Key).ToList();
        var response = await client.CompleteAsync(endpoint, request, config.Ai.Timeout, ct);
        if (response.Ok && LenientJson.Find(response.Text, properties) is null)
        {
            var again = new AiRequest
            {
                Messages = [.. request.Messages, AiMessage.Assistant(Shorten(response.Text, 2000)!), AiMessage.User("That was not usable. Answer with the JSON object only, nothing else.")],
                Schema = request.Schema,
                SchemaName = request.SchemaName,
                MaxTokens = request.MaxTokens,
            };
            response = await client.CompleteAsync(endpoint, again, config.Ai.Timeout, ct);
        }

        if (!response.Ok)
        {
            return AiResponse.Failed(response.Failure, response.Status, Shorten(response.Detail?.Replace(endpoint.Key, "***", StringComparison.Ordinal), MaxDetail), response.RetryAfter);
        }

        return LenientJson.Find(response.Text, properties) is { } json
            ? new AiResponse { Text = response.Text, Json = json, Status = response.Status }
            : AiResponse.Failed(AiFailure.Unusable, response.Status);
    }

    private AiEndpoint? Endpoint()
    {
        var variables = bindings.FromVariables(MatCapabilities.AiOpenAi);
        if (variables.IsBound)
        {
            return new AiEndpoint(variables.Url!, variables.Key!, variables["model"] ?? AiConfig.DefaultModel);
        }

        return config.Ai is { Url: { Length: > 0 } url } own && keys.KeyFor(url) is { } key
            ? new AiEndpoint(url, key, string.IsNullOrWhiteSpace(own.Model) ? AiConfig.DefaultModel : own.Model)
            : null;
    }

    private void Record(AiResponse response, AiEndpoint endpoint, int version)
    {
        TimeSpan pause;
        lock (_lock)
        {
            if (version != _version)
            {
                return;
            }

            if (response.Ok)
            {
                _failures = 0;
                _status = _status with { Problem = _status.Problem is { } last ? last with { IsOver = true } : null };
                return;
            }

            pause = response.Failure switch
            {
                AiFailure.KeyRefused or AiFailure.Forbidden or AiFailure.NotFound or AiFailure.NotConfigured or AiFailure.Quota => LongPause,
                AiFailure.RateLimited => Clamp(response.RetryAfter ?? UsualWait),
                AiFailure.Unreachable or AiFailure.Timeout => ++_failures >= FailuresBeforePause ? ShortPause : LongestWait,
                // a refusal may be the fault of one document (a filter of the provider): only several in a row are one of the settings
                AiFailure.Refused when ++_failures >= FailuresBeforePause => ShortPause,
                _ => TimeSpan.Zero,
            };
            _status = _status with
            {
                Problem = new AiProblem(response.Failure, response.Status, response.Detail, Now),
                PausedUntilUtc = pause > TimeSpan.Zero ? Now + pause : _status.PausedUntilUtc,
            };
        }

        // the status and nothing of what was sent or answered: a provider may repeat the document in its error text
        logger.LogWarning("{Url} gave no answer: {Failure} (HTTP {Status}), pause {Pause}", endpoint.Url, response.Failure, response.Status, pause);
    }

    private static TimeSpan Clamp(TimeSpan wait) => wait < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : wait > LongestWait ? LongestWait : wait;

    private static string? Shorten(string? text, int max) => text is null || text.Length <= max ? text : text[..max] + "…";

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static AiRequest TestRequest() => new()
    {
        Messages =
        [
            AiMessage.System("You test a connection. Answer with exactly one JSON object and nothing else: {\"ok\": true}"),
            AiMessage.User("Are you there?"),
        ],
        Schema = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray("ok"),
            ["properties"] = new JsonObject { ["ok"] = new JsonObject { ["type"] = "boolean" } },
        },
        SchemaName = "connection_test",
    };
}
