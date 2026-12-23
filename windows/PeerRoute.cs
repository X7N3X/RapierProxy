using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace RapierProxy;

// A host route is more specific than the TUN's default routes. Keep it only
// while this Xray session is using the server, with expiry after a process crash.
internal sealed class PeerRoute : IDisposable
{
    private const uint LeaseSeconds = 120;
    private const uint ObjectAlreadyExists = 5010;
    private const uint ManualProtocol = 3;
    private readonly object gate = new();
    private readonly System.Threading.Timer refresh;
    private RouteRow row;
    private bool disposed;

    private PeerRoute(RouteRow row)
    {
        this.row = row;
        var interval = TimeSpan.FromSeconds(40);
        refresh = new System.Threading.Timer(_ => Renew(), null, interval, interval);
    }

    public static PeerRoute? Protect(IPAddress address)
    {
        var destination = SocketAddress.Create(address);
        var underlying = FindRoute(destination);
        var length = address.AddressFamily == AddressFamily.InterNetwork ? (byte)32 : (byte)128;
        if (underlying.Destination.Length == length) return null;

        InitializeIpForwardEntry(out var route);
        route.InterfaceLuid = underlying.InterfaceLuid;
        route.InterfaceIndex = underlying.InterfaceIndex;
        route.Destination = new Prefix { Address = destination, Length = length };
        route.NextHop = underlying.NextHop;
        route.SitePrefixLength = 0;
        route.Protocol = ManualProtocol;
        route.Metric = 1;
        route.ValidLifetime = LeaseSeconds;
        route.PreferredLifetime = LeaseSeconds;
        route.Immortal = 0;
        var result = CreateIpForwardEntry2(ref route);
        if (result == ObjectAlreadyExists) return null;
        ThrowIfError(result);
        return new PeerRoute(route);
    }

    private static RouteRow FindRoute(SocketAddress address)
    {
        ThrowIfError(GetBestRoute2(IntPtr.Zero, 0, IntPtr.Zero, ref address, 0, out var route, out _));
        return route;
    }

    private void Renew()
    {
        lock (gate)
        {
            if (!disposed) SetIpForwardEntry2(ref row);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            refresh.Dispose();
            DeleteIpForwardEntry2(ref row);
        }
    }

    private static void ThrowIfError(uint result)
    {
        if (result != 0) throw new Win32Exception(unchecked((int)result));
    }

    [StructLayout(LayoutKind.Explicit, Size = 28)]
    private struct SocketAddress
    {
        [FieldOffset(0)] public ushort Family;
        [FieldOffset(4)] public uint IPv4;
        [FieldOffset(8)] public uint IPv6Part1;
        [FieldOffset(12)] public uint IPv6Part2;
        [FieldOffset(16)] public uint IPv6Part3;
        [FieldOffset(20)] public uint IPv6Part4;
        [FieldOffset(24)] public uint ScopeId;

        public static SocketAddress Create(IPAddress address)
        {
            var bytes = address.GetAddressBytes();
            if (address.AddressFamily == AddressFamily.InterNetwork)
                return new SocketAddress { Family = 2, IPv4 = BitConverter.ToUInt32(bytes) };
            return new SocketAddress
            {
                Family = 23,
                IPv6Part1 = BitConverter.ToUInt32(bytes, 0),
                IPv6Part2 = BitConverter.ToUInt32(bytes, 4),
                IPv6Part3 = BitConverter.ToUInt32(bytes, 8),
                IPv6Part4 = BitConverter.ToUInt32(bytes, 12),
                ScopeId = (uint)address.ScopeId,
            };
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Prefix
    {
        public SocketAddress Address;
        public byte Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RouteRow
    {
        public ulong InterfaceLuid;
        public uint InterfaceIndex;
        public Prefix Destination;
        public SocketAddress NextHop;
        public byte SitePrefixLength;
        public uint ValidLifetime;
        public uint PreferredLifetime;
        public uint Metric;
        public uint Protocol;
        public byte Loopback;
        public byte AutoconfigureAddress;
        public byte Publish;
        public byte Immortal;
        public uint Age;
        public uint Origin;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetBestRoute2(IntPtr luid, uint index, IntPtr source, ref SocketAddress destination,
        uint options, out RouteRow route, out SocketAddress bestSource);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void InitializeIpForwardEntry(out RouteRow route);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint CreateIpForwardEntry2(ref RouteRow route);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint SetIpForwardEntry2(ref RouteRow route);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint DeleteIpForwardEntry2(ref RouteRow route);
}
