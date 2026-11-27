namespace HomeOps.Api.Operations;

internal static partial class AttentionRules
{
    private sealed partial class Batch
    {
        public void Git(LocalGitDevelopmentData git)
        {
            foreach (var repo in git.Repositories)
            {
                var primary = repo.Worktrees.FirstOrDefault(tree => tree.Kind == "primary");
                var missing = primary?.Status is not ("clean" or "dirty") || primary.UntrackedFiles == null ||
                    primary.UpstreamStatus != "noUpstream" && primary.Ahead == null;
                Add("gitIncomplete", repo.Id, "Git-status saknas eller är ofullständig", Flag(missing), repo.Name,
                    coverage: missing ? "limited" : "fresh");
                Add("gitConflict", repo.Id, "Oupplöst mergekonflikt", Conflict(primary), repo.Name, severity: "error");
                var operation = primary?.Operation;
                var operationSignal = Conflict(primary) switch
                {
                    "bad" => "na", "unknown" => "unknown",
                    _ => Flag(operation is "merge" or "rebase" or "cherryPick")
                };
                Add("gitOperation", repo.Id, "Pågående " + (operation == "cherryPick" ? "cherry-pick" : operation),
                    operationSignal, repo.Name);
                foreach (var tree in repo.Worktrees.Where(tree => tree.Kind != "primary"))
                    Add("worktreeConflict", tree.Id, "Oupplöst mergekonflikt", Conflict(tree), repo.Name, severity: "error");
            }
        }

        private static string Conflict(LocalGitWorktreeData? tree) =>
            tree?.ConflictedFiles is { } count ? Flag(count > 0) : "unknown";

        public void AgentHistory(AgentHistoryData history)
        {
            var complete = history.HasCompleteSevenDays;
            Add("agentRecurring", "*", "", complete ? "good" : "unknown", coverage: complete ? "fresh" : "limited");
            foreach (var row in history.RecurrenceEvidence)
            {
                var failed = row.LatestOutcome is "error" or "verification_failed";
                var recent = row.CompletedAt >= now.AddHours(-Policy.AgentRecentHours);
                var signal = !failed || !recent ? "good" : row.Repeated ? "bad" : complete ? "good" : "unknown";
                Add("agentRecurring", $"{row.Repository}/{row.Stage}", $"Återkommande fel · {row.Stage}",
                    signal, AgentHistoryLog.Project(row.Repository));
            }
        }

        public void Workflows(GitHubTelemetry data)
        {
            foreach (var repo in data.Repositories.Where(r => r.RepositoryId != null))
            {
                foreach (var run in repo.WorkflowStates)
                {
                    var usable = repo.Coverage.Actions == "ok" && repo.LastSuccessAt != null;
                    Add("workflowFailure", $"{repo.RepositoryId}/{run.WorkflowId}", "Ett GitHub Actions-flöde misslyckades",
                        usable ? Flag(run.Conclusion == "failure") : "unknown", repo.Project,
                        marker: repo.LastSuccessAt, samples: 1, sourceTime: run.UpdatedAt);
                }
            }
        }

        public void Capacity(CodexCapacityData capacity)
        {
            Add("quotaBlocked", "ordinary", "Ordinarie användning blockerad",
                capacity.OrdinaryUsageAllowed is { } allowed ? Flag(!allowed) : "unknown", severity: "error", samples: 1);
            Add("quotaFallback", "fallback", "App Server saknas · reservkälla används",
                Flag(capacity.Source != "appServer"), samples: 1);
            Add("quota", "windows", "", capacity.Windows.Count == 0 ? "unknown" : "good");
            foreach (var window in capacity.Windows)
                Add("quota", window.Id, $"Låg återstående kapacitet · {Math.Round(window.RemainingPercent, MidpointRounding.AwayFromZero)} %",
                    Below((double)window.RemainingPercent, Policy.Quota), window.Label, samples: 1);
        }

        public void OpenAi(OpenAiUsageData api)
        {
            Gap("openai.low-credit");
            var thresholdEnabled = options is OpenAiUsageOptions { MonthToDateAlertAmount: > 0 };
            var signal = api.MonthCostAlertActive is { } alert ? Flag(alert) : thresholdEnabled ? "unknown" : "na";
            Add("costThreshold", "month", "API-kostnad över konfigurerad månadsgräns", signal,
                marker: entry.LastSuccessAt, samples: 1);
            var grace = TimeSpan.FromHours(Policy.OpenAiCostGraceHours);
            var olderGap = api.Days.Any(day => !day.Reported &&
                now - day.Date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) > grace + TimeSpan.FromDays(1));
            var lag = olderGap || (api.CostReportedThrough is { } through
                ? now - through > grace : now - entry.LastObservationAt >= grace);
            Add("costCoverage", "coverage", "Kostnadsrapportering fördröjd eller ofullständig",
                lag ? "bad" : api.CostReportedThrough == null ? "unknown" : "good",
                coverage: lag ? "limited" : null, marker: entry.LastSuccessAt);
        }
    }
}
