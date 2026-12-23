using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace RapierProxy;

internal static class Xray
{
    public const string AdapterName = "RapierProxy";

    [DllImport("libXray.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
    private static extern IntPtr CGoInvoke([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

    [DllImport("libXray.dll", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
    private static extern void CGoFree(IntPtr response);

    public static JsonNode Invoke(string method, JsonObject? payload = null)
    {
        var request = new JsonObject { ["apiVersion"] = 3, ["method"] = method, ["payload"] = payload ?? new() };
        var pointer = CGoInvoke(request.ToJsonString());
        if (pointer == IntPtr.Zero) throw new InvalidOperationException("Xray returned no response.");
        try
        {
            var reply = JsonNode.Parse(Marshal.PtrToStringUTF8(pointer)!)!;
            if (reply["success"]?.GetValue<bool>() != true)
                throw new InvalidOperationException(reply["error"]?.ToString());
            return reply["data"] ?? new JsonObject();
        }
        finally { CGoFree(pointer); }
    }

    public static async Task<JsonObject> ResolveServer(JsonObject server, CancellationToken cancellationToken)
    {
        var outbound = server.DeepClone().AsObject();
        var endpoint = ServerEndpoint(outbound);
        if (endpoint?["address"] is not JsonValue value || !value.TryGetValue<string>(out var host) ||
            IPAddress.TryParse(host, out _))
            return outbound;

        var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
        var address = addresses.FirstOrDefault(item => item.AddressFamily == AddressFamily.InterNetwork) ??
            addresses.FirstOrDefault() ?? throw new SocketException((int)SocketError.HostNotFound);
        var stream = outbound["streamSettings"];
        if (stream?["tlsSettings"] is JsonObject tls && string.IsNullOrWhiteSpace(tls["serverName"]?.ToString()))
            tls["serverName"] = host;
        if (stream?["wsSettings"] is JsonObject ws && string.IsNullOrWhiteSpace(ws["host"]?.ToString()) &&
            ws["headers"]?["Host"] is null)
            ws["host"] = host;
        endpoint["address"] = address.ToString();
        return outbound;
    }

    public static IPAddress GetServerAddress(JsonObject resolved) =>
        IPAddress.Parse(ServerEndpoint(resolved)?["address"]?.ToString() ?? "");

    private static JsonNode? ServerEndpoint(JsonObject outbound)
    {
        var settings = outbound["settings"];
        return settings?["vnext"] is JsonArray legacy && legacy.Count > 0 ? legacy[0] : settings;
    }

    public static JsonObject BridgeConfig(JsonObject server, int port, int metricsPort, string password)
    {
        var core = JsonNode.Parse("""
            {
              "log": {"loglevel":"none"},
              "metrics": {"listen":""},
              "stats": {},
              "policy": {"system":{"statsInboundDownlink":true,"statsInboundUplink":true}},
              "inbounds": [{
                "tag":"tunnel","protocol":"socks","listen":"127.0.0.1","port":0,
                "settings":{"auth":"password","udp":true,"accounts":[{"user":"rapier","pass":""}]}
              }],
              "outbounds": []
            }
            """)!.AsObject();
        core["metrics"]!["listen"] = $"127.0.0.1:{metricsPort}";
        core["inbounds"]![0]!["port"] = port;
        core["inbounds"]![0]!["settings"]!["accounts"]![0]!["pass"] = password;
        var outbound = server.DeepClone();
        outbound["tag"] = "vpn";
        core["outbounds"]!.AsArray().Add(outbound);
        return core;
    }
}
