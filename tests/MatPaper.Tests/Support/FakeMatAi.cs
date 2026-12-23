using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MatPaper.Configuration;
using MatPaper.Platform;
using MatPaper.Services.Ai;
using MatPlatform;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MatPaper.Tests.Support;

/// <summary>What the fake received. <see cref="Body"/> is null for a GET.</summary>
public sealed record AiCall(string Method, string Url, string? Authorization, string? Tags, JsonObject? Body)
{
    /// <summary>How the answer was asked for: <c>json_schema</c>, <c>json_object</c> or null.</summary>
    public string? Format => (string?)Body?["response_format"]?["type"];

    public string System => (string)Body!["messages"]![0]!["content"]!;

    public string Question => (string)Body!["messages"]![1]!["content"]!;
}

/// <summary>
/// MatAi in memory: answers <c>/chat/completions</c> with what was queued (<see cref="Say(object)"/>, <see cref="Refuse"/>, <see cref="Fail"/>), else with
/// <see cref="Otherwise"/>, and <c>/models</c> with <see cref="Models"/>. Every request is kept in <see cref="Calls"/>.
/// </summary>
public sealed class FakeMatAi : HttpMessageHandler, IHttpClientFactory
{
    private readonly Queue<Func<CancellationToken, Task<HttpResponseMessage>>> _answers = new();
    private readonly Lock _lock = new();

    public List<AiCall> Calls { get; } = [];

    /// <summary>The questions among <see cref="Calls"/>.</summary>
    public IReadOnlyList<AiCall> Questions => Calls.Where(c => c.Body is not null).ToList();

    public string[] Models { get; set; } = ["default", "house/llama"];

    /// <summary>The answer when nothing is queued: the text of the model.</summary>
    public string Otherwise { get; set; } = "{}";

    /// <summary>Runs before each answer is given: what a person does in the meantime.</summary>
    public Func<Task>? Meanwhile { get; set; }

    public void Reset()
    {
        _answers.Clear();
        Calls.Clear();
        (Models, Otherwise, Meanwhile) = (["default", "house/llama"], "{}", null);
    }

    public FakeMatAi Say(string text)
    {
        _answers.Enqueue(_ => Task.FromResult(Completion(text)));
        return this;
    }

    public FakeMatAi Say(object answer) => Say(JsonSerializer.Serialize(answer));

    public FakeMatAi Refuse(int status, string? code = null, string message = "no", TimeSpan? retryAfter = null, string? type = null)
        => Raw(status, JsonSerializer.Serialize(new { error = new { message, type, param = (string?)null, code } }), retryAfter);

    public FakeMatAi Raw(int status, string body, TimeSpan? retryAfter = null)
    {
        _answers.Enqueue(_ =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            response.Headers.RetryAfter = retryAfter is { } wait ? new(wait) : null;
            return Task.FromResult(response);
        });
        return this;
    }

    /// <summary>No connection.</summary>
    public FakeMatAi Fail()
    {
        _answers.Enqueue(_ => throw new HttpRequestException("connection refused"));
        return this;
    }

    /// <summary>No answer until the caller gives up.</summary>
    public FakeMatAi Hang()
    {
        _answers.Enqueue(async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        });
        return this;
    }

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : (JsonObject)JsonNode.Parse(await request.Content.ReadAsStringAsync(ct))!;
        Func<CancellationToken, Task<HttpResponseMessage>>? answer;
        lock (_lock)
        {
            Calls.Add(new AiCall(request.Method.Method, request.RequestUri!.ToString(), Header(request, "Authorization"), Header(request, "X-MatAi-Tags"), body));
            if (body is null)
            {
                return Json(new { @object = "list", data = Models.Select(id => new { id }) });
            }

            _answers.TryDequeue(out answer);
        }

        if (Meanwhile is not null)
        {
            await Meanwhile();
        }

        return answer is null ? Completion(Otherwise) : await answer(ct);
    }

    private static string? Header(HttpRequestMessage request, string name) => request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

    private static HttpResponseMessage Completion(string text)
        => Json(new { id = "x", choices = new[] { new { index = 0, message = new { role = "assistant", content = text }, finish_reason = "stop" } } });

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
}

/// <summary>A clock on which every wait is over at once: it jumps to the end of it.</summary>
public sealed class JumpingClock : TimeProvider
{
    private readonly Lock _lock = new();
    private DateTimeOffset _now = new(2026, 12, 23, 8, 0, 0, TimeSpan.Zero);

    public List<TimeSpan> Waits { get; } = [];

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            return _now;
        }
    }

    public void Advance(TimeSpan time)
    {
        lock (_lock)
        {
            _now += time;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (dueTime != Timeout.InfiniteTimeSpan)
        {
            lock (_lock)
            {
                Waits.Add(dueTime);
                _now += dueTime;
            }

            ThreadPool.QueueUserWorkItem(_ => callback(state));
        }

        return new Timer();
    }

    private sealed class Timer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>Keeps what is logged, with the exceptions, for the tests that look for what must never be there.</summary>
public sealed class LogRecorder : ILoggerProvider
{
    private readonly StringWriter _lines = new();

    public string Text
    {
        get
        {
            lock (_lines)
            {
                return _lines.ToString();
            }
        }
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this);

    public void Dispose()
    {
    }

    private sealed class Logger(LogRecorder owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (owner._lines)
            {
                owner._lines.WriteLine(formatter(state, exception));
                owner._lines.WriteLine(exception?.ToString());
            }
        }
    }
}

/// <summary>The gateway on its own, without the app and the database: connected by hand to a <see cref="FakeMatAi"/> and switched on.</summary>
public sealed class AiBench : IDisposable
{
    public const string Url = "https://ai.test/v1";
    public const string Key = "sk-test-0123456789";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matpaper-ai-" + Guid.NewGuid().ToString("N"));
    private readonly ServiceProvider _services;

    public AiBench(params (string Name, string Value)[] variables)
    {
        Directory.CreateDirectory(_folder);
        Config.Ai = new AiConfig { Enabled = true, Url = Url };
        Keys = new AiKeyStore(new EphemeralDataProtectionProvider(), _folder);
        Keys.Save(Url, Key);
        var app = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        app.Configuration.AddInMemoryCollection(variables.ToDictionary(v => v.Name, v => (string?)v.Value));
        app.Services.AddDataProtection();
        app.AddMatPlatform<PaperPlatform>(PaperPlatform.Describe);
        _services = app.Services.BuildServiceProvider();
        Gateway = new MatAiGateway(Config, _services.GetRequiredService<MatBindings>(), Keys, new ChatCompletionsClient(Ai, Clock), new LoggerFactory([Log]).CreateLogger<MatAiGateway>(), Clock);
    }

    public AppConfig Config { get; } = new();
    public FakeMatAi Ai { get; } = new();
    public JumpingClock Clock { get; } = new();
    public LogRecorder Log { get; } = new();
    public AiKeyStore Keys { get; }
    public MatAiGateway Gateway { get; }

    public static AiRequest Question(string text = "How much?") => new()
    {
        Messages = [AiMessage.System("Answer with JSON."), AiMessage.User(text)],
        Schema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["amount"] = new JsonObject { ["type"] = "string" } } },
        SchemaName = "document_facts",
    };

    public Task<AiResponse> AskAsync(string text = "How much?") => Gateway.AskAsync(Question(text), CancellationToken.None);

    public void Dispose()
    {
        _services.Dispose();
        Directory.Delete(_folder, recursive: true);
    }
}
