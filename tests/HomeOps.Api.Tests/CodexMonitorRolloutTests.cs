using System.Text.Json;
using HomeOps.Api.Operations;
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

    [Fact]
    public void ReadsWindowsExtendedDrivePathWithoutAcceptingOtherNamespacesOrStreams()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var path = RolloutPath(Root);
        File.WriteAllText(path, Meta(Root) + Usage(Root, "owner", 100));
        var prefixed = @"\\?\" + path;
        var reader = new CodexRolloutReader(_clock);
        Assert.Equal("complete", Read(reader, Record(Root, prefixed)).Usage?.Coverage);
        Assert.Equal(100, Read(reader, Record(Root, prefixed)).Usage?.Input);
        Assert.Single(CodexHistoryRollout.Read(_home, prefixed, null, CodexHistoryRollout.MinByteBudget, default).Responses);

        Assert.Throws<ArgumentException>(() => CodexRolloutReader.VerifiedPath(_home, prefixed + ":alternate"));
        Assert.Throws<ArgumentException>(() => CodexRolloutReader.VerifiedPath(_home, @"\\?\UNC\server\share\rollout-x.jsonl"));
        Assert.Throws<ArgumentException>(() => CodexRolloutReader.VerifiedPath(_home, @"\\?\GLOBALROOT\Device\rollout-x.jsonl"));
        Assert.Throws<ArgumentException>(() => CodexRolloutReader.VerifiedPath(_home, @"\\.\C:\rollout-x.jsonl"));
        var alias = @"\\?\" + Path.GetDirectoryName(path) + @"\.\rollout-" + Root + ".jsonl";
        Assert.Throws<ArgumentException>(() => CodexRolloutReader.VerifiedPath(_home, alias));
    }

    [Fact]
    public void HistoryResumesAtLastCompleteLineAndRetainsOnlyOwnedUsageAndContext()
    {
        var path = RolloutPath(Child);
        var childMeta = Row("session_meta", 0, new
        {
            id = Child,
            timestamp = Now.AddMinutes(-5),
            forked_from_id = Root,
            subagent_history_start_ordinal = 102,
            source = new { subagent = new { thread_spawn = new { parent_thread_id = Root, agent_role = "worker" } } }
        });
        var context = Row("turn_context", 3, new { turn_id = "turn-01", model = "route-selected", effort = "medium" });
        var unrelated = Row("response_item", 4, new { type = "message", text = new string('x', 240_000) });
        var incomplete = Usage(Child, "pending", 103);
        File.WriteAllText(path, childMeta + context + Usage(Root, "copied", 500) + Usage(Child, "owned", 100) +
            unrelated + incomplete[..^3]);
        var (partial, responses) = ReadHistory(path);
        Assert.Equal(new CodexHistoryMetadata(Child, Root, "subagent", null, "worker", Now.AddMinutes(-5)), partial.Metadata);
        var owned = Assert.Single(responses);
        Assert.Equal("owned", owned.ResponseId);
        Assert.Equal("route-selected", owned.Model);
        Assert.Equal("medium", owned.Effort);
        Assert.False(partial.CaughtUp);
        Assert.True(partial.HasGap);
        Assert.True(partial.Cursor.Offset < partial.Cursor.ScanOffset);

        // Cursors can be serialized without preserving untrusted line text.
        var checkpoint = JsonSerializer.Deserialize<CodexHistoryCursor>(JsonSerializer.Serialize(partial.Cursor));
        File.AppendAllText(path, incomplete[^3..]);
        var (current, added) = ReadHistory(path, checkpoint);
        Assert.Equal("pending", Assert.Single(added).ResponseId);
        Assert.True(current.CaughtUp);
        Assert.False(current.HasGap);
        Assert.False(current.Reset);

        var replacement = path + ".tmp";
        File.WriteAllText(replacement, childMeta + Usage(Child, "replacement", 10));
        File.Move(replacement, path, overwrite: true);
        var (changed, reread) = ReadHistory(path, current.Cursor);
        Assert.True(changed.Reset);
        Assert.Equal("replacement", Assert.Single(reread).ResponseId);
    }

    [Fact]
    public void HistoryDisclosesLegacyOnlyUsageAndRequiresMatchingMetadataId()
    {
        var path = RolloutPath(Root);
        var count = Event(3, new { type = "token_count", info = new { total_token_usage = new { total_tokens = 20 } } });
        File.WriteAllText(path, Meta(Root) + count);
        var (legacy, responses) = ReadHistory(path);
        Assert.True(legacy.CaughtUp);
        Assert.True(legacy.HasGap);
        Assert.Empty(responses);

        File.WriteAllText(path, Meta(Child) + Usage(Child, "wrong", 100));
        var (wrong, wrongResponses) = ReadHistory(path);
        Assert.Null(wrong.Metadata);
        Assert.True(wrong.HasGap);
        Assert.Empty(wrongResponses);
    }

    [Fact]
    public void ActivityMetadataKeepsOnlySanitizedProjectEvidenceAndResumesWithoutInheritedCwd()
    {
        var path = RolloutPath(Child);
        var workspace = Path.Combine(_home, "workspace");
        var firstProject = Path.Combine(workspace, "HomeOps", "some-private-path");
        var secondProject = Path.Combine(workspace, "ProjectActuate", "another-private-path");
        var mapper = new CodexActivityProjects(workspace, Path.Combine(_home, "trees"), ["HomeOps", "ProjectActuate"]);
        var header = Row("session_meta", 0, new
        {
            id = Child,
            timestamp = Now.AddMinutes(-5),
            forked_from_id = Root,
            runtime_workspace_roots = new[] { firstProject },
            source = new { subagent = new { thread_spawn = new { parent_thread_id = Root, agent_role = "worker" } } }
        });
        var inherited = Row("turn_context", 1, new { thread_id = Root, cwd = secondProject });
        var ambiguous = Row("turn_context", 2, new { cwd = secondProject });
        File.WriteAllText(path, header + inherited + ambiguous);
        var first = CodexHistoryRollout.Read(_home, path, null, CodexHistoryRollout.MinByteBudget, default,
            activityProjects: mapper, activityAsOf: Now);
        Assert.True(first.CaughtUp);
        Assert.Equal("Subagent", first.Metadata!.ActivityOrigin);
        Assert.Equal("HomeOps", first.Metadata.ActivityProject);
        var persisted = JsonSerializer.Serialize(first.Cursor);
        Assert.DoesNotContain("private-path", persisted);
        var cursor = JsonSerializer.Deserialize<CodexHistoryCursor>(persisted);

        File.AppendAllText(path, Row("turn_context", 3, new { thread_id = Child, cwd = secondProject }));
        var second = CodexHistoryRollout.Read(_home, path, cursor, CodexHistoryRollout.MinByteBudget, default,
            activityProjects: mapper, activityAsOf: Now);
        Assert.False(second.Reset);
        Assert.True(second.CaughtUp);
        Assert.Equal("Flera BQ-projekt", second.Metadata!.ActivityProject);
        Assert.DoesNotContain("private-path", JsonSerializer.Serialize(second.Cursor));
    }

    private (CodexHistorySlice Last, CodexHistoryResponse[] Responses) ReadHistory(string path, CodexHistoryCursor? cursor = null)
    {
        var responses = new List<CodexHistoryResponse>();
        for (var iteration = 0; iteration < 20; iteration++)
        {
            var slice = CodexHistoryRollout.Read(_home, path, cursor, CodexHistoryRollout.MinByteBudget, default);
            responses.AddRange(slice.Responses);
            Assert.InRange(slice.BytesRead, 0, CodexHistoryRollout.MinByteBudget);
            if (slice.Cursor.ScanOffset == slice.TargetLength)
                return (slice, responses.ToArray());
            Assert.True(slice.Cursor.ScanOffset > (cursor?.ScanOffset ?? 0));
            cursor = slice.Cursor;
        }
        throw new InvalidOperationException("History reader did not reach the end of the rollout fixture.");
    }

    private CodexRolloutFacts Read(CodexRolloutReader reader, CodexThreadRecord thread, bool includeText = false) =>
        reader.Read(_home, [thread], includeText, default).Threads[thread.Id];

    [Fact]
    public void CompactWorkTimeIgnoresHeartbeatContextAndShutdownButCountsActualMessages()
    {
        var path = RolloutPath("work-clock");
        File.WriteAllText(path, Meta(Root) + Event(1, new { type = "task_complete", turn_id = "turn" }) +
            Event(9, new { type = "heartbeat" }) + Event(10, new { type = "shutdown_complete" }) +
            Row("turn_context", 11, new { model = "gpt-6.2-sol", effort = "medium" }));
        var reader = new CodexRolloutReader(_clock);
        var record = Record(Root, path);
        var facts = Read(reader, record);
        Assert.Equal(Now.AddMinutes(-4).AddSeconds(1), facts.WorkActivityAt);
        Assert.Equal(Now.AddMinutes(-4).AddSeconds(11), facts.LastActivityAt);

        File.AppendAllText(path, Row("response_item", 12, new { type = "message", role = "assistant" }));
        Assert.Equal(Now.AddMinutes(-4).AddSeconds(12), Read(reader, record).WorkActivityAt);
        File.AppendAllText(path, "{\"type\":\"response_item\",\"payload\":{\"type\":\"message\",invalid}\n");
        Assert.True(Read(reader, record).Complete);
    }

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
