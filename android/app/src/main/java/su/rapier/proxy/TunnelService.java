package su.rapier.proxy;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.Intent;
import android.net.ConnectivityManager;
import android.net.LinkProperties;
import android.net.Network;
import android.net.VpnService;
import android.os.ParcelFileDescriptor;

import org.json.JSONArray;
import org.json.JSONObject;

import java.net.HttpURLConnection;
import java.net.InetAddress;
import java.net.Proxy;
import java.net.URL;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

import libXray.LibXray;

public final class TunnelService extends VpnService {
    static final String CONNECT = "su.rapier.proxy.CONNECT";
    static final String DISCONNECT = "su.rapier.proxy.DISCONNECT";
    private static final String CHANNEL = "rapier_tunnel";
    private static final int NOTIFICATION = 1;
    private static final ExecutorService work = Executors.newSingleThreadExecutor();
    private static volatile Snapshot snapshot = Snapshot.inactive("disconnected", "");

    record Snapshot(String phase, String error, String server, long startedAt, int port) {
        static Snapshot inactive(String phase, String error) {
            return new Snapshot(phase, error, "", 0, 0);
        }
    }

    private ParcelFileDescriptor tunnel;
    private volatile boolean stopped;
    static volatile boolean managed;
    private boolean started;
    private boolean coreStarted;

    static Snapshot snapshot() {
        return snapshot;
    }

    static void prepare() {
        snapshot = Snapshot.inactive("connecting", "");
    }

    static void failToStart() {
        snapshot = Snapshot.inactive("error", "Не удалось запустить VPN. Попробуй ещё раз.");
    }

    static void failToStart(String message) {
        snapshot = Snapshot.inactive("error", message);
    }

    static void clearError() {
        if ("error".equals(snapshot.phase())) snapshot = Snapshot.inactive("disconnected", "");
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        if (intent == null) {
            stopSelf(startId);
            return START_NOT_STICKY;
        }
        String action = intent.getAction();
        boolean systemStart = action == null || SERVICE_INTERFACE.equals(action);
        if (DISCONNECT.equals(action)) {
            if (managed) return START_NOT_STICKY;
            stopped = true;
            snapshot = Snapshot.inactive("disconnecting", "");
            work.execute(() -> shutdown(startId));
        } else if ((CONNECT.equals(action) || systemStart) && !started) {
            managed = systemStart || (android.os.Build.VERSION.SDK_INT >= 29 && isAlwaysOn());
            prepare();
            started = true;
            stopped = false;
            try {
                startForeground(NOTIFICATION, notification("Подключаем VPN…"));
            } catch (RuntimeException error) {
                failToStart();
                stopSelf(startId);
                return START_NOT_STICKY;
            }
            String candidates = systemStart ? null : intent.getStringExtra("servers");
            work.execute(() -> start(candidates, startId));
        }
        return START_NOT_STICKY;
    }

    private Notification notification(String status) {
        NotificationManager manager = getSystemService(NotificationManager.class);
        manager.createNotificationChannel(new NotificationChannel(CHANNEL, "Подключение RapierProxy", NotificationManager.IMPORTANCE_LOW));
        int flags = PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE;
        PendingIntent open = PendingIntent.getActivity(this, 0, new Intent(this, MainActivity.class), flags);
        PendingIntent stop = PendingIntent.getService(this, 1, new Intent(this, TunnelService.class).setAction(DISCONNECT), flags);
        var builder = new Notification.Builder(this, CHANNEL).setSmallIcon(su.rapier.proxy.R.drawable.rapier_status)
            .setContentTitle("RapierProxy").setContentText(status).setContentIntent(open).setOngoing(true)
            .setOnlyAlertOnce(true);
        if (!managed) builder.addAction(new Notification.Action.Builder(null, "Отключить", stop).build());
        return builder.build();
    }

