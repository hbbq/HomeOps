namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed class CodexMonitorOptions
{
    internal const string Section = "Operations:CodexMonitor";
    public bool Enabled { get; set; }
    public bool IncludeTaskText { get; set; }
    public int RecentHours { get; set; } = 24;
    public string CodexHome { get; set; } = "";
    public string WorkspacePath { get; set; } = "../../../";
    public string WorktreesPath { get; set; } = "../../../../AgentWork";
}

internal interface ICodexDaemonReader
{
    Task<CodexDaemonBatch> ReadAsync(string home, IReadOnlySet<string> candidates, CancellationToken token);
}

internal interface ICodexSqliteReader
{
    CodexSqliteBatch Read(string home, DateTimeOffset cutoff, IReadOnlySet<string> daemonIds, CancellationToken token);
}

internal interface ICodexRolloutReader
{
    CodexRolloutBatch Read(string home, IReadOnlyList<CodexThreadRecord> candidates, bool includeTaskText, CancellationToken token);
}

internal sealed record CodexDaemonBatch(Dictionary<string, CodexRuntime> Threads, bool Complete, string? Error = null);
internal sealed record CodexRuntime(string Status, string[] Flags, string? Name = null, string? Cwd = null);
internal sealed record CodexSqliteBatch(List<CodexThreadRecord> Threads, bool Complete, string? Error = null, bool TurnHistoryAvailable = true);
internal sealed record CodexRolloutBatch(Dictionary<string, CodexRolloutFacts> Threads, bool Complete, string? Error = null);
internal sealed record CodexThreadRecord(string Id, string? ParentId, string Relation, string? RolloutPath, string? Cwd,
    string? Project, string? AgentPath, string? Nickname, string? Role, string? Model, string? Effort,
    DateTimeOffset? CreatedAt, DateTimeOffset? UpdatedAt, long? IndexedTokens, CodexTurn? Turn, string? Name = null, string? Title = null);
internal sealed record CodexTurn(string? Id, string Outcome, DateTimeOffset? StartedAt, DateTimeOffset? EndedAt, long? DurationMs);

internal sealed record CodexSourceHealth(string Source, string State, DateTimeOffset? ObservedAt, string? Reason);
internal sealed record CodexEvidence(string Source, DateTimeOffset? ObservedAt, DateTimeOffset? EventAt, string Freshness);
internal sealed record CodexValue<T>(T Value, CodexEvidence Evidence);
internal sealed record CodexModel(string? Model, string? Effort);
internal sealed record CodexTokens(long? Responses, long? Input, long? CachedInput, long? Output, long? Reasoning,
    long? Total, string Coverage);
internal sealed record CodexTask(string Kind, string? Text, DateTimeOffset At, CodexEvidence Evidence);
internal sealed record CodexConcurrency(int Running, int Waiting, int Unknown, CodexValue<int>? ConfiguredLimit);
internal sealed record CodexLiveThread(string Id, string? ParentId, string Relation, string? Project, string? AgentPath,
    string? AgentName, string? Role, DateTimeOffset? CreatedAt, CodexValue<DateTimeOffset>? LastActivity,
    CodexValue<string> ThreadStatus, CodexValue<string> Activity, CodexValue<string> Lifecycle,
    CodexValue<CodexTurn>? LatestTurn, CodexValue<CodexModel>? Model, CodexValue<CodexTokens>? Tokens,
    CodexConcurrency? Concurrency, CodexEvidence IdentityEvidence, CodexTask[] Tasks, string? Cwd = null, CodexValue<string>? Title = null,
    CodexValue<CodexTokens>? TreeTokens = null, CodexEvidence? CwdEvidence = null);
internal sealed record CodexMonitorSummary(int ActiveSessions, int WorkingAgents, int WaitingAgents, string Coverage);
internal sealed record CodexMonitorCoverage(string Status, string Scope, bool RuntimeComplete, bool MetadataComplete, bool RolloutsComplete);
internal sealed record CodexLiveSnapshot(int SchemaVersion, string Revision, DateTimeOffset GeneratedAt, int RecentHours,
    bool TaskTextEnabled, CodexMonitorCoverage Coverage, CodexSourceHealth[] Sources, CodexMonitorSummary Summary,
    string[] SessionIds, CodexLiveThread[] Threads);
