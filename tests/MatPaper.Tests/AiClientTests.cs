using System.Text.Json.Nodes;
using MatPaper.Configuration;
using MatPaper.Services.Ai;
using MatPaper.Tests.Support;
using Microsoft.AspNetCore.DataProtection;

namespace MatPaper.Tests;

/// <summary>
/// The way to a model (no database, no network): what is sent and to whom, what happens when a server refuses a part of the request, answers nonsense or is
/// down, and that the key goes nowhere else.
/// </summary>
public sealed class AiClientTests : IDisposable
{
    private readonly AiBench _bench = new();

    private FakeMatAi Ai => _bench.Ai;

    public void Dispose() => _bench.Dispose();

    [Fact]
    public async Task A_question_goes_to_the_address_with_the_key_the_tags_and_the_schema()
    {
        Ai.Say(new { amount = "12.50" });

        var response = await _bench.AskAsync();

        Assert.True(response.Ok);
        Assert.Equal("12.50", response.Json!.Value.Text("amount"));
        var call = Assert.Single(Ai.Calls);
        Assert.Equal(("POST", "https://ai.test/v1/chat/completions"), (call.Method, call.Url));
        Assert.Equal("Bearer " + AiBench.Key, call.Authorization);
        Assert.Equal("matpaper, documents", call.Tags);
        Assert.Equal("default", (string?)call.Body!["model"]);
        Assert.Equal(0, (int?)call.Body["temperature"]);
        Assert.Equal("json_schema", call.Format);
        Assert.Equal("document_facts", (string?)call.Body["response_format"]!["json_schema"]!["name"]);
        Assert.True((bool?)call.Body["response_format"]!["json_schema"]!["strict"]);
        Assert.Null(call.Body["stream"]);
    }

    [Fact]
    public async Task Switched_off_or_not_connected_nothing_is_sent()
    {
        _bench.Config.Ai.Enabled = false;
        Assert.False(_bench.Gateway.IsAvailable);
        Assert.Equal(AiFailure.Off, (await _bench.AskAsync()).Failure);

        _bench.Config.Ai.Enabled = true;
        _bench.Keys.Delete();
        Assert.False(_bench.Gateway.IsAvailable);
        Assert.Equal(AiFailure.Off, (await _bench.AskAsync()).Failure);
        Assert.Equal(AiFailure.Off, (await _bench.Gateway.TestAsync(CancellationToken.None)).Failure);

        Assert.Empty(Ai.Calls);
    }

    [Fact]
    public async Task The_variables_win_over_what_was_entered_and_do_not_switch_it_on()
    {
        using var bench = new AiBench(("MATAI_URL", "https://matai.test/v1/"), ("MATAI_KEY", "from-variables"), ("MATAI_MODEL", "house/llama"));
        bench.Config.Ai.Enabled = false;
        Assert.Equal((AiConnectionSource.Variables, "https://matai.test/v1", "house/llama"), (bench.Gateway.Connection.Source, bench.Gateway.Connection.Url, bench.Gateway.Connection.Model));
        Assert.Equal(AiFailure.Off, (await bench.AskAsync()).Failure);
        Assert.Empty(bench.Ai.Calls);

        bench.Config.Ai.Enabled = true;
        await bench.AskAsync();
        Assert.All(bench.Ai.Calls, call =>
        {
            Assert.Equal(("https://matai.test/v1/chat/completions", "Bearer from-variables"), (call.Url, call.Authorization));
            Assert.Equal("house/llama", (string?)call.Body!["model"]);
        });
    }

    [Fact]
    public async Task A_refused_schema_becomes_a_json_object_and_then_no_format_and_the_shape_is_remembered()
    {
        Ai.Refuse(400, message: "Unknown parameter: response_format.json_schema").Refuse(422, message: "'response_format' is not supported").Say(new { amount = "1.00" });

        Assert.True((await _bench.AskAsync()).Ok);
        Assert.Equal(["json_schema", "json_object", null], Ai.Calls.Select(c => c.Format));

        Ai.Say(new { amount = "2.00" });
        Assert.True((await _bench.AskAsync()).Ok);
        Assert.Null(Ai.Calls[^1].Format);
        Assert.Equal(4, Ai.Calls.Count);
    }

