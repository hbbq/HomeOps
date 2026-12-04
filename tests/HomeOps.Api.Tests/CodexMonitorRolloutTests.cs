using System.Text.Json;
using HomeOps.Api.Operations.Telemetry.Codex;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class CodexMonitorRolloutTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-04T10:00:00Z");
    private readonly string _home = Path.Combine(Path.GetTempPath(), "homeops-monitor-rollout-" + Guid.NewGuid());
    private readonly TestClock _clock = new();
    private const string Root = "01a23aeb-7438-76c3-b651-bd54f351a4e6";
    private const string Child = "01a24054-f75b-7981-bc35-2d536220da00";

    [Fact]
    public void OwnResponsesWinOverTurnContextAndDuplicateOrInheritedResponsesDoNotCount()
    {
        var path = RolloutPath("child");
        File.WriteAllText(path, Meta(Child, inherited: true) +
            Event(1, new { type = "collab_waiting_begin" }) +
            Usage(Child, "response-01", 100, model: "gpt-6.1-sol") +
            Usage(Root, "copied", 500) + Usage(Child, "response-01", 100) +
            Row("turn_context", 3, new { turn_id = "turn-01", model = "route-selected", effort = "medium" }) +
            Event(4, new { type = "task_complete", turn_id = "turn-01", duration_ms = 250 }));
        var reader = new CodexRolloutReader(_clock);

        var facts = Read(reader, Record(Child, path));
        Assert.Equal("gpt-6.1-sol", facts.Model);
        Assert.Equal("medium", facts.Effort);
        Assert.Null(facts.Activity);
        Assert.Equal("completed", facts.Turn?.Outcome);
        Assert.Equal(250, facts.Turn?.DurationMs);
        Assert.Equal(new CodexRolloutUsage(1, 100, 8, 20, 4, Now.AddMinutes(-4).AddSeconds(2), "complete"), facts.Usage);
        Assert.Equal(Now, facts.ObservedAt);
    }

    [Fact]
    public void RetainsCompleteRowsDuringAppendAndRereadsOnAtomicReplacement()
    {
        var path = RolloutPath("root");
        var incomplete = Usage(Root, "response-02", 103);
        File.WriteAllText(path, Meta(Root) + Usage(Root, "response-01", 100) + incomplete[..^3]);
        var reader = new CodexRolloutReader(_clock);
        var thread = Record(Root, path);

        var partial = Read(reader, thread);
        Assert.Equal(100, partial.Usage?.Input);
        Assert.Equal("partial", partial.Usage?.Coverage);

        File.AppendAllText(path, incomplete[^3..]);
        var current = Read(reader, thread);
        Assert.Equal(203, current.Usage?.Input);
        Assert.Equal("complete", current.Usage?.Coverage);

        var pending = path + ".tmp";
        File.WriteAllText(pending, Meta(Root) + Usage(Root, "replacement", 10));
        File.Move(pending, path, overwrite: true);
        Assert.Equal(10, Read(reader, thread).Usage?.Input);

        File.Move(path, pending);
        _clock.Now = Now.AddMinutes(1);
        var unavailable = Read(reader, thread);
        Assert.Equal(Now, unavailable.ObservedAt);
        Assert.Equal("partial", unavailable.Usage?.Coverage);
    }

    [Fact]
    public void AssociatesSpawnAndFollowupWithoutPublishingTextWhenDisabled()
    {
        var path = RolloutPath("root");
        File.WriteAllText(path, Meta(Root) +
            Call(1, "spawn_agent", "call-spawn", new { task_name = "worker", message = "Synthetic spawn message" }) +
            Event(1, new { type = "item_completed", thread_id = Root, item = new
            {
                type = "SubAgentActivity", kind = "started", agent_path = "/root/worker", agent_thread_id = Child
            } }) +
            Call(3, "followup_task", "call-followup", new { target = "/root/worker", message = "Synthetic follow-up" }) +
            Call(4, "wait_agent", "call-wait", new { target = "/root/worker" }));
        var reader = new CodexRolloutReader(_clock);

        var facts = Read(reader, Record(Root, path), true);
        Assert.Equal(new[] { "spawn", "followup" }, facts.Tasks.Select(task => task.Kind));
        Assert.All(facts.Tasks, task => Assert.Equal(Child, task.ChildId));
        Assert.Equal("Synthetic follow-up", facts.Tasks.Last().Text);
        Assert.Equal("waitingOnAgent", facts.Activity);

        File.AppendAllText(path, Row("response_item", 5, new { type = "function_call_output", call_id = "call-wait" }));
        var redacted = Read(reader, Record(Root, path), false);
        Assert.All(redacted.Tasks, task => Assert.Null(task.Text));
        Assert.Null(redacted.Activity);
        Assert.Equal("Synthetic follow-up", Read(reader, Record(Root, path), true).Tasks.Last().Text);
    }

    [Fact]
    public void ReadsCurrentEndBeforeBackfillAndEventuallyCatchesUp()
    {
        var path = RolloutPath("root");
        var filler = Row("response_item", 2, new { type = "message", text = new string('x', 8192) });
        File.WriteAllText(path, Meta(Root) + string.Concat(Enumerable.Repeat(filler, 12)) + Usage(Root, "start", 10) +
            string.Concat(Enumerable.Repeat(filler, 50)) + Usage(Root, "end", 40));
        var reader = new CodexRolloutReader(_clock);
        var thread = Record(Root, path);
        var current = Read(reader, thread);
        Assert.Equal(40, current.Usage?.Input);
        Assert.Equal("partial", current.Usage?.Coverage);

        for (var i = 0; i < 10 && !current.Complete; i++)
            current = Read(reader, thread);
        Assert.True(current.Complete);
        Assert.Equal(50, current.Usage?.Input);
        Assert.Equal(2, current.Usage?.Responses);
    }

    [Fact]
    public void RejectsRolloutsOutsideTheAuthorizedFolders()
    {
        var path = RolloutPath("root");
        var sibling = Path.Combine(_home, "sessions-not-allowed", Path.GetFileName(path));
        Directory.CreateDirectory(Path.GetDirectoryName(sibling)!);
        File.WriteAllText(sibling, Meta(Root) + Usage(Root, "must-never-count", 100));
        var batch = new CodexRolloutReader(_clock).Read(_home, [Record(Root, sibling)], true, default);
        Assert.False(batch.Complete);
        Assert.Empty(batch.Threads);
        Assert.False(File.Exists(path));
    }

    private CodexRolloutFacts Read(CodexRolloutReader reader, CodexThreadRecord thread, bool includeText = false) =>
        reader.Read(_home, [thread], includeText, default).Threads[thread.Id];

    private string RolloutPath(string key)
    {
        var sessions = Path.Combine(_home, "sessions");
        Directory.CreateDirectory(sessions);
        return Path.Combine(sessions, $"rollout-{key}.jsonl");
    }

    private static CodexThreadRecord Record(string id, string path) =>
        new(id, id == Child ? Root : null, id == Child ? "subagent" : "root", path, null,
            null, id == Child ? "/root/worker" : null, null, null, null, null, Now.AddMinutes(-5), null, null, null);

    private static string Meta(string id, bool inherited = false) => Row("session_meta", 0, new
    {
        id,
        timestamp = Now.AddMinutes(-5),
        forked_from_id = inherited ? Root : null,
        subagent_history_start_ordinal = inherited ? (int?)103 : null
    });

    private static string Usage(string owner, string response, int input, string? model = null) =>
        Row("token_usage_record", 2, new
        {
            thread_id = owner,
            response_id = response,
            turn_id = "turn-01",
            model,
            usage = new { input_tokens = input, cached_input_tokens = 8, output_tokens = 20,
                reasoning_output_tokens = 4, total_tokens = input + 20 }
        });

    private static string Event(int index, object payload) => Row("event_msg", index, payload);

    private static string Call(int index, string name, string callId, object args) =>
        Row("response_item", index, new { type = "function_call", name, call_id = callId, arguments = JsonSerializer.Serialize(args) });

    private static string Row(string type, int index, object payload) => JsonSerializer.Serialize(new
    {
        timestamp = Now.AddMinutes(-4).AddSeconds(index), ordinal = index + 100, type, payload
    }) + "\n";

    public void Dispose()
    {
        if (Directory.Exists(_home))
            Directory.Delete(_home, recursive: true);
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = CodexMonitorRolloutTests.Now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
