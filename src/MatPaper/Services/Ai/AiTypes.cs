using System.Text.Json;
using System.Text.Json.Nodes;

namespace MatPaper.Services.Ai;

// The classes that carry a prompt, an answer or a key are no records on purpose: a record prints its values when somebody logs it.

/// <summary>One message to a model: <c>system</c>, <c>user</c> or <c>assistant</c>.</summary>
public sealed class AiMessage(string role, string content)
{
    public string Role { get; } = role;

    public string Content { get; } = content;

    public static AiMessage System(string text) => new("system", text);

    public static AiMessage User(string text) => new("user", text);

    public static AiMessage Assistant(string text) => new("assistant", text);
}

/// <summary>What is asked of the model: the answer is one JSON object that follows <see cref="Schema"/>.</summary>
public sealed class AiRequest
{
    public required IReadOnlyList<AiMessage> Messages { get; init; }

    /// <summary>Goes along where the provider takes one. Many ignore it in silence, so the prompt says it as well and the answer is checked in any case.</summary>
    public required JsonObject Schema { get; init; }

    public string SchemaName { get; init; } = "answer";

    /// <summary>Generous: a model that thinks first spends its thoughts from the same budget.</summary>
    public int MaxTokens { get; init; } = 3000;
}

/// <summary>Why there is no answer.</summary>
public enum AiFailure
{
    None,

    /// <summary>Not connected, or switched off: nothing was sent.</summary>
    Off,

    /// <summary>Nothing was sent: the last answers said to wait.</summary>
    Paused,

    /// <summary>The network, or an error of the server (5xx).</summary>
    Unreachable,
    Timeout,

    /// <summary>401.</summary>
    KeyRefused,

    /// <summary>403: the model, or a policy of MatAi.</summary>
    Forbidden,

    /// <summary>404: no such model, or the address is wrong.</summary>
    NotFound,

    /// <summary>A MatAi whose model has no provider yet.</summary>
    NotConfigured,

    /// <summary>429 for now.</summary>
    RateLimited,

    /// <summary>429 until the budget is raised or the month is over.</summary>
    Quota,

    /// <summary>The text does not fit into the model.</summary>
    TooLong,

    /// <summary>Another refusal (400, 422, a redirect).</summary>
    Refused,

    /// <summary>An answer without the JSON object that was asked for.</summary>
    Unusable,
}

/// <summary>The answer, or why there is none. <see cref="Detail"/> are words of the other side: never logged, shortened and encoded where they are shown.</summary>
public sealed class AiResponse
{
    public AiFailure Failure { get; init; }

    public bool Ok => Failure == AiFailure.None;

    public string? Text { get; init; }

    /// <summary>The object read from <see cref="Text"/>.</summary>
    public JsonElement? Json { get; init; }

    public int? Status { get; init; }

    public string? Detail { get; init; }

    public TimeSpan? RetryAfter { get; init; }

    public static AiResponse Failed(AiFailure failure, int? status = null, string? detail = null, TimeSpan? retryAfter = null)
        => new() { Failure = failure, Status = status, Detail = detail, RetryAfter = retryAfter };
}

/// <summary>Where a call goes. Only the gateway makes one, so the key stays between the store and the request.</summary>
public sealed class AiEndpoint(string url, string key, string model)
{
    /// <summary>Without a slash at the end; <c>/chat/completions</c> is put behind it.</summary>
    public string Url { get; } = url;

    public string Key { get; } = key;

    public string Model { get; } = model;
}
