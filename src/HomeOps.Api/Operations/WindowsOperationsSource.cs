using System.Runtime.InteropServices;
using Microsoft.Extensions.Options;

namespace HomeOps.Api.Operations;

internal sealed class WindowsOperationsSource(IOptions<OperationsOptions> settings, TimeProvider timeProvider,
    IWebHostEnvironment environment, ILogger<WindowsOperationsSource> logger,
    BqServicesOperationsSource services) : IOperationsSource, IDisposable
{
    private const int HistoryCapacity = 48;
    private readonly WindowsResourceHistory history = new(settings.Value.Windows.HistoryPath, environment.ContentRootPath, logger);
    private readonly WindowsNetworkCounters networkCounters = new(timeProvider);
    private readonly WindowsPerformanceCounters performanceCounters = new();
    private readonly WindowsProcessResources processResources = new(timeProvider);
    private readonly WindowsResourceWarnings warnings = new();
    private readonly Queue<WindowsCpuSample> memoryHistory = new();
    private readonly Queue<WindowsNetworkSample> networkHistory = new();
    private readonly WindowsOperationsSourceOptions options = settings.Value.Windows;
    private readonly Queue<WindowsCpuSample> cpuHistory = new();
    private SystemTimes? previousCpuTimes;

    public string Key => "windows";
    public OperationsSourceOptions Options => options;

    public Task<OperationsReading> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
        {
            return Task.FromResult(new OperationsReading(null, null));
        }

        var timer = System.Diagnostics.Stopwatch.StartNew();
        var observedAt = timeProvider.GetUtcNow();
        var cpuPercent = ReadCpuPercent();
        if (cpuPercent is { } percent)
        {
            Append(cpuHistory, new(observedAt, percent));
        }

        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        var memoryKnown = GlobalMemoryStatusEx(ref memory)
            && memory.TotalPhysical > 0
            && memory.AvailablePhysical <= memory.TotalPhysical;
        var disks = new List<WindowsDisk>();
        var driveNames = (options.Drives ?? []).Select(DriveName).OfType<string>().Distinct(StringComparer.Ordinal);
        foreach (var driveName in driveNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ReadDisk(driveName) is { } disk)
            {
                disks.Add(disk);
            }
        }

        ulong? memoryUsed = memoryKnown ? memory.TotalPhysical - memory.AvailablePhysical : null;
        ulong? memoryTotal = memoryKnown ? memory.TotalPhysical : null;
        var memoryPercent = memoryUsed is { } used && memoryTotal is { } total
            ? (double?)Math.Round(100d * used / total, 1) : null;
        if (memoryPercent is { } memoryValue)
        {
            Append(memoryHistory, new(observedAt, memoryValue));
        }

        var network = networkCounters.Read();
        if (network is not null)
        {
            Append(networkHistory, new(observedAt, network.ReceiveBytesPerSecond, network.SendBytesPerSecond));
        }
        var (diskActivity, gpu) = performanceCounters.Read();
        var (rootsObservedAt, roots) = services.GetResourceRoots();
        var serviceRootsKnown = rootsObservedAt is { } rootTime &&
            observedAt - rootTime < TimeSpan.FromSeconds(Math.Max(1, services.Options.StaleAfterSeconds));
        var processGroups = processResources.Read(serviceRootsKnown ? roots : [], cancellationToken);
        var uptime = GetTickCount64() / 1000;
        cancellationToken.ThrowIfCancellationRequested();
        var observedDisks = disks.ToArray();
        var events = warnings.Observe(observedAt, options.IntervalSeconds, cpuPercent, memoryPercent, observedDisks);
        if (history.Observe(observedAt, uptime, cpuPercent, memoryPercent, network, diskActivity, gpu, observedDisks) is { } boot)
        {
            events.Add(boot);
        }
        var data = new WindowsData(cpuPercent, memoryUsed, memoryTotal, uptime, observedDisks,
            cpuHistory.ToArray(), memoryHistory.ToArray(), network, networkHistory.ToArray(), diskActivity, gpu,
            history.BootTime, history.BootHistory, history.Resources, serviceRootsKnown, processGroups,
            Math.Round(timer.Elapsed.TotalMilliseconds, 1));
        return Task.FromResult(new OperationsReading(data, observedAt, Events: events));
    }

    private static void Append<T>(Queue<T> queue, T sample)
    {
        queue.Enqueue(sample);
        if (queue.Count > HistoryCapacity) queue.Dequeue();
    }

    public void Dispose() => performanceCounters.Dispose();


    private double? ReadCpuPercent()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
        {
            previousCpuTimes = null;
            return null;
        }

        var previous = previousCpuTimes;
        var current = new SystemTimes(idle.Ticks, kernel.Ticks, user.Ticks);
        previousCpuTimes = current;
        if (previous is not { } baseline
            || current.Idle < baseline.Idle
            || current.Kernel < baseline.Kernel
            || current.User < baseline.User)
        {
            return null;
        }

        // Kernel includes idle. Sum kernel and user deltas before subtracting idle.
        var total = (double)(current.Kernel - baseline.Kernel) + (current.User - baseline.User);
        var idleDelta = current.Idle - baseline.Idle;
        return total > 0 && idleDelta <= total ? Math.Round(100 * (total - idleDelta) / total, 1) : null;
    }

    private static string? DriveName(string? configuredDrive)
    {
        var trimmed = configuredDrive?.Trim().TrimEnd('\\', '/') ?? string.Empty;
        return (trimmed.Length == 1 || trimmed.Length == 2 && trimmed[1] == ':') && char.IsAsciiLetter(trimmed[0])
            ? $"{char.ToUpperInvariant(trimmed[0])}:"
            : null;
    }

    private static WindowsDisk? ReadDisk(string name)
    {
        try
        {
            var disk = new DriveInfo(name);
            if (disk.DriveType is DriveType.Network or DriveType.Removable or DriveType.CDRom or DriveType.Ram)
            {
                return null;
            }

            if (disk.DriveType == DriveType.Fixed && disk.IsReady)
            {
                var total = disk.TotalSize;
                var free = disk.AvailableFreeSpace;
                if (total > 0 && free >= 0 && free <= total)
                {
                    return new(name, free, total);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A single unavailable drive does not affect the other Windows observations.
        }

        return new(name, null, null);
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out NativeFileTime idle, out NativeFileTime kernel, out NativeFileTime user);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [DllImport("kernel32.dll")]
    private static extern ulong GetTickCount64();

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileTime
    {
        public uint Low;
        public uint High;
        public readonly ulong Ticks => ((ulong)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    private readonly record struct SystemTimes(ulong Idle, ulong Kernel, ulong User);
}

internal sealed record WindowsData(double? CpuPercent, ulong? MemoryUsedBytes, ulong? MemoryTotalBytes,
    ulong UptimeSeconds, IReadOnlyList<WindowsDisk> Disks, IReadOnlyList<WindowsCpuSample> CpuHistory,
    IReadOnlyList<WindowsCpuSample> MemoryHistory, WindowsNetwork? Network,
    IReadOnlyList<WindowsNetworkSample> NetworkHistory, WindowsDiskActivity? DiskActivity, WindowsGpu? Gpu,
    DateTimeOffset? BootTime, IReadOnlyList<WindowsBoot> BootHistory, IReadOnlyList<WindowsResourceHour> ResourceHistory,
    bool ServiceRootsKnown, IReadOnlyList<WindowsProcessGroup> ProcessGroups, double CollectionMilliseconds);

internal sealed record WindowsDisk(string Name, long? FreeBytes, long? TotalBytes);
internal sealed record WindowsCpuSample(DateTimeOffset Timestamp, double Value);
