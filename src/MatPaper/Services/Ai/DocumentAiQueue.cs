using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using MatPaper.Configuration;

namespace MatPaper.Services.Ai;

/// <summary>
/// The documents MatAi is still to be asked about, one after the other (<see cref="DocumentAiService"/>). Only in memory: what waits when MatPaper stops is
/// not asked about, and the suggestions of the rules stand.
/// </summary>
public sealed class DocumentAiQueue(AppConfig config, IAiGateway gateway)
{
    /// <summary>A document whose turn fell into an outage comes again, but not for ever.</summary>
    private const int MaxTurns = 4;

    private const int MaxAnswers = 500;

    /// <summary>A pause nobody waits for in front of a page.</summary>
    private static readonly TimeSpan LongPause = TimeSpan.FromMinutes(2);

    private readonly Channel<long> _channel = Channel.CreateUnbounded<long>(new UnboundedChannelOptions { SingleReader = true });

    /// <summary>The documents in the channel and how many turns each has had.</summary>
    private readonly ConcurrentDictionary<long, int> _waiting = new();
    private readonly ConcurrentDictionary<long, (string Question, JsonElement Answer)> _answers = new();
    private readonly Lock _today = new();
    private DateOnly _day;
    private int _asked;
    private long _running;
    private int _turns;

    public ChannelReader<long> Reader => _channel.Reader;

    /// <summary>
    /// Offers a document whose recognition is done. Cheap and never waits: whether there is anything to ask is found out in the background, and nothing happens
    /// while the AI is switched off. The same question is not sent twice, unless a person asked for it (<paramref name="again"/>).
    /// </summary>
    public void Offer(long documentId, bool again = false)
    {
        if (!config.Ai.Enabled)
        {
            return;
        }

        if (again)
        {
            _answers.TryRemove(documentId, out _);
        }

        if (_waiting.TryAdd(documentId, 0))
        {
            _channel.Writer.TryWrite(documentId);
        }
    }

    /// <summary>
    /// True while suggestions for the document may still come, for the inbox that waits for them. False during a longer pause: nobody should look at a page that
    /// says "one moment" for an hour.
    /// </summary>
    public bool IsWaiting(long documentId)
        => (_waiting.ContainsKey(documentId) || Interlocked.Read(ref _running) == documentId)
            && config.Ai.Enabled && !(gateway.Status.PausedUntilUtc - DateTime.UtcNow > LongPause);

    /// <summary>The worker takes a document. Offered again from here on, it gets another turn.</summary>
    public void Begin(long documentId)
    {
        Interlocked.Exchange(ref _running, documentId);
        _waiting.TryRemove(documentId, out _turns);
    }

    /// <summary>The worker is done with it; <paramref name="later"/>: the server had no time, the document goes to the end of the queue.</summary>
    public void End(long documentId, bool later)
    {
        if (later && _turns + 1 < MaxTurns && _waiting.TryAdd(documentId, _turns + 1))
        {
            _channel.Writer.TryWrite(documentId);
        }

        Interlocked.Exchange(ref _running, 0);
    }

    /// <summary>The answer to the very same question about the document (<see cref="DocumentAiAdvisor.FingerprintOf"/>), or null.</summary>
    public JsonElement? AnswerTo(long documentId, string question)
        => _answers.TryGetValue(documentId, out var known) && known.Question == question ? known.Answer : null;

    public void Remember(long documentId, string question, JsonElement answer)
    {
        if (_answers.Count >= MaxAnswers)
        {
            _answers.Clear();
        }

        _answers[documentId] = (question, answer);
    }

    /// <summary>The documents asked about today (UTC, since the start).</summary>
    public int AskedToday
    {
        get
        {
            lock (_today)
            {
                return _day == Today ? _asked : 0;
            }
        }
    }

    /// <summary>True when the day's limit (<see cref="AiConfig.DailyDocuments"/>) is used up.</summary>
    public bool IsDayFull => config.Ai.DailyDocuments is > 0 and var limit && AskedToday >= limit;

    public void CountToday()
    {
        lock (_today)
        {
            (_day, _asked) = (Today, _day == Today ? _asked + 1 : 1);
        }
    }

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);
}
