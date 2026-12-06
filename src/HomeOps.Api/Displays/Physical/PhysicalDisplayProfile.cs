using System.Globalization;
using System.Text;
using HomeOps.Api.Operations;
using Microsoft.Extensions.FileProviders;

namespace HomeOps.Api.Displays.Physical;

internal sealed record PhysicalDisplayAsset(byte[] Content, string ContentType);

internal sealed class PhysicalDisplayProfile
{
    private const string OverviewDirectory = "/operations/overview/";
    private const string ReceiverDirectory = "/operations/physical-display/";
    private const string HybridDirectory = "/operations/hybrid/";
    internal const string DeveloperBoardPath = "/operations/developer-overview";
    internal const string DeveloperPagePath = DeveloperBoardPath + "/index.html";
    internal const string DeveloperFeedPath = "/api/operations/developer-overview";

    private static readonly string[] OverviewAssets =
    [
        "styles.css", "widgets.css", "widgets-left-refinement.css", "widgets-ai-refinement.css",
        "widgets-right-refinement.css", "widgets-capacity-c2.css", "overview-c2.css",
        "main.js", "profile.js", "issues.js", "status.js", "activity-groups.js", "monitor-presentation.js",
        "widgets.js", "widgets-ui.js", "widgets-left.js", "widgets-ai.js", "widgets-right.js",
        "widgets-charts.js", "widgets-distribution.js", "widgets-capacity-c2.js",
        "widgets-runtime-c2.js", "widgets-openai-projects.js"
    ];

    private static readonly string[] DeveloperSharedAssets =
    [
        "widgets-ai.js", "widgets-charts.js", "widgets-ui.js", "widgets-openai-projects.js",
        "widgets-distribution.js", "widgets-capacity-c2.js"
    ];

    private const string ReceiverHooks = """
        <script src="/operations/physical-display/compat.js"></script>
        <script src="/operations/physical-display/heartbeat.js"></script>
        """;

    private PhysicalDisplayProfile(string id, string boardPath, string overviewFeedPath, int panels)
    {
        Id = id;
        BoardPath = boardPath;
        OverviewFeedPath = overviewFeedPath;
        Panels = panels;
    }

    internal string Id { get; }
    internal string BoardPath { get; }
    internal string OverviewFeedPath { get; }
    internal int Panels { get; }
    internal const string ClaudeFeedPath = "/api/operations/claude-capacity";

    private static readonly PhysicalDisplayProfile OverviewC2 =
        new("overview-c2", "/operations/overview-c2", "/api/operations/overview", 10);
    internal static readonly PhysicalDisplayProfile DeveloperOverview =
        new("developer-overview", DeveloperBoardPath, DeveloperFeedPath, 7);

    internal static IReadOnlyList<DisplayManagementProfile> Registered { get; } =
        [new(OverviewC2.Id, "Overview C2"), new(DeveloperOverview.Id, "Developer Overview")];

    internal static PhysicalDisplayProfile? Find(string? id) => id switch
    {
        "overview-c2" => OverviewC2,
        "developer-overview" => DeveloperOverview,
        _ => null
    };

    internal static int? OfficeTemperaturePointId(IConfiguration configuration) =>
        int.TryParse(configuration["PhysicalDisplay:DeveloperOverview:OfficeTemperaturePointId"],
            NumberStyles.None, CultureInfo.InvariantCulture, out var pointId) && pointId > 0 ? pointId : null;

    internal static string? DeveloperContextualLayout(IConfiguration configuration)
    {
        var layout = configuration["PhysicalDisplay:DeveloperOverview:ContextualLayout"];
        return layout is "a" or "b" or "c" ? layout : null;
    }

