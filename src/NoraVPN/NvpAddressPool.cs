using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace Nvp;

internal readonly record struct NvpAddressPool(uint Network, int PrefixLength, uint Broadcast)
{
    internal static NvpAddressPool Parse(string cidr)
    {
        if (!IPNetwork.TryParse(cidr, out var network) ||
            network.BaseAddress.AddressFamily != AddressFamily.InterNetwork || network.ToString() != cidr ||
            network.PrefixLength is < 16 or > 24)
            throw new InvalidDataException("A canonical IPv4 tunnel CIDR from /16 to /24 is required.");
        var start = Number(network.BaseAddress);
        if (start >> 24 is 0 or 127 or >= 224)
            throw new InvalidDataException("Invalid tunnel network.");
        return new(start, network.PrefixLength, start | (uint.MaxValue >> network.PrefixLength));
    }

    internal static NvpAddressPool For(NvpTunnelConfig tunnel)
    {
        var pool = Parse(tunnel.Cidr);
        if (!pool.IsHost(tunnel.ClientIp) || !pool.IsHost(tunnel.ServerIp) || tunnel.ClientIp == tunnel.ServerIp)
            throw new InvalidDataException("The client and relay must be distinct addresses in the tunnel subnet.");
        return pool;
    }

    internal bool IsHost(string? value, bool managed = false)
        => IPAddress.TryParse(value, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork &&
           ip.ToString() == value && Number(ip) >= Network + (managed ? 10u : 1u) && Number(ip) < Broadcast;

    internal string Allocate(ISet<string> reserved, Func<string, bool>? inUse = null)
    {
        Span<byte> octets = stackalloc byte[4];
        for (var address = Network + 10; address < Broadcast; address++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(octets, address);
            var candidate = new IPAddress(octets).ToString();
            if (!reserved.Contains(candidate) && inUse?.Invoke(candidate) != true) return candidate;
        }
        throw new InvalidOperationException("No free KRot client IP addresses remain in the configured tunnel subnet.");
    }

    private static uint Number(IPAddress ip) => BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());
}
