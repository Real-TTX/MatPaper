using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MatPaper.Services.Ai;

/// <summary>
/// The calls to an OpenAI-compatible server (MatAi, or any other): <c>/chat/completions</c> and <c>/models</c>. Never throws for what the other side does:
/// every failure comes back as an <see cref="AiFailure"/>.
/// <para>
/// Servers differ in what they take: the name of the length cap, a temperature, a JSON schema. A refusal that names one of them is asked again without it, and
/// what worked is remembered per address and model. A schema that was taken proves nothing: some providers drop it without a word.
/// </para>
/// </summary>
public sealed partial class ChatCompletionsClient(IHttpClientFactory http, TimeProvider? clock = null)
{
    /// <summary>The named client: no redirects (the key would follow them), no timeout of its own, no logging of its requests.</summary>
    public const string HttpClientName = "MatPaper.Ai";

    /// <summary>MatAi's routing rules see these: "documents" can be sent to a model in the house.</summary>
    public const string Tags = "matpaper, documents";

    public const int MaxAnswerBytes = 256 * 1024;

    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(3);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Shape> _shapes = new(StringComparer.Ordinal);

    private enum AnswerFormat
    {
        Schema,
        Object,
        Free,
    }

    /// <summary>What a request looks like for one address and model.</summary>
    private sealed record Shape(string LengthCap, bool Temperature, AnswerFormat Format)
    {
        public static readonly Shape Full = new("max_tokens", true, AnswerFormat.Schema);

        /// <summary>The shape without what a refusal complains about, or null when it complains about something else.</summary>
        public Shape? Without(string complaint)
        {
            if (LengthCap == "max_tokens" && complaint.Contains("max_tokens", StringComparison.OrdinalIgnoreCase))
            {
                return this with { LengthCap = "max_completion_tokens" };
            }

            if (Temperature && complaint.Contains("temperature", StringComparison.OrdinalIgnoreCase))
            {
                return this with { Temperature = false };
            }

            return Format != AnswerFormat.Free && FormatWords().IsMatch(complaint) ? this with { Format = Format + 1 } : null;
        }
    }

    public async Task<AiResponse> CompleteAsync(AiEndpoint endpoint, AiRequest request, TimeSpan timeout, CancellationToken ct)
    {
        var place = endpoint.Url + "\n" + endpoint.Model;
        var shape = _shapes.GetValueOrDefault(place, Shape.Full);
        var retried = false;
        while (true)
        {
            var body = Body(endpoint.Model, request, shape).ToJsonString();
            var (response, raw) = await SendAsync(HttpMethod.Post, endpoint, "/chat/completions", body, timeout, ct);
            if (response.Ok)
            {
                _shapes[place] = shape;
                return Read(raw, response.Status);
            }

            if (response.Failure == AiFailure.Unreachable && !retried)
            {
                retried = true;
                await Task.Delay(RetryDelay, _clock, ct);
            }
            else if (response.Failure == AiFailure.Refused && shape.Without(raw) is { } simpler)
            {
                // every step takes something away, so this ends
                shape = simpler;
            }
            else
            {
                return response;
            }
        }
    }

