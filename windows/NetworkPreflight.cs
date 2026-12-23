using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace RapierProxy;

internal static class NetworkPreflight
{
    private static readonly uint[] PublicAddresses = [0x01010101, 0x08080808];

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetBestInterface(uint destinationAddress, out uint interfaceIndex);

    public static string? FindCompetingTunnel()
    {
        // These are route lookups in the Windows table. No packets are sent.
        var interfaces = NetworkInterface.GetAllNetworkInterfaces();
        foreach (var address in PublicAddresses)
        {
            var adapter = FindRouteAdapter(address, interfaces);
            if (adapter is not null && IsTunnel(adapter)) return adapter.Name;
        }
        return null;
    }

    public static bool UsesRapierRoute()
    {
        var interfaces = NetworkInterface.GetAllNetworkInterfaces();
        return PublicAddresses.Any(address =>
            string.Equals(FindRouteAdapter(address, interfaces)?.Name, Xray.AdapterName, StringComparison.OrdinalIgnoreCase));
    }

    private static NetworkInterface? FindRouteAdapter(uint address, NetworkInterface[] interfaces)
    {
        if (GetBestInterface(address, out var routeInterface) != 0) return null;
        foreach (var adapter in interfaces)
        {
            if (adapter.OperationalStatus != OperationalStatus.Up) continue;
            try
            {
                if (adapter.GetIPProperties().GetIPv4Properties()?.Index == routeInterface) return adapter;
            }
            catch (NetworkInformationException) { }
        }
        return null;
    }

    private static bool IsTunnel(NetworkInterface adapter)
    {
        // Windows reports Wintun adapters such as FLClashX as IF_TYPE_PROP_VIRTUAL (53).
        return adapter.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp or (NetworkInterfaceType)53 ||
            adapter.Description.Contains("Wintun", StringComparison.OrdinalIgnoreCase) ||
            adapter.Description.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) ||
            adapter.Description.Contains("TAP-Windows", StringComparison.OrdinalIgnoreCase);
    }
}