    private void start(String candidates, int startId) {
        try {
            var storage = new Profiles(this);
            boolean tunMode = storage.option("tun", true);
            var routing = new AppRouting(this);
            JSONArray servers;
            if (candidates == null) {
                var collection = storage.read();
                var active = collection.has("active") ? collection.optJSONObject("active") : collection;
                servers = active == null ? new JSONArray() : Profiles.candidates(active);
                if (!tunMode || servers.length() == 0 || !routing.canConnect() ||
                    ("only".equals(routing.siteMode()) && !routing.hasSiteRules()) ||
                    (active.optLong("expiry") > 0 && active.optLong("expiry") <= System.currentTimeMillis() / 1000) ||
                    (active.optLong("limit") > 0 && active.optLong("used") >= active.optLong("limit"))) {
                    failToStart("Для постоянного VPN включи TUN, проверь подписку и правила маршрутизации.");
                    stopForeground(STOP_FOREGROUND_REMOVE);
                    stopSelf(startId);
                    return;
                }
            } else servers = new JSONArray(candidates);
            if (tunMode) {
                String dns = underlyingDns();
                var builder = new Builder().setSession("RapierProxy").setMtu(1400)
                    .addAddress("172.31.254.1", 30).addAddress("fd42:7261:7069::1", 126)
                    .addDnsServer("1.1.1.1").addRoute("0.0.0.0", 0).addRoute("::", 0);
                if (!routing.apply(builder)) {
                    failToStart("Выбранные приложения больше недоступны. Обнови список в настройках.");
                    stopForeground(STOP_FOREGROUND_REMOVE);
                    stopSelf(startId);
                    return;
                }
                tunnel = builder.establish();
                if (tunnel == null) throw new IllegalStateException();
                LibXray.registerDialerController(fd -> protect((int) fd));
                LibXray.setDNS(fd -> protect((int) fd), dns);
            }
            for (int index = 0; index < servers.length() && !stopped; index++) {
                JSONObject node = servers.getJSONObject(index);
                try {
                    int port = Xray.invoke("getFreePorts", new JSONObject().put("count", 1)).getJSONArray("ports").getInt(0);
                    JSONObject config = Xray.tunnelConfig(node, tunMode ? tunnel.getFd() : -1, port, routing);
                    Xray.invoke("runXray", new JSONObject().put("xrayJson", config.toString()));
                    coreStarted = true;
                    if (!tunMode || routing.hasSiteRules()) {
                        boolean ready = false;
                        long deadline = android.os.SystemClock.elapsedRealtime() + 6500;
                        while (!stopped && android.os.SystemClock.elapsedRealtime() < deadline) {
                            if (Xray.vpnAlive(port)) { ready = true; break; }
                            Thread.sleep(175);
                        }
                        if (!ready) throw new IllegalStateException();
                    } else verify(port);
                    if (stopped) break;
                    String server = Profiles.serverName(node);
                    snapshot = new Snapshot("connected", "", server, System.currentTimeMillis(), port);
                    getSystemService(NotificationManager.class).notify(NOTIFICATION,
                        notification(tunMode ? "VPN подключён" : "HTTP-прокси · 127.0.0.1:10809"));
                    return;
                } catch (Exception error) {
                    stopCore();
                }
            }
        } catch (Exception | LinkageError ignored) { }
        release();
        if (!stopped) {
            snapshot = Snapshot.inactive("error", "Туннель не подтвердил передачу трафика. Проверь интернет или выбери другой сервер.");
            stopForeground(STOP_FOREGROUND_REMOVE);
            stopSelf(startId);
        }
    }

    private String underlyingDns() {
        ConnectivityManager manager = getSystemService(ConnectivityManager.class);
        Network network = manager.getActiveNetwork();
        LinkProperties properties = network == null ? null : manager.getLinkProperties(network);
        if (properties != null) {
            for (InetAddress address : properties.getDnsServers()) {
                if (address.isLoopbackAddress() || address.isLinkLocalAddress()) continue;
                String host = address.getHostAddress();
                return host.contains(":") ? "[" + host + "]:53" : host + ":53";
            }
        }
        return "1.1.1.1:53";
    }

    private static void verify(int port) throws Exception {
        HttpURLConnection request = (HttpURLConnection) new URL("https://bot.rapier.su/").openConnection(Proxy.NO_PROXY);
        request.setConnectTimeout(5500);
        request.setReadTimeout(5500);
        request.setInstanceFollowRedirects(false);
        try {
            int code = request.getResponseCode();
            long[] counts = Xray.traffic(port);
            if (code < 200 || code >= 500 || counts[0] <= 0 || counts[1] <= 0) throw new IllegalStateException();
        } finally {
            request.disconnect();
        }
    }

    private void stopCore() {
        if (!coreStarted) return;
        try { Xray.invoke("stopXray", null); }
        catch (Exception ignored) { }
        coreStarted = false;
    }

    private void release() {
        stopCore();
        if (tunnel == null) return;
        try { tunnel.close(); }
        catch (Exception ignored) { }
        tunnel = null;
        try {
            LibXray.resetDNS();
            LibXray.registerDialerController(null);
        } catch (Exception | LinkageError ignored) { }
    }

    private void shutdown(int startId) {
        release();
        snapshot = Snapshot.inactive("disconnected", "");
        stopForeground(STOP_FOREGROUND_REMOVE);
        stopSelf(startId);
    }

    @Override
    public void onRevoke() {
        stopped = true;
        snapshot = Snapshot.inactive("disconnecting", "");
        stopSelf();
    }

    @Override
    public void onDestroy() {
        managed = false;
        super.onDestroy();
        stopped = true;
        Snapshot closed = snapshot;
        work.execute(() -> {
            release();
            if (snapshot == closed && !"error".equals(closed.phase())) snapshot = Snapshot.inactive("disconnected", "");
        });
    }
}
