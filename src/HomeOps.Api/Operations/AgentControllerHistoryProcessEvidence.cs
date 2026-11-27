using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace HomeOps.Api.Operations;

internal static class AgentControllerProcessEvidence
{
    internal static IReadOnlyList<DateTimeOffset>? ChildStartTimes(string stateFile)
    {
        if (!OperatingSystem.IsWindows()) return null;

        try
        {
            using var stateStream = new FileStream(stateFile, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (stateStream.Length > 128 * 1024) return null;
            using var state = JsonDocument.Parse(stateStream);
            var root = state.RootElement.GetProperty("root");
            var rootId = root.GetProperty("pid").GetInt32();
            var createdAt = root.GetProperty("created").GetDateTimeOffset();
            var executable = AgentHistoryLog.Text(root, "executable");
            if (!IsPython(Path.GetFileName(executable ?? "")) || AgentHistoryLog.Text(root, "commandLine")
                ?.Contains("runner.py", StringComparison.OrdinalIgnoreCase) != true)
            {
                return null;
            }

            using var runner = Process.GetProcessById(rootId);
            if (runner.HasExited || Math.Abs((new DateTimeOffset(runner.StartTime.ToUniversalTime()) -
                    createdAt).TotalSeconds) >= 2 ||
                !string.Equals(runner.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return ReadPythonDescendants(rootId);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            ArgumentException or Win32Exception or InvalidOperationException or JsonException or
            KeyNotFoundException or FormatException or OverflowException or NotSupportedException)
        {
            return null;
        }
    }

    // The claim is a separate, qualified inference. A stale snapshot or multiple plausible
    // claims cannot establish project identity even when the runner process is proven live.
    internal static string? ClaimedProject(string file, AgentHistoryRun run, DateTimeOffset now)
    {
        var state = run.Stage switch
        {
            "implement" => "implementation_in_progress",
            "review" => "automated_review",
            _ => null
        };
        if (state is null || run.StartedAt is not { } start) return null;

        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete);
            if (stream.Length > 16 * 1024 * 1024) return null;
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (!root.TryGetProperty("schema_version", out var version) || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var schema) || schema != 1)
            {
                return null;
            }
            var refreshed = OperationsJson.ObservationTime(root, "refreshed_at", now);
            if (refreshed < start || now - refreshed > TimeSpan.FromMinutes(4)) return null;

            string? candidate = null;
            foreach (var repo in root.GetProperty("repositories").EnumerateObject())
            {
                var name = AgentHistoryLog.ValidRepository(repo.Name);
                if (name is null || !repo.Value.TryGetProperty("items", out var items) ||
                    items.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var item in items.EnumerateArray())
                {
                    if (AgentHistoryLog.Text(item, "state") != state ||
                        !item.TryGetProperty("updated_at", out var updated) ||
                        updated.ValueKind != JsonValueKind.String || !updated.TryGetDateTimeOffset(out var at) ||
                        at < start.AddSeconds(-2) || at > refreshed.AddSeconds(5))
                    {
                        continue;
                    }

                    if (candidate is not null) return null;
                    candidate = AgentHistoryLog.Project(name);
                }
            }
            return candidate;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidDataException or InvalidOperationException or JsonException or KeyNotFoundException)
        {
            return null;
        }
    }

    private static List<DateTimeOffset>? ReadPythonDescendants(int rootId)
    {
        if (WindowsProcessSnapshot.Read() is not { } inventory)
            return null;

        var processStarts = new List<DateTimeOffset>();
        var pythonProcesses = inventory.Where(process => IsPython(process.Executable)).ToArray();

        var descendants = new HashSet<int> { rootId };
        for (var depth = 0; depth < 4; depth++)
        {
            var children = pythonProcesses.Where(process => descendants.Contains(process.Parent)
                && !descendants.Contains(process.Id)).Select(process => process.Id).ToArray();
            if (children.Length == 0) break;
            foreach (var child in children)
            {
                descendants.Add(child);
                try
                {
                    using var process = Process.GetProcessById(child);
                    if (!process.HasExited)
                    {
                        processStarts.Add(process.StartTime.ToUniversalTime());
                    }
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException) { }
            }
        }
        return processStarts;
    }

    private static bool IsPython(string name) =>
        name.Equals("python.exe", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("pythonw.exe", StringComparison.OrdinalIgnoreCase);
}