    internal IReadOnlyDictionary<string, PhysicalDisplayAsset> LoadAssets(IFileProvider files)
    {
        var assets = new Dictionary<string, PhysicalDisplayAsset>(StringComparer.Ordinal);
        AddAssets(assets, files, ReceiverDirectory, ["fit.js", "fit.css", "compat.js", "heartbeat.js"]);
        AddAssets(assets, files, HybridDirectory, ["ui.js"]);
        assets.Add("/display", Html(ReplaceMarker(files, ReceiverDirectory + "index.html", "__PROFILE_PATH__", BoardPath)));

        if (this == DeveloperOverview)
        {
            AddAssets(assets, files, OverviewDirectory, DeveloperSharedAssets);
            AddAssets(assets, files, DeveloperBoardPath + "/", ["app.js", "styles.css", "contextual.js", "contextual.css", "vacuum-viewport.js"]);
            assets.Add(BoardPath, Html(ReplaceMarker(files, DeveloperPagePath, "<!-- physical display hooks -->", ReceiverHooks)));
            return assets;
        }

        AddAssets(assets, files, OverviewDirectory, OverviewAssets);
        AddAssets(assets, files, HybridDirectory, ["snapshot.js"]);
        AddAssets(assets, files, ReceiverDirectory, ["compat.css"]);
        const string profilePath = OverviewDirectory + "display-profiles.v1.json";
        assets.Add(profilePath, new(C2DisplayProjection.SerializeProfiles(Read(files, profilePath), Id),
            "application/json; charset=utf-8"));
        assets.Add(OverviewDirectory + "information-manifest.v1.json",
            new(OverviewSelection.Default.ManifestJson, "application/json; charset=utf-8"));
        const string module = "<script type=\"module\" src=\"/operations/overview/main.js\"></script>";
        const string styles = "<link rel=\"stylesheet\" href=\"/operations/physical-display/compat.css\">";
        assets.Add(BoardPath, Html(ReplaceMarker(files, OverviewDirectory + "display.html", module,
            styles + "\n  " + ReceiverHooks + "\n  " + module)));
        return assets;
    }

    internal DisplayFeed Overview(OperationsCollector collector, int? officeTemperaturePointId = null,
        string? contextualLayout = null)
    {
        var snapshot = collector.OverviewSnapshot();
        var data = this == DeveloperOverview
            ? DeveloperDisplayProjection.ProjectOverview(snapshot, officeTemperaturePointId, contextualLayout,
                collector.DeveloperCodexSummary(snapshot.ServerTime))
            : C2DisplayProjection.ProjectOverview(snapshot);
        return new(data, snapshot.ServerTime);
    }

    internal DisplayFeed? Claude(OperationsCollector collector)
    {
        var snapshot = collector.ClaudeCapacitySnapshot();
        return snapshot is null ? null : new(C2DisplayProjection.ProjectClaude(snapshot),
            snapshot.Source.LastObservationAt, snapshot.Source.Status);
    }

    private static PhysicalDisplayAsset Html(string text) => new(Encoding.UTF8.GetBytes(text), "text/html; charset=utf-8");

    private static void AddAssets(Dictionary<string, PhysicalDisplayAsset> assets, IFileProvider files,
        string directory, IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            var path = directory + name;
            assets.Add(path, new(Read(files, path), name.EndsWith(".js", StringComparison.Ordinal)
                ? "text/javascript; charset=utf-8" : "text/css; charset=utf-8"));
        }
    }

    private static string ReplaceMarker(IFileProvider files, string path, string marker, string replacement)
    {
        var html = Encoding.UTF8.GetString(Read(files, path));
        var index = html.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0 || html.LastIndexOf(marker, StringComparison.Ordinal) != index)
            throw new InvalidDataException("A display HTML template marker is missing or duplicated.");

        return html.Replace(marker, replacement, StringComparison.Ordinal);
    }

    private static byte[] Read(IFileProvider files, string path)
    {
        var file = files.GetFileInfo(path[1..]);
        if (!file.Exists || file.Length is < 1 or > 512 * 1024)
            throw new InvalidDataException($"Display asset {path} is missing or too large.");

        using var stream = file.CreateReadStream();
        using var buffer = new MemoryStream((int)file.Length);
        stream.CopyTo(buffer);
        if (buffer.Length > 512 * 1024)
            throw new InvalidDataException($"Display asset {path} is too large.");

        return buffer.ToArray();
    }
}

internal sealed record DisplayFeed(byte[] Data, DateTimeOffset? DataAt, string? SourceStatus = null);