    /// <summary>The names <c>GET /models</c> answers, sorted; null when the server does not say.</summary>
    public async Task<(IReadOnlyList<string>? Models, AiResponse Response)> ModelsAsync(AiEndpoint endpoint, TimeSpan timeout, CancellationToken ct)
    {
        var (response, raw) = await SendAsync(HttpMethod.Get, endpoint, "/models", null, timeout, ct);
        if (!response.Ok)
        {
            return (null, response);
        }

        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                return (data.EnumerateArray().Select(m => m.Text("id")).OfType<string>().Where(id => id.Length is > 0 and <= 200)
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).Take(500).ToList(), response);
            }
        }
        catch (JsonException)
        {
            // no list: the model is typed by hand
        }

        return (null, AiResponse.Failed(AiFailure.Unusable, response.Status));
    }

    private static JsonObject Body(string model, AiRequest request, Shape shape)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = new JsonArray(request.Messages.Select(m => (JsonNode)new JsonObject { ["role"] = m.Role, ["content"] = m.Content }).ToArray()),
            [shape.LengthCap] = request.MaxTokens,
        };
        if (shape.Temperature)
        {
            body["temperature"] = 0;
        }

        if (shape.Format == AnswerFormat.Schema)
        {
            body["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject { ["name"] = request.SchemaName, ["strict"] = true, ["schema"] = request.Schema.DeepClone() },
            };
        }
        else if (shape.Format == AnswerFormat.Object)
        {
            body["response_format"] = new JsonObject { ["type"] = "json_object" };
        }

        return body;
    }

    private async Task<(AiResponse Response, string Raw)> SendAsync(HttpMethod method, AiEndpoint endpoint, string path, string? body, TimeSpan timeout, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, endpoint.Url + path);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + endpoint.Key);
        request.Headers.TryAddWithoutValidation("X-MatAi-Tags", Tags);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            using var client = http.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            var status = (int)response.StatusCode;
            if (await ReadBodyAsync(response.Content, limit.Token) is not { } raw)
            {
                return (AiResponse.Failed(AiFailure.Unusable, status), string.Empty);
            }

            return (response.IsSuccessStatusCode ? new AiResponse { Status = status } : Refusal(response, status, raw), raw);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (AiResponse.Failed(AiFailure.Timeout), string.Empty);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return (AiResponse.Failed(AiFailure.Unreachable, detail: ex.Message), string.Empty);
        }
    }

    private AiResponse Refusal(HttpResponseMessage response, int status, string raw)
    {
        string? code = null, type = null, message = null;
        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("error", out var error))
            {
                (code, type) = (error.Text("code"), error.Text("type"));
                message = error.ValueKind == JsonValueKind.String ? error.GetString() : error.Text("message");
            }
        }
        catch (JsonException)
        {
            // a page of a proxy in between: the status says enough
        }

        var failure = status switch
        {
            401 => AiFailure.KeyRefused,
            403 => AiFailure.Forbidden,
            404 => AiFailure.NotFound,
            408 => AiFailure.Timeout,
            413 => AiFailure.TooLong,
            429 => code == "insufficient_quota" || type == "insufficient_quota" ? AiFailure.Quota : AiFailure.RateLimited,
            503 when code == "model_not_configured" => AiFailure.NotConfigured,
            >= 500 => AiFailure.Unreachable,
            400 or 422 when code == "context_length_exceeded" || TooLongWords().IsMatch(message ?? string.Empty) => AiFailure.TooLong,
            _ => AiFailure.Refused,
        };
        var after = response.Headers.RetryAfter;
        return AiResponse.Failed(failure, status, message, after?.Delta ?? (after?.Date is { } date ? date - _clock.GetUtcNow() : null));
    }

    private static AiResponse Read(string raw, int? status)
    {
        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0
                && choices[0].ValueKind == JsonValueKind.Object && choices[0].TryGetProperty("message", out var message)
                && ContentOf(message) is { } text && !string.IsNullOrWhiteSpace(text))
            {
                return new AiResponse { Text = text, Status = status };
            }
        }
        catch (JsonException)
        {
            // as unusable as an empty one
        }

        return AiResponse.Failed(AiFailure.Unusable, status);
    }

    /// <summary>The text of an answer: a string, or (some providers) a list of parts.</summary>
    private static string? ContentOf(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("content", out var content))
        {
            return null;
        }

        return content.ValueKind switch
        {
            JsonValueKind.String => content.GetString(),
            JsonValueKind.Array => string.Concat(content.EnumerateArray().Select(part => part.Text("text"))),
            _ => null,
        };
    }

    /// <summary>The body, or null when it is larger than any answer should be.</summary>
    private static async Task<string?> ReadBodyAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxAnswerBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    [GeneratedRegex("response_format|schema|json", RegexOptions.IgnoreCase)]
    private static partial Regex FormatWords();

    [GeneratedRegex(@"context[ _](?:length|window|size)|too long|too many tokens|maximum context", RegexOptions.IgnoreCase)]
    private static partial Regex TooLongWords();
}
