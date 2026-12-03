using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace HomeOps.Api.Operations;

internal sealed partial class U1M73Profile
{
    private const int MaximumCheckpoints = 10_000;
    private const int MaximumCommandBytes = 512;
    private readonly Checkpoint[] _checkpoints;
    private readonly int _fileSize;

    private U1M73Profile(Checkpoint[] checkpoints, int fileSize, long? firstLayerByte, long? endMacroByte,
        bool callsAllPhysicalFlowHeads)
    {
        _checkpoints = checkpoints;
        _fileSize = fileSize;
        StartupProgress = firstLayerByte is { } first ? ProgressAt(first) : null;
        EndMacroByte = endMacroByte;
        CallsAllPhysicalFlowHeads = callsAllPhysicalFlowHeads;
    }

    internal double? StartupProgress { get; }
    internal long? EndMacroByte { get; }
    internal bool CallsAllPhysicalFlowHeads { get; }

    // The recorder's nextByteOffset is the first position after the complete command line.
    // At or after that position, the last reached P value is authoritative for the file plan.
    internal double? ProgressAt(long position)
    {
        if (position < _checkpoints[0].NextByte || position > _fileSize)
            return null;

        var low = 0;
        var high = _checkpoints.Length;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (_checkpoints[middle].NextByte <= position) low = middle + 1;
            else high = middle;
        }
        return _checkpoints[low - 1].Percent / 100;
    }

    internal static U1M73Profile? Read(ReadOnlySpan<byte> bytes)
    {
        var checkpoints = new List<Checkpoint>(101);
        long? firstLayerByte = null;
        long? endMacroByte = null;
        var multipleEndMacros = false;
        var physicalFlowHeads = 0;
        var ambiguousFlowCall = false;
        for (var start = 0; start < bytes.Length;)
        {
            var tail = bytes[start..];
            var length = tail.IndexOfAny((byte)'\n', (byte)'\r');
            if (length < 0) length = tail.Length;
            var next = start + length;
            if (next < bytes.Length && bytes[next++] == '\r' && next < bytes.Length && bytes[next] == '\n') next++;

            var line = tail[..length];
            if (start == 0 && line.StartsWith("\uFEFF"u8)) line = line[3..];
            line = line.TrimStart(" \t"u8);
            if (!line.IsEmpty && line[0] is (byte)'M' or (byte)'m' or (byte)'S' or (byte)'s' or
                (byte)'P' or (byte)'p' or (byte)'E' or (byte)'e' or (byte)'N' or (byte)'n')
            {
                var comment = line.IndexOf((byte)';');
                if (comment >= 0) line = line[..comment];
                var prefix = Encoding.ASCII.GetString(line[..Math.Min(MaximumCommandBytes, line.Length)]);
                var match = Command().Match(prefix);
                if (match.Success)
                {
                    var arguments = prefix[match.Length..];
                    switch (match.Groups["command"].Value.ToUpperInvariant())
                    {
                        case "M73":
                            if (line.Length > MaximumCommandBytes || !TryReadPercent(arguments, out var percent))
                                return null;
                            if (percent is { } value)
                            {
                                if (checkpoints.Count > 0 && value < checkpoints[^1].Percent) return null;
                                if (checkpoints.Count == 0 || value != checkpoints[^1].Percent)
                                    checkpoints.Add(new(next, value));
                                if (checkpoints.Count > MaximumCheckpoints) return null;
                            }
                            break;
                        case "SET_PRINT_STATS_INFO":
                            var layer = CurrentLayer().Match(arguments);
                            if (firstLayerByte is null && layer.Success &&
                                int.TryParse(layer.Groups["layer"].ValueSpan, CultureInfo.InvariantCulture, out var number) && number > 0)
                                firstLayerByte = start;
                            break;
                        case "SM_PRINT_FLOW_CALIBRATE":
                            if (firstLayerByte is null)
                            {
                                var head = FlowHead().Match(arguments);
                                var mask = head.Success && line.Length <= MaximumCommandBytes
                                    ? 1 << (head.Groups["slot"].ValueSpan[0] - '0') : 0;
                                ambiguousFlowCall |= mask == 0 || (physicalFlowHeads & mask) != 0;
                                physicalFlowHeads |= mask;
                            }
                            break;
                        default:
                            multipleEndMacros |= endMacroByte.HasValue;
                            endMacroByte ??= start;
                            break;
                    }
                }
            }
            start = next;
        }

        return checkpoints.Count >= 2 ? new(checkpoints.ToArray(), bytes.Length, firstLayerByte,
            !multipleEndMacros && firstLayerByte.HasValue && endMacroByte > firstLayerByte ? endMacroByte : null,
            firstLayerByte.HasValue && physicalFlowHeads == 0b1111 && !ambiguousFlowCall) : null;
    }

    private static bool TryReadPercent(string arguments, out double? percent)
    {
        percent = null;
        var offset = 0;
        foreach (Match parameter in TimeParameter().Matches(arguments))
        {
            offset += parameter.Length;
            if (!parameter.Groups["key"].Value.Equals("P", StringComparison.OrdinalIgnoreCase)) continue;
            if (percent.HasValue || !double.TryParse(parameter.Groups["value"].ValueSpan, NumberStyles.Float,
                CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value) || value is < 0 or > 100)
                return false;
            percent = value;
        }

        var remainder = arguments.AsSpan(offset).Trim();
        return remainder.IsEmpty || remainder[0] == '*' &&
            int.TryParse(remainder[1..], NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }

    [GeneratedRegex(@"^(?:N[+-]?\d+\s*)?(?<command>M73(?![\d.])|(?:SET_PRINT_STATS_INFO|SM_PRINT_FLOW_CALIBRATE|PRINT_END|END_PRINT|SM_PRINT_END)(?=\s|$|\*))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Command();

    [GeneratedRegex(@"\G\s*(?<key>[PRQSCDE])\s*(?<value>[+-]?(?:\d+(?:\.\d*)?|\.\d+))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TimeParameter();

    [GeneratedRegex(@"(?:^|\s)CURRENT_LAYER\s*=\s*(?<layer>[+-]?\d+)(?=\s|$|\*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CurrentLayer();

    [GeneratedRegex(@"^\s+EXTRUDER\s*=\s*(?<slot>[0-3])\s*(?:\*\d+)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FlowHead();

    private readonly record struct Checkpoint(int NextByte, double Percent);
}
