using System.Globalization;
using System.Text.Json;

namespace HomeOps.Api.Operations;

internal sealed record U1Status(
    string? File, string State, DateTimeOffset ObservedAt, double? EventTime,
    int? MainState, int? ActionCode, int? Layer, int? TotalLayers, double? JobElapsedSeconds,
    double? DisplayProgress, double? FileProgress, long? FilePosition, long? FileSize,
    double? SpeedFactor, bool SdActive, bool Paused, string? KlippyState,
    U1Calibration? Calibration, U1Tool[] Tools, U1Temperature Bed, int? LogicalTool, string[] Warnings,
    double? PreparationProgress, string? PreparationProgressBasis)
{
    internal bool IsActive => State is "printing" or "paused" ||
        (State == "unknown" || State == "standby" && File is not null) && SdActive;

    internal string? Outcome => State switch
    {
        "complete" => "completed",
        "cancelled" => "cancelled",
        "error" => "error",
        _ => null
    };

    internal bool HasPreparationAction => ActionCode is 1 or 2 or 3 or >= 132 and <= 134 or 136 or
        >= 256 and <= 258 or >= 320 and <= 323 or 384;

    internal int? FlowCalibrationHead => ActionCode is >= 320 and <= 323 ? ActionCode - 319 : null;
    internal int? ApplicableFlowHeads { get; init; }
    internal double? FilamentUsedMillimeters { get; init; }
    internal int[] UsedToolSlots { get; init; } = [];

    internal string? Action => ActionCode switch
    {
        null or 0 => null,
        1 => "Homing",
        2 => "Checking build plate",
        3 => "Heating chamber",
        128 => "Recovering print",
        129 => "Paused",
        130 => "Resuming",
        131 => "Replenishing filament",
        132 => "Checking print heads",
        133 => "Feeding filament",
        134 => "Priming nozzle",
        135 => "Unloading filament",
        136 => "Checking bed for obstructions",
        256 => "Probing bed",
        257 => "Soaking bed at target temperature",
        258 => "Prescanning bed",
        >= 320 and <= 323 => $"Calibrating flow on T{FlowCalibrationHead}",
        384 => "Calibrating input shaping",
        _ => $"Machine action {ActionCode}"
    };

    internal static U1Status Read(JsonElement result, DateTimeOffset now)
    {
        var status = OperationsJson.Required(result, "status", JsonValueKind.Object);
        var stats = OperationsJson.Required(status, "print_stats", JsonValueKind.Object);
        var state = OperationsJson.RequiredText(stats, "state", 32);
        var virtualSd = status.Field("virtual_sdcard");
        var machine = status.Field("machine_state_manager");
        var config = status.Field("print_task_config");
        var layers = stats.Field("info");
        var action = machine.Field("action_code").Count(0, int.MaxValue);
        var bed = status.Field("heater_bed");
        var logicalTool = Array.IndexOf(U1Moonraker.Extruders, status.Field("toolhead").Field("extruder").Text());
        var exception = stats.Field("exception");
        var activeException = exception.ValueKind == JsonValueKind.Object && exception.EnumerateObject().Any();
        var exceptions = status.Field("exception_manager").Field("exceptions");
        var warnings = new List<string>(3);
        if (activeException && exception.Field("id").Count() is { } id &&
            exception.Field("index").Count() is { } index && exception.Field("code").Count() is { } code)
            warnings.Add($"Check printer · {id}-{index}-{code}");
        else if (state == "error" || activeException)
            warnings.Add("Check printer for a job warning");
        if (exceptions.ValueKind == JsonValueKind.Array && exceptions.GetArrayLength() > 0)
            warnings.Add("Check printer diagnostics");
        var klippy = status.Field("webhooks").Field("state").Text() switch
        {
            "ready" => "ready",
            "startup" => "startup",
            "shutdown" => "shutdown",
            "error" => "error",
            null => null,
            _ => "unknown"
        };
        if (klippy == "shutdown") warnings.Add("Printer firmware stopped");

        var (preparationProgress, progressBasis) = PreparationProgressForAction(action, status.Field("bed_mesh").Field("progress"));
        return new(U1Moonraker.JobFilename(stats.Field("filename").Text()),
            state is "standby" or "printing" or "paused" or "complete" or "cancelled" or "error" ? state : "unknown",
            now, result.Field("eventtime").NumberBetween(0, double.MaxValue),
            machine.Field("main_state").Count(0, int.MaxValue), action,
            layers.Field("current_layer").Count(), layers.Field("total_layer").Count(1),
            U1PrintHistory.Duration(stats.Field("total_duration")),
            status.Field("display_status").Field("progress").NumberBetween(0, 1),
            virtualSd.Field("progress").NumberBetween(0, 1), virtualSd.Field("file_position").NumberInt64(),
            virtualSd.Field("file_size").PositiveInteger(), status.Field("gcode_move").Field("speed_factor").NumberBetween(0, 10),
            virtualSd.Field("is_active").Boolean() == true, status.Field("pause_resume").Field("is_paused").Boolean() == true,
            klippy, ReadCalibration(config), ReadTools(status, config),
            new(bed.Field("temperature").NumberBetween(-50, 350), bed.Field("target").NumberBetween(0, 200)),
            logicalTool >= 0 ? logicalTool + 1 : null, warnings.ToArray(), preparationProgress, progressBasis)
        {
            ApplicableFlowHeads = CountApplicableFlowHeads(config),
            FilamentUsedMillimeters = U1PrintHistory.Filament(stats.Field("filament_used")),
            UsedToolSlots = ReadUsedToolSlots(config)
        };
    }

    private static int[] ReadUsedToolSlots(JsonElement config)
    {
        var used = config.Field("extruders_used");
        var count = U1Moonraker.Extruders.Length;
        if (used.ValueKind != JsonValueKind.Array || used.GetArrayLength() != count ||
            used.EnumerateArray().Any(item => item.Boolean() is null))
            return [];

        // Firmware updates the physical-slot mask when it routes a job to a replacement spool.
        return Enumerable.Range(0, count).Where(index => used.At(index).Boolean() == true).ToArray();
    }

    // SM_PRINT_FLOW_CALIBRATE checks the remapped physical slot against both masks.
    // This count is usable only with a verified file that calls the wrapper for all four slots.
    private static int? CountApplicableFlowHeads(JsonElement config)
    {
        if (config.Field("flow_calibrate").Boolean() != true ||
            config.Field("auto_replenish_filament").Boolean() is not { } replenish)
            return null;
        var used = config.Field("extruders_used");
        var allowed = config.Field("flow_calib_extruders");
        var map = config.Field("extruders_replenished");
        var heads = U1Moonraker.Extruders.Length;
        if (used.ValueKind != JsonValueKind.Array || used.GetArrayLength() != heads ||
            allowed.ValueKind != JsonValueKind.Array || allowed.GetArrayLength() != heads ||
            replenish && (map.ValueKind != JsonValueKind.Array || map.GetArrayLength() != heads))
            return null;

        var applicable = new HashSet<int>();
        for (var index = 0; index < heads; index++)
        {
            if (used.At(index).Boolean() is null || allowed.At(index).Boolean() is null)
                return null;
            if ((replenish ? map.At(index).Count(0, heads - 1) : index) is not { } physical)
                return null;
            if (used.At(physical).Boolean() == true && allowed.At(physical).Boolean() == true)
                applicable.Add(physical);
        }
        return applicable.Count > 0 ? applicable.Count : null;
    }

    private static U1Calibration? ReadCalibration(JsonElement config)
    {
        var bed = config.Field("auto_bed_leveling").Boolean();
        var flow = config.Field("flow_calibrate").Boolean();
        var shaper = config.Field("shaper_calibrate").Boolean();
        var tools = config.Field("flow_calib_extruders");
        var mask = flow == true && tools.ValueKind == JsonValueKind.Array &&
            tools.GetArrayLength() == U1Moonraker.Extruders.Length
            ? tools.EnumerateArray().Select(tool => tool.Boolean()).ToArray() : null;
        // The printer's default mask is all true, even when flow is disabled or only one head calibrates.
        if (mask is null || mask.Contains(null) || !mask.Contains(true) || !mask.Contains(false))
            mask = null;
        return bed.HasValue || flow.HasValue || shaper.HasValue ? new(bed, flow, shaper, mask) : null;
    }

    private static (double?, string?) PreparationProgressForAction(int? action, JsonElement progress)
    {
        var probeState = progress.Field("probe_state").Text();
        if (action == 257 && probeState is null or "preheating" &&
            progress.Field("preheat_total_duration").NumberBetween(1, 86400) is { } duration &&
            progress.Field("preheat_remaining_time").NumberBetween(0, duration) is { } remaining)
            return (1 - remaining / duration, "Bed soak");
        if (action == 256 && probeState is null or "probing" &&
            progress.Field("total_points").Count(1) is { } points &&
            progress.Field("current_point").Count(1, points) is { } point)
            return ((double)point / points, "Mesh probe points");
        return (null, null);
    }

    private static U1Tool[] ReadTools(JsonElement status, JsonElement config)
    {
        var rfid = status.Field("filament_detect").Field("info");
        return U1Moonraker.Extruders.Select((name, index) =>
        {
            var head = status.Field(name);
            var state = head.Field("activating_move").Boolean() == true ? "switching" : head.Field("state").Text() switch
            {
                "ACTIVATE" => "active",
                "PARKED" => "parked",
                _ => "unknown"
            };
            var tag = rfid.At(index);
            var tagPresent = tag.Field("VENDOR").Text() is { } vendor &&
                !string.IsNullOrWhiteSpace(vendor) && !vendor.Equals("NONE", StringComparison.OrdinalIgnoreCase);
            var spoolPresent = config.Field("filament_exist").At(index).Boolean();
            var configuredMaterial = Material(config.Field("filament_type").At(index).Text());
            var tagMaterial = tagPresent ? Material(tag.Field("MAIN_TYPE").Text()) : null;
            var color = Color(config.Field("filament_color_rgba").At(index).Text());
            var packedColor = tag.Field("ARGB_COLOR").NumberInt64(0, uint.MaxValue);
            var rgb = tag.Field("RGB_1").Count(0, 0xFFFFFF) ?? (packedColor is { } argb ? (int)(argb & 0xFFFFFF) : null);
            var tagColor = tagPresent && rgb is { } presentColor ? $"#{presentColor:X6}" : null;
            var material = spoolPresent is false ? null : configuredMaterial ?? tagMaterial;
            var physicalColor = spoolPresent is false ? null : configuredMaterial is not null ? color ?? tagColor : tagColor;
            return new U1Tool(index + 1, head.Field("temperature").NumberBetween(-50, 500),
                head.Field("target").NumberBetween(0, 400), state, material, physicalColor);
        }).ToArray();
    }

    internal static string? Material(string? value) =>
        U1Json.SafeText(value, 24) is { } text &&
        !text.Equals("NONE", StringComparison.OrdinalIgnoreCase) &&
        text.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '+' or '/' or '.') ? text : null;

    private static string? Color(string? value) =>
        value is { Length: 8 } && uint.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _)
            ? "#" + value[..6].ToUpperInvariant() : null;
}
