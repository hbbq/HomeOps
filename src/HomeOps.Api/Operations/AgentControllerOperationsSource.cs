using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed class AgentControllerOperationsSource(
    IOptions<OperationsOptions> settings,
    IHostEnvironment environment,
    TimeProvider timeProvider) : IOperationsSource
{
    private const int MaxSnapshotBytes = 16 * 1024 * 1024;
    private readonly PathOperationsSourceOptions options = settings.Value.AgentController;

    public string Key => "agentController";
    public OperationsSourceOptions Options => options;

    public async Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.Path))
        {
            return new(null, null);
        }

        var snapshotPath = Path.GetFullPath(options.Path, environment.ContentRootPath);
        await using var stream = new FileStream(snapshotPath, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, bufferSize: 8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > MaxSnapshotBytes)
        {
            throw new InvalidDataException("AgentController snapshot exceeds the size limit.");
        }

        // The producer atomically replaces the file. The handle retains one coherent snapshot
        // while allowing that replacement to proceed.
        using var snapshot = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return Project(snapshot.RootElement, timeProvider.GetUtcNow());
    }

    internal static OperationsReading Project(JsonElement snapshot, DateTimeOffset now)
    {
        var version = OperationsJson.Required(snapshot, "schema_version", JsonValueKind.Number);
        if (!version.TryGetInt32(out var schema) || schema != 1)
        {
            throw new InvalidDataException("Unsupported AgentController snapshot schema.");
        }

        var refreshedAt = OperationsJson.ObservationTime(snapshot, "refreshed_at", now);
        var repositories = OperationsJson.Required(snapshot, "repositories", JsonValueKind.Object);
        var projects = new List<AgentControllerProject>();
        var totals = new Counts();
        var decisions = new List<AgentControllerDecision>();
        var ideas = 0;
        var ideasKnown = true;

        foreach (var repository in repositories.EnumerateObject())
        {
            var name = ProjectName(repository.Name);
            var items = OperationsJson.Required(repository.Value, "items", JsonValueKind.Array);
            var counts = new Counts();
            foreach (var item in items.EnumerateArray())
            {
                var state = OperationsJson.RequiredText(item, "state", maxLength: 100);
                counts.Add(state);
                totals.Add(state);
                var kind = AgentHistoryLog.Text(item, "kind");
                if (state == "queued_triage")
                {
                    if (kind == "issue") ideas++;
                    if (kind is null) ideasKnown = false;
                }

                if (state is ("awaiting_investigation_decision" or "awaiting_implementation_decision") &&
                    kind == "issue" && item.TryGetProperty("number", out var number) &&
                    number.ValueKind == JsonValueKind.Number && number.TryGetInt32(out var identifier) && identifier > 0)
                {
                    decisions.Add(new AgentControllerDecision(repository.Name, identifier, state, name));
                }
            }

            projects.Add(new(name, counts.Total, counts.Active, counts.Queued, counts.Awaiting, counts.Blocked, counts.Other));
        }

        var data = new AgentControllerData(totals.Total, totals.Active, totals.Queued, totals.Awaiting,
            totals.Blocked, totals.Other, projects.OrderBy(project => project.Name, StringComparer.OrdinalIgnoreCase).ToArray(),
            totals.Stages, ideasKnown ? ideas : null, decisions);
        return new(data, refreshedAt, ChangeKey: JsonSerializer.Serialize(data));
    }

    private static string ProjectName(string repository)
    {
        var separator = repository.IndexOf('/');
        if (separator <= 0 || separator == repository.Length - 1)
        {
            throw new InvalidDataException("Invalid AgentController repository name.");
        }

        var name = repository[(separator + 1)..];
        if (name.Length > 100 || name.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-')))
        {
            throw new InvalidDataException("Invalid AgentController project name.");
        }

        return name;
    }

    private static readonly string[] KnownStages =
    [
        "queued_triage", "queued_investigation", "queued_implementation", "implementation_in_progress",
        "automated_review", "implementation_error", "needs_input", "awaiting_investigation_decision",
        "awaiting_implementation_decision", "awaiting_verification_or_merge", "review_complete",
        "open_pull_request", "workflow_item", "rejected", "unknown"
    ];

    private sealed class Counts
    {
        public int Total => Active + Queued + Awaiting + Blocked + Other;
        public int Active { get; private set; }
        public int Queued { get; private set; }
        public int Awaiting { get; private set; }
        public int Blocked { get; private set; }
        public int Other { get; private set; }
        public Dictionary<string, int> Stages { get; } = KnownStages.ToDictionary(stage => stage, _ => 0);

        public void Add(string state)
        {
            Stages[Stages.ContainsKey(state) ? state : "unknown"]++;
            switch (state)
            {
                case "implementation_in_progress" or "automated_review":
                    Active++;
                    break;
                case "queued_triage" or "queued_investigation" or "queued_implementation":
                    Queued++;
                    break;
                case "awaiting_investigation_decision" or "awaiting_implementation_decision"
                    or "awaiting_verification_or_merge" or "review_complete" or "open_pull_request":
                    Awaiting++;
                    break;
                case "implementation_error" or "needs_input":
                    Blocked++;
                    break;
                default:
                    Other++;
                    break;
            }
        }
    }
}

internal sealed record AgentControllerData(int Total, int Active, int Queued, int Awaiting, int Blocked, int Other,
    IReadOnlyList<AgentControllerProject> Projects,
    IReadOnlyDictionary<string, int> Stages, int? Ideas,
    [property: JsonIgnore] IReadOnlyList<AgentControllerDecision> DecisionItems);

internal sealed record AgentControllerDecision(string Repository, int Number, string Stage, string Project);

internal sealed record AgentControllerProject(string Name, int Total, int Active, int Queued, int Awaiting, int Blocked, int Other);
