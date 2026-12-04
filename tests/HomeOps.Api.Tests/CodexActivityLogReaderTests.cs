using System.Text.Json;
using HomeOps.Api.Operations.Telemetry.Codex;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class CodexActivityLogReaderTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-04T10:00:00Z");
    private const string Parent = "018f0000-0000-7000-8000-000000000001";
    private const string Child = "018f0000-0000-7000-8000-000000000002";
    private const string Private = "NEVER_PERSIST_THIS_TEST_PROMPT";

    [Fact]
    public void RolloutBindsOwnedDelegationAndWaitAcrossPersistedCursor()
    {
        using var fixture = new Fixture(Parent, null, null);
        const string turn = "turn-1";
        fixture.Event(1, "task_started", new { turn_id = turn });
        fixture.Row(2, "turn_context", new { turn_id = turn, model = "astra", effort = "ultra" });
        fixture.Call(3, "spawn_agent", "call_spawn", new { task_name = "implementer_a", model = "sol",
            reasoning_effort = "high", agent_type = "implementer", message = Private }, turn);
        fixture.Call(4, "wait_agent", "call_wait", new { timeout_ms = 9000 }, turn);

        var first = fixture.Read();
        Assert.True(first.CaughtUp);
        Assert.False(first.HasGap);
        Assert.False(first.ActivityHasGap);
        var saved = JsonSerializer.Serialize(first.Cursor);
        Assert.DoesNotContain(Private, saved);
        var resume = JsonSerializer.Deserialize<CodexHistoryCursor>(saved)!;

        fixture.Completed(5, turn, new { type = "SubAgentActivity", kind = "started", id = "call_spawn",
            agent_thread_id = Child, agent_path = "/root/implementer_a", model = "astra", reasoning_effort = "ultra" });
        fixture.Result(6, "call_spawn", "{\"task_name\":\"implementer_a\"}");
        fixture.Result(7, "call_wait", "{\"timed_out\":false}");
        fixture.Call(8, "followup_task", "call_followup", new { target = "implementer_a", message = Private }, turn);
        fixture.Result(9, "call_followup", "");
        fixture.Completed(10, turn, new { type = "SubAgentActivity", kind = "interacted", id = "call_followup",
            agent_thread_id = Child, agent_path = "/root/implementer_a" });
        fixture.Event(11, "turn_aborted", new { turn_id = turn });
        var second = fixture.Read(resume);
        Assert.True(second.CaughtUp);
        Assert.False(second.ActivityHasGap);

        var spawn = Assert.Single(first.Activity!, item => item.Kind == "spawnRequest");
        Assert.Equal(("astra", "ultra", "sol", "high", "implementer"), (spawn.Model, spawn.Effort,
            spawn.RequestedModel, spawn.RequestedEffort, spawn.Role));
        var confirmed = Assert.Single(second.Activity!, item => item.Kind == "spawnResult" && item.RelatedId == Child);
        Assert.Equal((spawn.Key, "astra", "ultra"), (confirmed.Key, confirmed.Model, confirmed.Effort));
        Assert.Equal("subAgentActivity", confirmed.Evidence);
        var began = Assert.Single(first.Activity!, item => item.Kind == "agentWaitStart");
        var ended = Assert.Single(second.Activity!, item => item.Kind == "agentWaitEnd");
        Assert.Equal((began.Key, began.TurnId), (ended.Key, ended.TurnId));
        Assert.Equal(TimeSpan.FromSeconds(3), ended.At - began.At);

        var followup = Assert.Single(second.Activity!, item => item.Kind == "followupResult");
        var identity = Assert.Single(second.Activity!, item => item.Kind == "agentIdentity");
        Assert.Equal(followup.Key, identity.Key);
        Assert.Equal(Child, identity.RelatedId);
        Assert.Equal("aborted", Assert.Single(second.Activity!, item => item.Kind == "turnEnd").Evidence);
        Assert.DoesNotContain(Private, JsonSerializer.Serialize(second.Activity));
        Assert.Null(CodexHistoryRollout.Read(fixture.Home, fixture.Path, null, 1024 * 1024, default).Activity);
    }

    [Fact]
    public void InheritedEventsAreExcludedAndAnUnfinishedWaitStaysOpen()
    {
        using var fixture = new Fixture(Child, Parent, 10);
        fixture.Event(1, "task_started", new { turn_id = "inherited" }, ordinal: 9);
        fixture.Event(2, "task_started", new { turn_id = "owned" }, ordinal: 10);
        fixture.Event(3, "turn_failed", new { turn_id = "owned", thread_id = Parent }, ordinal: 11);
        fixture.Call(4, "request_user_input", "call_question", new { question = Private }, "owned", ordinal: 12);
        var parsed = fixture.Read();
        Assert.True(parsed.CaughtUp);
        Assert.Equal(new[] { "turnStart", "inputWaitStart" }, parsed.Activity!.Select(item => item.Kind));
        Assert.All(parsed.Activity!, item => Assert.Equal("owned", item.TurnId));
        Assert.DoesNotContain(Private, JsonSerializer.Serialize(parsed.Cursor));
    }

    [Fact]
    public void ActivityParseGapDoesNotChangeTokenAccounting()
    {
        using var fixture = new Fixture(Parent, null, null);
        File.AppendAllText(fixture.Path, "{\"timestamp\":\"2026-12-04T10:00:00Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"task_started\"\n");
        fixture.Event(1, "task_started", new { turn_id = "later" });
        var parsed = fixture.Read();
        Assert.True(parsed.CaughtUp);
        Assert.False(parsed.HasGap);
        Assert.True(parsed.ActivityHasGap);
        Assert.Equal("turnStart", Assert.Single(parsed.Activity!).Kind);
    }

    [Fact]
    public void OwnerlessPaginatedTurnsCanBeConfirmedByAnExactlyMatchingOwnedResponse()
    {
        using var fixture = new Fixture(Child, Parent, null);
        fixture.Event(1, "task_started", new { turn_id = "foreign-turn" });
        fixture.Event(2, "task_started", new { turn_id = "child-turn" });
        fixture.Row(3, "turn_context", new { turn_id = "child-turn", model = "astra", effort = "ultra" });
        fixture.Row(4, "token_usage_record", new { thread_id = Parent, turn_id = "foreign-turn", response_id = "foreign",
            usage = new { input_tokens = 20, cached_input_tokens = 0, output_tokens = 10, reasoning_output_tokens = 4, total_tokens = 30 } });
        fixture.Row(5, "token_usage_record", new { thread_id = Child, turn_id = "child-turn", response_id = "own", model = "astra",
            usage = new { input_tokens = 20, cached_input_tokens = 0, output_tokens = 10, reasoning_output_tokens = 4, total_tokens = 30 } });
        fixture.Event(6, "task_complete", new { turn_id = "child-turn" });
        var parsed = fixture.Read();

        var confirmation = Assert.Single(parsed.Activity!, item => item.Kind == "modelResponse");
        Assert.False(confirmation.NeedsOwnedTurn);
        Assert.Equal(("child-turn", "astra", "ultra"), (confirmation.TurnId, confirmation.Model, confirmation.Effort));
        Assert.All(parsed.Activity!.Where(item => item.Kind != "modelResponse"), item => Assert.True(item.NeedsOwnedTurn));
        // Existing token calculation continues to apply its original attribution rules.
        Assert.Null(Assert.Single(parsed.Responses).Effort);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("homeops-activity-events-");

        internal Fixture(string id, string? parent, int? boundary)
        {
            var sessions = root.CreateSubdirectory("sessions");
            Path = System.IO.Path.Combine(sessions.FullName, $"rollout-2026-12-04T10-00-00-{id}.jsonl");
            Row(0, "session_meta", new { id, timestamp = Start, source = parent is null ? "cli" : "subagent",
                parent_thread_id = parent, history_mode = "paginated", subagent_history_start_ordinal = boundary });
        }

        internal string Path { get; }
        internal string Home => root.FullName;

        internal void Event(int second, string type, object fields, int ordinal = 100)
        {
            var pieces = JsonSerializer.SerializeToElement(fields).EnumerateObject()
                .ToDictionary(pair => pair.Name, pair => (object)pair.Value, StringComparer.Ordinal);
            pieces.Add("type", type);
            Row(second, "event_msg", pieces, ordinal);
        }

        internal void Completed(int second, string turn, object item) =>
            Event(second, "item_completed", new { turn_id = turn, thread_id = Parent, item });

        internal void Call(int second, string name, string key, object args, string turn, int ordinal = 100) =>
            Row(second, "response_item", new { type = "function_call", name, call_id = key,
                @namespace = "collaboration", arguments = JsonSerializer.Serialize(args),
                internal_chat_message_metadata_passthrough = new { turn_id = turn } }, ordinal);

        internal void Result(int second, string key, string output) =>
            Row(second, "response_item", new { type = "function_call_output", call_id = key, output });

        internal void Row(int second, string type, object payload, int ordinal = 100) =>
            File.AppendAllText(Path, JsonSerializer.Serialize(new { timestamp = Start.AddSeconds(second), type, ordinal, payload }) + "\n");

        internal CodexHistorySlice Read(CodexHistoryCursor? cursor = null) =>
            CodexHistoryRollout.Read(Home, Path, cursor, 1024 * 1024, default, captureActivity: true);

        public void Dispose() => root.Delete(true);
    }
}
