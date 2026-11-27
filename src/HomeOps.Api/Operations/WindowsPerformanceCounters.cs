using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HomeOps.Api.Operations;

internal sealed class WindowsPerformanceCounters : IDisposable
{
    private const uint FormatDoubleWithoutCap = 0x00008200;
    private const uint MoreData = 0x800007d2;

    private CounterQuery? query;
    private IntPtr diskRead;
    private IntPtr diskWrite;
    private IntPtr gpuEngine;
    private IntPtr gpuMemory;

    public (WindowsDiskActivity? Disk, WindowsGpu? Gpu) Read()
    {
        if (query is null)
        {
            if (PdhOpenQuery(null, UIntPtr.Zero, out query) != 0)
            {
                query.Dispose();
                query = null;
                return default;
            }

            diskRead = Add(@"\PhysicalDisk(_Total)\Disk Read Bytes/sec");
            diskWrite = Add(@"\PhysicalDisk(_Total)\Disk Write Bytes/sec");
            gpuEngine = Add(@"\GPU Engine(*)\Utilization Percentage");
            gpuMemory = Add(@"\GPU Adapter Memory(*)\Dedicated Usage");
        }

        if (PdhCollectQueryData(query) != 0)
        {
            return default;
        }

        var reads = Value(diskRead);
        var writes = Value(diskWrite);
        var utilization = EngineLoad(Values(gpuEngine));
        var memory = Values(gpuMemory);
        return (reads is not null || writes is not null ? new(reads, writes) : null,
            utilization is not null || memory is not null
                ? new(utilization, memory is null ? null : (long)memory.Sum(item => item.Value)) : null);
    }

    private IntPtr Add(string path) =>
        PdhAddEnglishCounter(query!, path, UIntPtr.Zero, out var counter) == 0 ? counter : IntPtr.Zero;

    private static double? Value(IntPtr counter) =>
        counter != IntPtr.Zero && PdhGetFormattedCounterValue(counter, FormatDoubleWithoutCap, IntPtr.Zero, out var value) == 0
        && Valid(value) ? Math.Round(value.Value, 1) : null;

    private static List<(string Name, double Value)>? Values(IntPtr counter)
    {
        uint size = 0;
        if (counter == IntPtr.Zero ||
            PdhGetFormattedCounterArray(counter, FormatDoubleWithoutCap, ref size, out _, IntPtr.Zero) != MoreData
            || size is 0 or > 1024 * 1024)
        {
            return null;
        }

        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            var stride = Marshal.SizeOf<InstanceValue>();
            if (PdhGetFormattedCounterArray(counter, FormatDoubleWithoutCap, ref size, out var count, buffer) != 0
                || count == 0 || count > size / stride)
            {
                return null;
            }

            var values = new List<(string, double)>((int)count);
            for (var index = 0; index < count; index++)
            {
                var item = Marshal.PtrToStructure<InstanceValue>(IntPtr.Add(buffer, index * stride));
                var name = Marshal.PtrToStringUni(item.Name);
                if (!Valid(item.Value) || string.IsNullOrEmpty(name)) return null;
                values.Add((name, item.Value.Value));
            }
            return values;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    internal static double? EngineLoad(IReadOnlyList<(string Name, double Value)>? values)
    {
        if (values is null or { Count: 0 }) return null;
        var engines = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in values)
        {
            var from = name.IndexOf("_luid_", StringComparison.OrdinalIgnoreCase);
            var to = name.IndexOf("_engtype_", StringComparison.OrdinalIgnoreCase);
            if (from < 0 || to <= from) return null;

            // Counter instances are per process and engine. Sum for the same physical engine.
            var engine = name[from..to];
            engines[engine] = engines.GetValueOrDefault(engine) + value;
        }
        return Math.Round(Math.Clamp(engines.Values.Max(), 0, 100), 1);
    }

    private static bool Valid(CounterValue value) => value.Status is 0 or 1 && double.IsFinite(value.Value) && value.Value >= 0;

    public void Dispose() => query?.Dispose();

    [DllImport("pdh.dll", EntryPoint = "PdhOpenQueryW", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string? dataSource, UIntPtr userData, out CounterQuery query);

    [DllImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(CounterQuery query, string path, UIntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(CounterQuery query);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out CounterValue value);

    [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW")]
    private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint size, out uint count, IntPtr buffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct CounterValue
    {
        [FieldOffset(0)] public uint Status;
        [FieldOffset(8)] public double Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InstanceValue
    {
        public IntPtr Name;
        public CounterValue Value;
    }

    private sealed class CounterQuery() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => PdhCloseQuery(handle) == 0;
    }
}

internal sealed record WindowsDiskActivity(double? ReadBytesPerSecond, double? WriteBytesPerSecond);
internal sealed record WindowsGpu(double? BusiestEnginePercent, long? DedicatedBytes);
