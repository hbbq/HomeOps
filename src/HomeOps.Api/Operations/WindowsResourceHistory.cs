using System.Text.Json;

namespace HomeOps.Api.Operations;

internal sealed class WindowsResourceHistory
{
    private static readonly TimeSpan ResourceRetention = TimeSpan.FromDays(7);
    private static readonly TimeSpan BootRetention = TimeSpan.FromDays(30);
    private static readonly TimeSpan WriteInterval = TimeSpan.FromMinutes(5);
    private readonly string? path;
    private readonly ILogger logger;
    private WindowsHistoryState state = new(null, [], []);
    private DateTimeOffset? nextWrite;
    private bool loaded;
    private bool writeFailed;

    public WindowsResourceHistory(string? path, string contentRoot, ILogger logger)
    {
        this.logger = logger;
        try
        {
            this.path = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path, contentRoot);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            logger.LogWarning("The Windows history storage path is invalid");
        }
    }

    public IReadOnlyList<WindowsResourceHour> Resources => state.Resources;
    public IReadOnlyList<WindowsBoot> BootHistory => state.BootHistory;
    public DateTimeOffset? BootTime => state.LastSample?.BootTime;

    public OperationsEvent? Observe(DateTimeOffset now, ulong uptime, double? cpu, double? memory,
        WindowsNetwork? network, WindowsDiskActivity? diskActivity, WindowsGpu? gpu, IReadOnlyList<WindowsDisk> disks)
    {
        Load(now);
        var estimatedBoot = now.AddSeconds(-(double)uptime);
        var previous = state.LastSample;
        var rebooted = previous is not null && now >= previous.ObservedAt
            && uptime < previous.UptimeSeconds && estimatedBoot > previous.BootTime.AddMinutes(2);
        var bootTime = previous is null || rebooted ? estimatedBoot : previous.BootTime;
        var bootHistory = state.BootHistory.Where(boot => boot.ObservedAt >= now - BootRetention).ToList();
        if (rebooted)
        {
            bootHistory.Add(new(now, bootTime));
        }

        var hour = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero);
        var resources = state.Resources.Where(item => item.Timestamp >= now - ResourceRetention &&
            item.Timestamp <= hour).ToList();
        var index = resources.FindIndex(item => item.Timestamp == hour);
        var bucket = index < 0 ? new WindowsResourceHour(hour) : resources[index];
        bucket = bucket with
        {
            Samples = bucket.Samples + 1,
            CpuPercent = bucket.CpuPercent.Add(cpu),
            MemoryPercent = bucket.MemoryPercent.Add(memory),
            ReceiveBytesPerSecond = bucket.ReceiveBytesPerSecond.Add(network?.ReceiveBytesPerSecond),
            SendBytesPerSecond = bucket.SendBytesPerSecond.Add(network?.SendBytesPerSecond),
            DiskReadBytesPerSecond = bucket.DiskReadBytesPerSecond.Add(diskActivity?.ReadBytesPerSecond),
            DiskWriteBytesPerSecond = bucket.DiskWriteBytesPerSecond.Add(diskActivity?.WriteBytesPerSecond),
            GpuBusiestEnginePercent = bucket.GpuBusiestEnginePercent.Add(gpu?.BusiestEnginePercent),
            Disks = disks.Where(disk => disk.FreeBytes is not null).ToArray()
        };
        if (index < 0) resources.Add(bucket);
        else resources[index] = bucket;
        state = new(new(now, uptime, bootTime), bootHistory.TakeLast(64).ToArray(), resources.ToArray());
        if (rebooted || nextWrite is null || now >= nextWrite)
        {
            nextWrite = now + WriteInterval;
            Save();
        }

        return rebooted ? new($"windows:boot:{bootTime.UtcTicks}", "windows", null, "systemRestarted",
            null, now, "info", "Windows har startat om.", "transition") : null;
    }

    private void Load(DateTimeOffset now)
    {
        if (loaded || path is null) return;
        loaded = true;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 1024 * 1024) throw new InvalidDataException("Windows history size limit exceeded.");
            var loadedState = JsonSerializer.Deserialize<WindowsHistoryState>(stream);
            if (loadedState?.LastSample is not { } sample || sample.ObservedAt > now.AddMinutes(2) ||
                sample.BootTime > sample.ObservedAt || loadedState.Resources is null || loadedState.BootHistory is null)
            {
                return;
            }
            state = new(sample,
                loadedState.BootHistory.Where(item => item is not null && item.ObservedAt <= now && item.BootTime <= item.ObservedAt)
                    .OrderBy(item => item.ObservedAt).TakeLast(64).ToArray(),
                loadedState.Resources.Where(item => item is not null && item.Timestamp >= now - ResourceRetention &&
                        item.Timestamp <= now && item.Samples > 0 && item.Disks is not null)
                    .OrderBy(item => item.Timestamp).DistinctBy(item => item.Timestamp).TakeLast(168).ToArray());
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning("Could not read Windows resource history ({FailureType})", exception.GetType().Name);
        }
    }

    private void Save()
    {
        if (path is null) return;
        var temp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, state);
            }
            File.Move(temp, path, overwrite: true);
            writeFailed = false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (!writeFailed)
            {
                logger.LogWarning("Could not persist Windows resource history ({FailureType})", exception.GetType().Name);
                writeFailed = true;
            }
        }
    }
}

internal sealed record WindowsHistoryState(WindowsBootSample? LastSample, IReadOnlyList<WindowsBoot> BootHistory,
    IReadOnlyList<WindowsResourceHour> Resources);
internal sealed record WindowsBootSample(DateTimeOffset ObservedAt, ulong UptimeSeconds, DateTimeOffset BootTime);
internal sealed record WindowsBoot(DateTimeOffset ObservedAt, DateTimeOffset BootTime);

internal sealed record WindowsResourceHour(DateTimeOffset Timestamp)
{
    public int Samples { get; init; }
    public WindowsSampleAverage CpuPercent { get; init; }
    public WindowsSampleAverage MemoryPercent { get; init; }
    public WindowsSampleAverage ReceiveBytesPerSecond { get; init; }
    public WindowsSampleAverage SendBytesPerSecond { get; init; }
    public WindowsSampleAverage DiskReadBytesPerSecond { get; init; }
    public WindowsSampleAverage DiskWriteBytesPerSecond { get; init; }
    public WindowsSampleAverage GpuBusiestEnginePercent { get; init; }
    public IReadOnlyList<WindowsDisk> Disks { get; init; } = [];
}

internal readonly record struct WindowsSampleAverage(double? Value, int Observations)
{
    internal WindowsSampleAverage Add(double? sample) => sample is { } value
        ? new((Value.GetValueOrDefault() * Observations + value) / (Observations + 1), Observations + 1) : this;
}
