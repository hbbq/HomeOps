using System.Net.NetworkInformation;

namespace HomeOps.Api.Operations;

internal sealed class WindowsNetworkCounters(TimeProvider clock)
{
    private Dictionary<string, WindowsNetworkCounter>? previous;
    private long previousTimestamp;

    public WindowsNetwork? Read()
    {
        var now = clock.GetTimestamp();
        var interfaces = new Dictionary<string, WindowsNetworkCounter>(StringComparer.Ordinal);
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up ||
                    adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                var statistics = adapter.GetIPStatistics();
                interfaces.Add(adapter.Id, new(statistics.BytesReceived, statistics.BytesSent));
            }
        }
        catch (NetworkInformationException)
        {
            previous = null;
            return null;
        }

        var rate = Calculate(previous, interfaces, clock.GetElapsedTime(previousTimestamp, now));
        previous = interfaces;
        previousTimestamp = now;
        return rate;
    }

    internal static WindowsNetwork? Calculate(IReadOnlyDictionary<string, WindowsNetworkCounter>? before,
        IReadOnlyDictionary<string, WindowsNetworkCounter> after, TimeSpan elapsed)
    {
        if (before is null || after.Count == 0 || before.Count != after.Count || elapsed.TotalSeconds <= 0)
        {
            return null;
        }

        double received = 0;
        double sent = 0;
        foreach (var (id, current) in after)
        {
            if (!before.TryGetValue(id, out var baseline) || baseline.Received < 0 || baseline.Sent < 0 ||
                current.Received < baseline.Received || current.Sent < baseline.Sent)
            {
                return null;
            }

            received += current.Received - baseline.Received;
            sent += current.Sent - baseline.Sent;
        }

        return new(Math.Round(received / elapsed.TotalSeconds, 1),
            Math.Round(sent / elapsed.TotalSeconds, 1), after.Count);
    }
}

internal readonly record struct WindowsNetworkCounter(long Received, long Sent);
internal sealed record WindowsNetwork(double ReceiveBytesPerSecond, double SendBytesPerSecond, int InterfaceCount);
internal sealed record WindowsNetworkSample(DateTimeOffset Timestamp, double ReceiveBytesPerSecond, double SendBytesPerSecond);