    [Fact]
    public async Task The_other_name_of_the_length_and_a_refused_temperature_are_tried_as_well()
    {
        Ai.Refuse(400, message: "Unsupported parameter: 'max_tokens'. Use 'max_completion_tokens' instead.").Refuse(400, message: "'temperature' does not support 0").Say(new { amount = "1.00" });

        Assert.True((await _bench.AskAsync()).Ok);
        var last = Ai.Calls[^1].Body!;
        Assert.Equal(3000, (int?)last["max_completion_tokens"]);
        Assert.Null(last["max_tokens"]);
        Assert.Null(last["temperature"]);
        Assert.Equal("json_schema", Ai.Calls[^1].Format);
    }

    [Theory]
    [InlineData("```json\n{\"amount\": \"7.00\"}\n```")]
    [InlineData("Here you are:\n{\"amount\": \"7.00\",} // done")]
    [InlineData("<think>maybe {this} or {\"x\": 1}</think>{\"amount\": \"7.00\"}")]
    [InlineData("{\"answer\": {\"amount\": \"7.00\"}}")]
    public async Task An_answer_with_something_around_it_is_read(string text)
    {
        Ai.Say(text);
        Assert.Equal("7.00", (await _bench.AskAsync()).Json!.Value.Text("amount"));
        Assert.Single(Ai.Calls);
    }

    [Theory]
    [InlineData("I cannot help with that.")]
    [InlineData("{\"amount\": \"7.00\"")]
    [InlineData("{\"something\": \"else\"}")]
    [InlineData("[1, 2, 3]")]
    [InlineData("")]
    public async Task An_answer_without_the_object_is_asked_for_once_more_and_then_given_up(string text)
    {
        Ai.Otherwise = text;
        var response = await _bench.AskAsync();
        Assert.Equal(AiFailure.Unusable, response.Failure);
        Assert.Null(response.Json);
        Assert.InRange(Ai.Calls.Count, 1, 2);
        Assert.Null(_bench.Gateway.Status.PausedUntilUtc);
        Assert.Equal(AiFailure.Unusable, _bench.Gateway.Status.Problem!.Failure);

        Ai.Say(text.Length == 0 ? "nothing" : text).Say(new { amount = "8.00" });
        Assert.True((await _bench.AskAsync()).Ok);
        Assert.True(_bench.Gateway.Status.Problem!.IsOver);
    }

    [Fact]
    public void Braces_without_end_are_given_up_quickly()
    {
        Assert.Null(LenientJson.Find(new string('{', 50_000), ["amount"]));
        Assert.Null(LenientJson.Find(string.Concat(Enumerable.Repeat("{\"a\":", 10_000)), ["amount"]));
        Assert.Null(LenientJson.Find("{\"amount\": 1}" + new string(' ', 100_000), ["amount"]));
    }

    [Fact]
    public async Task An_answer_larger_than_any_should_be_is_not_read()
    {
        Ai.Raw(200, new string('x', ChatCompletionsClient.MaxAnswerBytes + 1));
        Assert.Equal(AiFailure.Unusable, (await _bench.AskAsync()).Failure);
    }

    [Theory]
    [InlineData(401, "invalid_api_key", AiFailure.KeyRefused)]
    [InlineData(403, "model_not_allowed", AiFailure.Forbidden)]
    [InlineData(404, "model_not_found", AiFailure.NotFound)]
    [InlineData(503, "model_not_configured", AiFailure.NotConfigured)]
    [InlineData(429, "insufficient_quota", AiFailure.Quota)]
    public async Task What_does_not_go_away_by_itself_pauses_for_an_hour_or_until_the_settings_are_saved(int status, string code, AiFailure failure)
    {
        Ai.Refuse(status, code);

        var response = await _bench.AskAsync();
        Assert.Equal((failure, status), (response.Failure, response.Status));
        Assert.Equal(_bench.Clock.GetUtcNow().UtcDateTime + MatAiGateway.LongPause, _bench.Gateway.Status.PausedUntilUtc);
        Assert.Equal((failure, false), (_bench.Gateway.Status.Problem!.Failure, _bench.Gateway.Status.Problem.IsOver));

        Assert.Equal(AiFailure.Paused, (await _bench.AskAsync()).Failure);
        Assert.Single(Ai.Calls);

        var resumed = _bench.Gateway.ResumedAsync(CancellationToken.None);
        _bench.Gateway.Reset();
        await resumed.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(_bench.Gateway.Status.Problem);
        Ai.Say(new { amount = "1.00" });
        Assert.True((await _bench.AskAsync()).Ok);
    }

