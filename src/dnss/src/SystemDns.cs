using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Dnss;

internal static class SystemDns
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(5);

    public static IReadOnlyList<IPEndPoint> Merge(
        IReadOnlyList<IPEndPoint> configured,
        IEnumerable<IPAddress> systemServers,
        IPAddress listenAddress)
    {
        var result = new List<IPEndPoint>(configured);
        var seen = new HashSet<IPEndPoint>(configured);
        foreach (var address in systemServers)
        {
            if (address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            {
                continue;
            }

            // Avoid querying dnss itself.
            if (address.Equals(listenAddress))
            {
                continue;
            }

            var endpoint = new IPEndPoint(address, 53);
            if (seen.Add(endpoint))
            {
                result.Add(endpoint);
            }
        }

        return result;
    }

    public static IReadOnlyList<IPAddress> GetServers()
    {
        var servers = new List<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up
                    || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                foreach (var address in nic.GetIPProperties().DnsAddresses)
                {
                    if (!address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any))
                    {
                        servers.Add(address);
                    }
                }
            }
        }
        catch (NetworkInformationException)
        {
            // Fall back to configured upstreams.
        }

        return servers;
    }
}
