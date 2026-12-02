using System.Net;
using System.Net.Sockets;

namespace HomeOps.Api.Displays.Physical;

internal sealed class PhysicalDisplayOptions
{
    internal const string Section = "PhysicalDisplay";

    public bool Enabled { get; set; }
    public string? ListenAddress { get; set; }
    public int Port { get; set; }
    public string? ReceiverAddress { get; set; }
    public string? Profile { get; set; }

    internal PhysicalDisplayNetwork? Network()
    {
        if (Port is < 1 or > 65535 ||
            !TryPrivateAddress(ListenAddress, out var listen) ||
            !TryPrivateAddress(ReceiverAddress, out var receiver) || listen.Equals(receiver))
        {
            return null;
        }

        return new(listen, Port, receiver);
    }

    private static bool TryPrivateAddress(string? value, out IPAddress address)
    {
        address = IPAddress.None;
        if (!IPAddress.TryParse(value, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork ||
            parsed.ToString() != value)
        {
            return false;
        }

        var bytes = parsed.GetAddressBytes();
        if (bytes[0] != 10 &&
            !(bytes[0] == 172 && bytes[1] is >= 16 and <= 31) &&
            !(bytes[0] == 192 && bytes[1] == 168))
        {
            return false;
        }

        address = parsed;
        return true;
    }
}

internal sealed record PhysicalDisplayNetwork(IPAddress ListenAddress, int Port, IPAddress ReceiverAddress)
{
    internal string Host => Port == 80 ? ListenAddress.ToString() : $"{ListenAddress}:{Port}";
    internal string Origin => $"http://{Host}";
}