    [Theory]
    [InlineData(5, 5)]
    [InlineData(3600, 60)]
    [InlineData(null, 20)]
    public async Task Too_many_questions_wait_as_long_as_the_server_says_but_not_for_ever(int? retryAfter, int waits)
    {
        Ai.Refuse(429, "rate_limit_exceeded", retryAfter: retryAfter is { } seconds ? TimeSpan.FromSeconds(seconds) : null);

        Assert.Equal(AiFailure.RateLimited, (await _bench.AskAsync()).Failure);
        Assert.Equal(_bench.Clock.GetUtcNow().UtcDateTime.AddSeconds(waits), _bench.Gateway.Status.PausedUntilUtc);

        await _bench.Gateway.ResumedAsync(CancellationToken.None);
        Assert.Null(_bench.Gateway.Status.PausedUntilUtc);
    }

    [Fact]
    public async Task A_server_that_is_down_is_tried_once_more_and_left_alone_after_three_failures()
    {
        for (var i = 1; i <= MatAiGateway.FailuresBeforePause; i++)
        {
            Ai.Fail().Refuse(502, "upstream_error");
            Assert.Equal(AiFailure.Unreachable, (await _bench.AskAsync()).Failure);
            Assert.Equal(2 * i, Ai.Calls.Count);
            var pause = _bench.Gateway.Status.PausedUntilUtc - _bench.Clock.GetUtcNow().UtcDateTime;
            Assert.Equal(i == MatAiGateway.FailuresBeforePause ? MatAiGateway.ShortPause : TimeSpan.FromMinutes(1), pause);
            await _bench.Gateway.ResumedAsync(CancellationToken.None);
        }

        // after the pause one failure is enough for the next one, one answer ends it
        Ai.Refuse(500).Refuse(500);
        await _bench.AskAsync();
        Assert.Equal(MatAiGateway.ShortPause, _bench.Gateway.Status.PausedUntilUtc - _bench.Clock.GetUtcNow().UtcDateTime);
        await _bench.Gateway.ResumedAsync(CancellationToken.None);
        Ai.Fail().Say(new { amount = "1.00" });
        Assert.True((await _bench.AskAsync()).Ok);
        Assert.Null(_bench.Gateway.Status.PausedUntilUtc);
    }

    [Fact]
    public async Task One_refused_question_pauses_nothing_three_in_a_row_do()
    {
        Ai.Refuse(400, message: "content policy").Refuse(400, message: "content policy").Say(new { amount = "1.00" });
        Assert.Equal(AiFailure.Refused, (await _bench.AskAsync()).Failure);
        Assert.Equal(AiFailure.Refused, (await _bench.AskAsync()).Failure);
        Assert.Null(_bench.Gateway.Status.PausedUntilUtc);
        Assert.True((await _bench.AskAsync()).Ok);

        Ai.Refuse(400).Refuse(400).Refuse(400);
        await _bench.AskAsync();
        await _bench.AskAsync();
        Assert.Null(_bench.Gateway.Status.PausedUntilUtc);
        await _bench.AskAsync();
        Assert.NotNull(_bench.Gateway.Status.PausedUntilUtc);
    }

    [Fact]
    public async Task A_server_that_does_not_answer_is_given_up_in_time_and_not_asked_twice()
    {
        Ai.Hang();
        var client = new ChatCompletionsClient(Ai, _bench.Clock);
        var response = await client.CompleteAsync(new AiEndpoint(AiBench.Url, AiBench.Key, "default"), AiBench.Question(), TimeSpan.FromMilliseconds(100), CancellationToken.None);
        Assert.Equal(AiFailure.Timeout, response.Failure);
        Assert.Single(Ai.Calls);
    }

