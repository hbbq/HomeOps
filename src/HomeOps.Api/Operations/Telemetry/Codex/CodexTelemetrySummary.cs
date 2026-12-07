namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed record CodexTelemetrySummary(
    decimal? WeeklyRemainingPercent = null,
    long? WeeklyResetSeconds = null,
    int? ActiveSessions = null,
    int? ActiveSubagents = null,
    int? SessionsAwaitingInput = null,
    decimal? CreditsRemaining = null,
    int? BankedResetsRemaining = null,
    long? TokensToday = null,
    int? SessionsToday = null);
