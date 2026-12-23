package su.rapier.proxy;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.InputStream;
import java.net.HttpURLConnection;
import java.net.Proxy;
import java.net.URL;
import java.nio.charset.StandardCharsets;

import libXray.LibXray;

final class Xray {
    private Xray() { }

    static JSONObject invoke(String method, JSONObject payload) throws Exception {
        JSONObject request = new JSONObject().put("apiVersion", 3).put("method", method)
            .put("payload", payload == null ? new JSONObject() : payload);
        JSONObject response = new JSONObject(LibXray.invoke(request.toString()));
        if (!response.optBoolean("success")) throw new IllegalStateException(response.optString("error"));
        JSONObject data = response.optJSONObject("data");
        return data == null ? new JSONObject() : data;
    }

    static JSONObject tunnelConfig(JSONObject server, int fd, int port, AppRouting routing) throws Exception {
        JSONObject config = new JSONObject("""
            {
              "log": {"loglevel":"none"},
              "stats": {},
              "policy": {"system":{"statsOutboundDownlink":true,"statsOutboundUplink":true}},
              "inbounds": [{"tag":"tunnel","protocol":"tun","settings":{"mtu":1400}}]
            }
            """);
        if (fd >= 0) config.put("env", new JSONObject().put("xray.tun.fd", Integer.toString(fd)));
        else config.put("inbounds", new JSONArray().put(new JSONObject().put("protocol","http")
            .put("tag","tunnel").put("listen","127.0.0.1").put("port",10809)));
        config.put("metrics", new JSONObject().put("listen", "127.0.0.1:" + port));
        JSONObject outbound = new JSONObject(server.toString()).put("tag", "vpn");
        var outbounds = new JSONArray().put(outbound);
        if (routing.hasSiteRules()) {
            config.getJSONArray("inbounds").getJSONObject(0).put("sniffing", new JSONObject("""
                {"enabled":true,"destOverride":["http","tls","quic"],"routeOnly":true}
                """));
            outbounds.put(new JSONObject().put("protocol", "freedom").put("tag", "direct"));
            var only = "only".equals(routing.siteMode());
            var match = new JSONArray();
            var sites = routing.sites();
            for (int index = 0; index < sites.length(); index++) match.put("domain:" + sites.getString(index));
            var rules = new JSONArray().put(new JSONObject().put("type", "field").put("domain", match)
                .put("outboundTag", only ? "vpn" : "direct"));
            if (only) rules.put(new JSONObject().put("type", "field").put("inboundTag", new JSONArray().put("tunnel"))
                .put("outboundTag", "direct"));
            config.put("routing", new JSONObject().put("domainStrategy", "AsIs").put("rules", rules));
        }
        if (fd < 0 || routing.hasSiteRules()) {
            config.put("observatory", new JSONObject("""
                {"subjectSelector":["vpn"],"probeUrl":"https://bot.rapier.su/","probeInterval":"15m"}
                """));
        }
        config.put("outbounds", outbounds);
        return config;
    }

    static long[] traffic(int port) throws Exception {
        JSONObject data = metrics(port);
        JSONObject counters = data.getJSONObject("stats").getJSONObject("outbound").optJSONObject("vpn");
        if (counters == null) return new long[] {0, 0};
        return new long[] {counters.optLong("downlink"), counters.optLong("uplink")};
    }

    static boolean vpnAlive(int port) throws Exception {
        JSONObject status = metrics(port).optJSONObject("observatory");
        JSONObject vpn = status == null ? null : status.optJSONObject("vpn");
        return vpn != null && vpn.optBoolean("alive");
    }

    private static JSONObject metrics(int port) throws Exception {
        HttpURLConnection request = (HttpURLConnection) new URL("http://127.0.0.1:" + port + "/debug/vars")
            .openConnection(Proxy.NO_PROXY);
        request.setConnectTimeout(800);
        request.setReadTimeout(1200);
        try (InputStream body = request.getInputStream()) {
            // Android 9 can run this app, but its InputStream has no readNBytes.
            byte[] buffer = new byte[32768];
            int used = 0;
            for (int count; used < buffer.length && (count = body.read(buffer, used, buffer.length - used)) > 0; )
                used += count;
            return new JSONObject(new String(buffer, 0, used, StandardCharsets.UTF_8));
        } finally {
            request.disconnect();
        }
    }
}