    [Fact]
    public async Task A_stop_of_MatPaper_is_no_failure_of_the_server()
    {
        Ai.Hang();
        using var stop = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _bench.Gateway.AskAsync(AiBench.Question(), stop.Token));
        Assert.Null(_bench.Gateway.Status.Problem);
    }

    [Fact]
    public async Task A_text_that_does_not_fit_is_told_apart()
    {
        Ai.Refuse(400, "context_length_exceeded").Refuse(413).Refuse(400, message: "This model's maximum context length is 8192 tokens");
        Assert.Equal(AiFailure.TooLong, (await _bench.AskAsync()).Failure);
        Assert.Equal(AiFailure.TooLong, (await _bench.AskAsync()).Failure);
        Assert.Equal(AiFailure.TooLong, (await _bench.AskAsync()).Failure);
        Assert.Equal(3, Ai.Calls.Count);
    }

    [Fact]
    public async Task A_redirect_is_not_an_answer()
    {
        Ai.Raw(302, string.Empty);
        Assert.Equal(AiFailure.Refused, (await _bench.AskAsync()).Failure);
        Assert.Single(Ai.Calls);
    }

    [Fact]
    public async Task The_test_works_switched_off_lists_the_models_and_ends_a_pause()
    {
        _bench.Config.Ai.Enabled = false;
        Ai.Models = ["zeta", "default", "alpha"];
        Ai.Refuse(401, "invalid_api_key");
        Assert.Equal(AiFailure.KeyRefused, (await _bench.Gateway.TestAsync(CancellationToken.None)).Failure);
        Assert.NotNull(_bench.Gateway.Status.PausedUntilUtc);

        Ai.Say(new { ok = true });
        Assert.True((await _bench.Gateway.TestAsync(CancellationToken.None)).Ok);
        Assert.Equal(["alpha", "default", "zeta"], _bench.Gateway.Models);
        Assert.Equal(new AiGatewayStatus(null, null), _bench.Gateway.Status);

        // the list belongs to its address
        _bench.Config.Ai.Url = "https://other.test/v1";
        Assert.Empty(_bench.Gateway.Models);
    }

    [Fact]
    public async Task Neither_the_question_nor_the_answer_nor_the_key_is_logged_and_the_key_is_cut_out_of_an_error()
    {
        Ai.Say("the answer is Geheimtipp").Say("still Geheimtipp").Refuse(400, message: "Lindenweg 12 is not allowed for " + AiBench.Key).Fail().Fail();
        await _bench.AskAsync("Max Mustermann, Lindenweg 12");
        await _bench.AskAsync("Max Mustermann, Lindenweg 12");
        Assert.DoesNotContain(AiBench.Key, _bench.Gateway.Status.Problem!.Detail, StringComparison.Ordinal);
        await _bench.AskAsync("Max Mustermann, Lindenweg 12");

        Assert.Contains("Unreachable", _bench.Log.Text, StringComparison.Ordinal);
        Assert.All(new[] { AiBench.Key, "Mustermann", "Lindenweg", "Geheimtipp" }, secret => Assert.DoesNotContain(secret, _bench.Log.Text, StringComparison.Ordinal));
        Assert.DoesNotContain(AiBench.Key, new AiEndpoint(AiBench.Url, AiBench.Key, "default").ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://ai.example.com/v1", "https://ai.example.com/v1")]
    [InlineData(" https://ai.example.com/v1/ ", "https://ai.example.com/v1")]
    [InlineData("ai.example.com", "https://ai.example.com/v1")]
    [InlineData("http://localhost:11434", "http://localhost:11434/v1")]
    [InlineData("https://ai.example.com/v1/chat/completions", "https://ai.example.com/v1")]
    [InlineData("https://ai.example.com/openai/v1", "https://ai.example.com/openai/v1")]
    [InlineData("ftp://ai.example.com/v1", null)]
    [InlineData("https://user:secret@ai.example.com/v1", null)]
    [InlineData("https://ai.example.com/v1?key=1", null)]
    [InlineData("https://ai.example.com/v1#x", null)]
    [InlineData("not an address", null)]
    [InlineData("", null)]
    public void An_address_is_kept_in_one_form(string input, string? expected) => Assert.Equal(expected, MatAiGateway.NormalizeUrl(input));

    [Theory]
    [InlineData("http://ai.example.com/v1", true)]
    [InlineData("http://203.0.113.7/v1", true)]
    [InlineData("https://ai.example.com/v1", false)]
    [InlineData("http://matai:8080/v1", false)]
    [InlineData("http://localhost:11434/v1", false)]
    [InlineData("http://192.168.1.20:8080/v1", false)]
    [InlineData("http://172.20.0.3/v1", false)]
    [InlineData("http://nas.fritz.box/v1", false)]
    [InlineData(null, false)]
    public void An_address_without_encryption_is_only_fine_in_the_house(string? url, bool open) => Assert.Equal(open, MatAiGateway.IsOpenToTheWorld(url));

    [Fact]
    public void The_key_is_encrypted_and_only_handed_out_for_its_address()
    {
        var folder = Path.Combine(Path.GetTempPath(), "matpaper-ai-" + Guid.NewGuid().ToString("N"));
        try
        {
            var protection = new EphemeralDataProtectionProvider();
            var store = new AiKeyStore(protection, folder);
            Assert.Equal(AiKeyState.None, store.State);
            Assert.Null(store.KeyFor(AiBench.Url));

            store.Save(AiBench.Url, AiBench.Key);
            var file = Path.Combine(folder, "secrets", "ai.key");
            Assert.DoesNotContain(AiBench.Key, File.ReadAllText(file), StringComparison.Ordinal);
            Assert.Equal(AiBench.Key, new AiKeyStore(protection, folder).KeyFor(AiBench.Url));
            Assert.Null(store.KeyFor("https://evil.test/v1"));
            Assert.Null(store.KeyFor(null));

            // after a restore on another machine the key ring is another one
            var other = new AiKeyStore(new EphemeralDataProtectionProvider(), folder);
            Assert.Equal(AiKeyState.Unreadable, other.State);
            Assert.Null(other.KeyFor(AiBench.Url));

            store.Delete();
            Assert.False(File.Exists(file));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void The_settings_of_app_json_stay_within_their_limits_and_hold_no_key()
    {
        var ai = new AiConfig { TimeoutSeconds = 0, MaxCharacters = 1_000_000 };
        Assert.Equal((TimeSpan.FromSeconds(10), 40_000), (ai.Timeout, ai.TextLimit));
        Assert.False(new AppConfig().Ai.Enabled);
        Assert.Equal(200, new AppConfig { Ai = null! }.Ai.DailyDocuments);
        Assert.DoesNotContain("key", new JsonObject { ["ai"] = System.Text.Json.JsonSerializer.SerializeToNode(ai) }.ToJsonString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_queue_takes_a_document_once_and_says_whether_it_is_still_waited_for()
    {
        var queue = new DocumentAiQueue(_bench.Config, _bench.Gateway);
        _bench.Config.Ai.Enabled = false;
        queue.Offer(1);
        Assert.False(queue.Reader.TryRead(out _));

        _bench.Config.Ai.Enabled = true;
        queue.Offer(1);
        queue.Offer(1);
        Assert.True(queue.IsWaiting(1));
        Assert.False(queue.IsWaiting(2));
        Assert.True(queue.Reader.TryRead(out var id));
        Assert.Equal(1, id);
        Assert.False(queue.Reader.TryRead(out _));

        queue.Begin(1);
        Assert.True(queue.IsWaiting(1));
        queue.End(1, later: false);
        Assert.False(queue.IsWaiting(1));
        Assert.False(queue.Reader.TryRead(out _));
    }

    [Fact]
    public void A_document_whose_turn_fell_into_an_outage_comes_again_but_not_for_ever()
    {
        var queue = new DocumentAiQueue(_bench.Config, _bench.Gateway);
        queue.Offer(1);
        var turns = 0;
        while (queue.Reader.TryRead(out var id))
        {
            turns++;
            queue.Begin(id);
            queue.End(id, later: true);
        }

        Assert.Equal(4, turns);
        Assert.False(queue.IsWaiting(1));
    }

    [Fact]
    public void The_limit_of_a_day_counts_the_documents_that_were_asked_about()
    {
        var queue = new DocumentAiQueue(_bench.Config, _bench.Gateway);
        _bench.Config.Ai.DailyDocuments = 2;
        queue.CountToday();
        Assert.False(queue.IsDayFull);
        queue.CountToday();
        Assert.True(queue.IsDayFull);
        _bench.Config.Ai.DailyDocuments = 0;
        Assert.False(queue.IsDayFull);
        Assert.Equal(2, queue.AskedToday);
    }
}
