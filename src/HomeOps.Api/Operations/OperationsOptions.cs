namespace HomeOps.Api.Operations;

internal sealed class OperationsOptions
{
    public string AttentionPath { get; set; } = "App_Data/operations/attention-v1.json";
    public int AttentionRetentionDays { get; set; } = 90;

    public bool AllowRemoteAccess { get; set; }
    public string ActivityPath { get; set; } = "App_Data/operations/activity-v1.json";
    public U1Options SnapmakerU1 { get; set; } = new();
    public RoborockOptions RoborockS5 { get; set; } = new()
    {
        Enabled = false, IntervalSeconds = 5, TimeoutSeconds = 9, StaleAfterSeconds = 20
    };

    public CodexCapacityOptions CodexCapacity { get; set; } = new()
    {
        IntervalSeconds = 120, TimeoutSeconds = 35, StaleAfterSeconds = 600
    };

    public CodexActivityOptions CodexActivity { get; set; } = new()
    {
        IntervalSeconds = 120, TimeoutSeconds = 115, StaleAfterSeconds = 600
    };

    public ClaudeCapacityOptions ClaudeCapacity { get; set; } = new();

    public OpenAiUsageOptions OpenAiUsage { get; set; } = new()
    {
        IntervalSeconds = 1800, TimeoutSeconds = 60, StaleAfterSeconds = 7200
    };

    public WakaTimeOptions WakaTime { get; set; } = new()
    {
        IntervalSeconds = 600, TimeoutSeconds = 25, StaleAfterSeconds = 3600
    };

    public AcquisitionOperationsOptions Acquisition { get; set; } = new()
    {
        IntervalSeconds = 15, TimeoutSeconds = 5, StaleAfterSeconds = 60
    };

    public AgentHistoryOperationsSourceOptions AgentHistory { get; set; } = new()
    {
        Path = "../../../AgentController/logs/controller-runs.jsonl",
        CheckpointPath = "App_Data/operations/agent-controller-v1.json",
        IntervalSeconds = 15, TimeoutSeconds = 15, StaleAfterSeconds = 90
    };

    public HomeOperationsSourceOptions Home { get; set; } = new()
    {
        IntervalSeconds = 30, TimeoutSeconds = 12, StaleAfterSeconds = 21600
    };

    public InternetOperationsOptions Internet { get; set; } = new()
    {
        IntervalSeconds = 120, TimeoutSeconds = 10, StaleAfterSeconds = 360
    };

    public SmhiWarningsOptions SmhiWarnings { get; set; } = new()
    {
        IntervalSeconds = 120, TimeoutSeconds = 12, StaleAfterSeconds = 240
    };

    public OperationsSourceOptions Weather { get; set; } = new()
    {
        IntervalSeconds = 300, TimeoutSeconds = 8, StaleAfterSeconds = 10800
    };

    public OperationsSourceOptions Forecast { get; set; } = new()
    {
        IntervalSeconds = 900, TimeoutSeconds = 20, StaleAfterSeconds = 28800
    };

    public PathOperationsSourceOptions AgentController { get; set; } = new()
    {
        Path = "../../../AgentController/output/dashboard.json",
        IntervalSeconds = 60, TimeoutSeconds = 8, StaleAfterSeconds = 240
    };

    public UrlOperationsSourceOptions Oddmint { get; set; } = new()
    {
        Url = "http://127.0.0.1:5188/?handler=State",
        IntervalSeconds = 20, TimeoutSeconds = 5, StaleAfterSeconds = 90
    };

    public OddmintBusinessOptions OddmintBusiness { get; set; } = new()
    {
        Url = "http://127.0.0.1:5188/api/telemetry/v1/business",
        IntervalSeconds = 90, TimeoutSeconds = 12, StaleAfterSeconds = 360
    };

    public GitLocalOptions GitLocal { get; set; } = new()
    {
        IntervalSeconds = 90, TimeoutSeconds = 75, StaleAfterSeconds = 270
    };

    public GitHubOperationsOptions GitHub { get; set; } = new()
    {
        IntervalSeconds = 600, TimeoutSeconds = 110, StaleAfterSeconds = 1800
    };

    public OperationsSourceOptions GitComparison { get; set; } = new()
    {
        IntervalSeconds = 90, TimeoutSeconds = 5, StaleAfterSeconds = 270
    };

    public BqServicesOptions BqServices { get; set; } = new()
    {
        IntervalSeconds = 60, TimeoutSeconds = 25, StaleAfterSeconds = 180
    };

    public ResidentOperationsOptions Resident { get; set; } = new()
    {
        Path = "../../../Resident/.resident/runtime/status-v1.json",
        IntervalSeconds = 20, TimeoutSeconds = 5, StaleAfterSeconds = 95
    };

    public WindowsOperationsSourceOptions Windows { get; set; } = new()
    {
        IntervalSeconds = 15, TimeoutSeconds = 5, StaleAfterSeconds = 60
    };
}

internal class OperationsSourceOptions
{
    public bool Enabled { get; set; } = true;
    public int IntervalSeconds { get; set; } = 30;
    public int TimeoutSeconds { get; set; } = 10;
    public int StaleAfterSeconds { get; set; } = 120;
}

internal sealed class AcquisitionOperationsOptions : OperationsSourceOptions
{
    public int StreamDisconnectMinutes { get; set; } = 5;
    public int StreamAuthenticationFailureMinutes { get; set; } = 5;
    public int StreamSilenceMinutes { get; set; } = 60;
    public int StreamFaultMinutes { get; set; } = 5;
}

internal sealed class PathOperationsSourceOptions : OperationsSourceOptions
{
    public string Path { get; set; } = "";
}

internal sealed class AgentHistoryOperationsSourceOptions : OperationsSourceOptions
{
    public string Path { get; set; } = "";
    public string CheckpointPath { get; set; } = "";
    public string RunnerStatePath { get; set; } = "../../../.bq/runner.json";
}

internal sealed class UrlOperationsSourceOptions : OperationsSourceOptions
{
    public string Url { get; set; } = "";
}

internal sealed class WindowsOperationsSourceOptions : OperationsSourceOptions
{
    public string HistoryPath { get; set; } = "App_Data/operations/windows-v1.json";
    public string[] Drives { get; set; } = ["C:", "D:"];
}
