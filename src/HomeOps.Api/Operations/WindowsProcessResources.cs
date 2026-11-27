using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HomeOps.Api.Operations;

internal sealed class WindowsProcessResources(TimeProvider clock)
{
    private IReadOnlyDictionary<int, ProcessReading> previous = new Dictionary<int, ProcessReading>();
    private long previousTimestamp;

    public IReadOnlyList<WindowsProcessGroup> Read(IReadOnlyList<WindowsServiceRoot> requestedRoots,
        CancellationToken cancellationToken)
    {
        var now = clock.GetTimestamp();
        var elapsed = clock.GetElapsedTime(previousTimestamp, now);
        var baseline = previous;
        var readings = new Dictionary<int, ProcessReading>();
        previous = readings;
        previousTimestamp = now;
        if (requestedRoots.Count == 0 || WindowsProcessSnapshot.Read() is not { } snapshot)
        {
            return [];
        }

        var children = snapshot.ToLookup(entry => entry.Parent, entry => entry.Id);
        var visible = snapshot.Select(entry => entry.Id).ToHashSet();
        var roots = new Dictionary<int, WindowsServiceRoot>();
        foreach (var root in requestedRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visible.Contains(root.Pid) || ReadProcess(root.Pid) is not { } reading ||
                !MatchesIdentity(root, reading.StartedAt))
            {
                continue;
            }

            roots.TryAdd(root.Pid, root);
            readings.TryAdd(root.Pid, reading);
        }

        var result = new List<WindowsProcessGroup>();
        var processorCount = GetActiveProcessorCount(0xffff);
        foreach (var root in roots.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var queue = new Queue<int>();
            var included = new HashSet<int> { root.Pid };
            queue.Enqueue(root.Pid);
            var complete = true;
            while (queue.TryDequeue(out var parent))
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var pid in children[parent])
                {
                    if (included.Contains(pid) || roots.ContainsKey(pid)) continue;
                    if (ReadProcess(pid) is not { } child)
                    {
                        complete = false;
                        continue;
                    }

                    if (child.StartedAt < readings[parent].StartedAt) continue;
                    if (!readings.TryAdd(pid, child))
                    {
                        complete = false;
                        continue;
                    }

                    included.Add(pid);
                    queue.Enqueue(pid);
                }
            }

            var current = included.Select(pid => readings[pid]).ToArray();
            double? cpuPercent = null;
            if (complete && processorCount > 0 && elapsed.TotalSeconds > 0
                && included.All(pid => baseline.TryGetValue(pid, out var old)
                    && old.StartedAt == readings[pid].StartedAt && old.CpuTime <= readings[pid].CpuTime
                    && old.Service == root.Service)
                && baseline.Values.Count(old => old.Service == root.Service) == included.Count)
            {
                var seconds = included.Sum(pid => (readings[pid].CpuTime - baseline[pid].CpuTime).TotalSeconds);
                cpuPercent = Math.Round(Math.Clamp(100 * seconds / (elapsed.TotalSeconds * processorCount), 0, 100), 2);
            }

            foreach (var pid in included)
            {
                readings[pid] = readings[pid] with { Service = root.Service };
            }

            result.Add(new(root.Service, root.Scope, current.Length, complete,
                complete ? current.Sum(process => process.PrivateBytes) : null, cpuPercent));
        }

        return result;
    }

    internal static bool MatchesIdentity(WindowsServiceRoot root, DateTimeOffset processStartedAt) =>
        (processStartedAt - root.StartedAt).Duration() < TimeSpan.FromMilliseconds(1);

    private static ProcessReading? ReadProcess(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var reading = new ProcessReading(process.StartTime.ToUniversalTime(), process.TotalProcessorTime,
                process.PrivateMemorySize64, null);
            return process.HasExited ? null : reading;
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or Win32Exception)
        {
            return null;
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetActiveProcessorCount(ushort groupNumber);

    private sealed record ProcessReading(DateTimeOffset StartedAt, TimeSpan CpuTime, long PrivateBytes, string? Service);
}

internal sealed record WindowsServiceRoot(string Service, int Pid, DateTimeOffset StartedAt, string Scope = "bqManaged");
internal sealed record WindowsProcessGroup(string Service, string Scope, int ObservedProcesses, bool Complete, long? PrivateBytes,
    double? CpuPercent);

internal static class WindowsProcessSnapshot
{
    internal static List<(int Id, int Parent, string Executable)>? Read()
    {
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid) return null;
        var entry = new NativeProcessEntry { Size = (uint)Marshal.SizeOf<NativeProcessEntry>(), ExeFile = "" };
        var processes = new List<(int Id, int Parent, string Executable)>();
        if (!Process32First(snapshot, ref entry)) return null;
        do
        {
            if (entry.Id <= int.MaxValue && entry.ParentId <= int.MaxValue)
            {
                processes.Add(((int)entry.Id, (int)entry.ParentId, entry.ExeFile));
            }
        }
        while (Process32Next(snapshot, ref entry));

        // ERROR_NO_MORE_FILES identifies a complete walk.
        return Marshal.GetLastWin32Error() == 18 ? processes : null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(SafeFileHandle snapshot, ref NativeProcessEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(SafeFileHandle snapshot, ref NativeProcessEntry entry);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint Id;
        public UIntPtr DefaultHeap;
        public uint ModuleId;
        public uint Threads;
        public uint ParentId;
        public int BasePriority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }
}
