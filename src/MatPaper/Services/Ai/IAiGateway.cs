namespace MatPaper.Services.Ai;

/// <summary>Who set the connection to MatAi.</summary>
public enum AiConnectionSource
{
    None,

    /// <summary>The variables <c>MATAI_URL</c>, <c>MATAI_KEY</c>, <c>MATAI_MODEL</c> (Mattiverse, or the compose file): shown read-only.</summary>
    Variables,

    /// <summary>An administrator, on System › App connections.</summary>
    ByHand,
}

/// <summary>The connection as a page may show it: never with the key.</summary>
public sealed record AiConnection(AiConnectionSource Source, string? Url, string? Model, AiKeyState Key)
{
    /// <summary>An address and its key: questions can be asked.</summary>
    public bool IsComplete => Source != AiConnectionSource.None;
}

/// <summary>What went wrong last. <see cref="Detail"/> are the words of the other side, shortened; <see cref="IsOver"/>: an answer came after it.</summary>
public sealed record AiProblem(AiFailure Failure, int? Status, string? Detail, DateTime AtUtc, bool IsOver = false);

/// <summary>How the connection is doing: the last failure, and until when nothing is asked.</summary>
public sealed record AiGatewayStatus(AiProblem? Problem, DateTime? PausedUntilUtc);

/// <summary>
/// The one way to a model: MatAi, or any other OpenAI-compatible server. Off until an administrator switches it on, also when the variables of MatAi are set.
/// Failures come back as answers, and a server that fails is left alone for a while.
/// </summary>
public interface IAiGateway
{
    AiConnection Connection { get; }

    /// <summary>Switched on and connected. True during a pause as well.</summary>
    bool IsAvailable { get; }

    AiGatewayStatus Status { get; }

    /// <summary>The models the server named at the last test; empty when there was none, or the address is another one now.</summary>
    IReadOnlyList<string> Models { get; }

    /// <summary>Asks the model for one JSON object (<see cref="AiResponse.Json"/>); sends nothing while the AI is off or paused.</summary>
    Task<AiResponse> AskAsync(AiRequest request, CancellationToken ct);

    /// <summary>
    /// The button of an administrator: reads the list of models and asks for a word, also while the AI is off or paused. No document is sent. A good answer ends
    /// a pause.
    /// </summary>
    Task<AiResponse> TestAsync(CancellationToken ct);

    /// <summary>The settings changed: forgets the failures and the pause.</summary>
    void Reset();

    /// <summary>Comes back when no pause is left.</summary>
    Task ResumedAsync(CancellationToken ct);
}
