package su.rapier.proxy;

import android.app.Activity;
import android.content.Intent;
import android.graphics.Color;
import android.net.VpnService;
import android.os.Build;
import android.os.Bundle;
import android.view.View;
import android.view.WindowInsets;
import android.view.WindowInsetsController;
import android.webkit.JavascriptInterface;
import android.webkit.WebChromeClient;
import android.webkit.WebResourceRequest;
import android.webkit.WebResourceResponse;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.widget.FrameLayout;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

import java.io.ByteArrayInputStream;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

public final class MainActivity extends Activity {
    private static final String ASSETS = "file:///android_asset/";
    private static final int PHOTO_REQUEST = 113;
    private static final int VPN_PERMISSION = 112;
    private final ExecutorService network = Executors.newSingleThreadExecutor();
    private WebView page;
    private FrameLayout frame;
    private Profiles storage;
    private AppRouting routing;
    private JSONObject profile;
    private JSONArray otherProfiles = new JSONArray();
    private JSONArray delays = new JSONArray();
    private static volatile boolean checking;
    private boolean importing;
    private boolean requestingPermission;
    private boolean readingTraffic;
    private long received;
    private long sent;
    private int lastPort;

    @Override
    public void onCreate(Bundle state) {
        super.onCreate(state);
        storage = new Profiles(this);
        routing = new AppRouting(this);
        var stored = storage.read();
        profile = stored.has("active") ? stored.optJSONObject("active") : stored;
        if (profile == null) profile = new JSONObject();
        if (stored.optJSONArray("others") != null) otherProfiles = stored.optJSONArray("others");
        requestingPermission = state != null && state.getBoolean("permission");
        frame = new FrameLayout(this);
        page = new WebView(this);
        page.getSettings().setJavaScriptEnabled(true);
        page.getSettings().setAllowContentAccess(false);
        page.getSettings().setAllowFileAccess(false);
        page.getSettings().setBlockNetworkLoads(true);
        page.getSettings().setSupportMultipleWindows(false);
        page.addJavascriptInterface(new Bridge(), "RapierAndroid");
        page.setWebChromeClient(new WebChromeClient());
        page.setWebViewClient(new WebViewClient() {
            @Override
            public boolean shouldOverrideUrlLoading(WebView view, WebResourceRequest request) {
                return true;
            }

            @Override
            public WebResourceResponse shouldInterceptRequest(WebView view, WebResourceRequest request) {
                String uri = request.getUrl().toString();
                if (uri.equals(ASSETS + "index.html") || uri.equals(ASSETS + "styles.css") ||
                    uri.equals(ASSETS + "app.js") || uri.equals(ASSETS + "rapier.svg") ||
                    uri.equals(ASSETS + "fjord.webp"))
                    return null;
                return new WebResourceResponse("text/plain", "utf-8", new ByteArrayInputStream(new byte[0]));
            }
        });
        frame.addView(page);
        if (Build.VERSION.SDK_INT >= 30) {
            getWindow().setDecorFitsSystemWindows(false);
            frame.setOnApplyWindowInsetsListener((view, insets) -> {
                var padding = insets.getInsets(WindowInsets.Type.systemBars() | WindowInsets.Type.displayCutout() | WindowInsets.Type.ime());
                view.setPadding(padding.left, padding.top, padding.right, padding.bottom);
                return WindowInsets.CONSUMED;
            });
        }
        setContentView(frame);
        applyColors(storage.theme());
        page.loadUrl(ASSETS + "index.html");
    }

    @Override
    protected void onSaveInstanceState(Bundle state) {
        state.putBoolean("permission", requestingPermission);
        super.onSaveInstanceState(state);
    }

    private void applyColors(String theme) {
        theme = resolvedTheme(theme);
        int background = Color.parseColor(switch (theme) {
            case "light" -> "#f2f4f3";
            case "dark" -> "#141519";
            default -> "#070b09";
        });
        boolean light = "light".equals(theme);
        frame.setBackgroundColor(background);
        page.setBackgroundColor(background);
        if (Build.VERSION.SDK_INT >= 30) {
            WindowInsetsController controller = getWindow().getInsetsController();
            if (controller != null) {
                int mask = WindowInsetsController.APPEARANCE_LIGHT_STATUS_BARS | WindowInsetsController.APPEARANCE_LIGHT_NAVIGATION_BARS;
                controller.setSystemBarsAppearance(light ? mask : 0, mask);
            }
        } else {
            getWindow().setStatusBarColor(background);
            getWindow().setNavigationBarColor(background);
            getWindow().getDecorView().setSystemUiVisibility(light ? View.SYSTEM_UI_FLAG_LIGHT_STATUS_BAR | View.SYSTEM_UI_FLAG_LIGHT_NAVIGATION_BAR : 0);
        }
    }

    private String resolvedTheme(String theme) {
        if (!"auto".equals(theme)) return theme;
        var config = getResources().getConfiguration();
        return (config.uiMode & android.content.res.Configuration.UI_MODE_NIGHT_MASK)
            == android.content.res.Configuration.UI_MODE_NIGHT_YES ? "dark" : "light";
    }

    private final class Bridge {
        @JavascriptInterface
        public void postMessage(String input) {
            if (input == null || input.length() > 4096) return;
            runOnUiThread(() -> receive(input));
        }
    }

    private void receive(String raw) {
        if (isDestroyed()) return;
        try {
            JSONObject message = new JSONObject(raw);
            switch (message.optString("action")) {
                case "status" -> status();
                case "vpn-settings" -> startActivity(new Intent(android.provider.Settings.ACTION_VPN_SETTINGS));
                case "background-pick" -> startActivityForResult(new Intent(Intent.ACTION_OPEN_DOCUMENT)
                    .addCategory(Intent.CATEGORY_OPENABLE).setType("image/*"), PHOTO_REQUEST);
                case "background-load", "background-reset" -> background(null, "background-reset".equals(message.optString("action")));
                case "appearance" -> {
                    if (!"tun".equals(message.optString("key"))) storage.setOption(message.optString("key"), message.opt("value"));
                    send(null, false);
                }
                case "tun" -> { if (editable()) { storage.setOption("tun", message.opt("value")); send(null, false); } }
                case "ping" -> { if (editable() && servers().length() > 0) ping(); }
                case "profile-use" -> {
                    var target = otherProfiles.optJSONObject(message.optInt("value", -1));
                    if (editable() && target != null) activateProfile(target);
                }
                case "profile-link" -> {
                    String key = "support".equals(message.optString("value")) ? "support" : "website";
                    var url = Profiles.webLink(profile.optString(key));
                    if (!url.isEmpty()) startActivity(new Intent(Intent.ACTION_VIEW, android.net.Uri.parse(url)));
                }
                case "animations" -> { storage.setAnimations(message.optBoolean("value", true)); send(null, false); }
                case "site-mode" -> {
                    if (editable()) { routing.setSiteMode(message.optString("value")); send(null, false); }
                }
                case "site-add", "site-remove" -> {
                    if (editable()) {
                        routing.updateSite(message.optString("value"), "site-add".equals(message.optString("action")));
                        send(null, false);
                    }
                }
                case "routing-mode" -> {
                    if (editable()) { routing.setMode(message.optString("value")); send(null, false); }
                }
                case "routing-toggle" -> {
                    if (editable()) { routing.toggle(message.optString("value")); send(null, false); }
                }
                case "routing-pick" -> {
                    if (editable()) deliver(new JSONObject().put("installedApps", routing.installed()));
                }
                case "theme" -> {
                    String theme = message.optString("value");
                    if ("rapier".equals(theme) || "dark".equals(theme) || "light".equals(theme) || "auto".equals(theme)) {
                        storage.setTheme(theme);
                        applyColors(theme);
                        send(null, false);
                    }
                }
                case "import" -> { if (editable()) importProfile(message.optString("value")); }
                case "refresh" -> { if (editable() && profile.has("url")) importProfile(profile.optString("url")); }
                case "select" -> {
                    int index = message.optInt("value", -2);
                    if (editable() && index >= -1 && index < servers().length())
                        save(new JSONObject(profile.toString()).put("selected", index));
                }
                case "remove" -> {
                    if (editable()) {
                        TunnelService.clearError();
                        var next = new JSONArray(otherProfiles.toString());
                        var first = next.length() > 0 ? (JSONObject)next.remove(0) : new JSONObject();
                        saveCollection(first, next);
                        delays = new JSONArray();
                        send(null, false);
                    }
                }
                case "connect" -> { if (editable()) requestConnection(); }
                case "disconnect" -> {
                    String phase = TunnelService.snapshot().phase();
                    if ("connected".equals(phase) || "connecting".equals(phase)) {
                        startService(new Intent(this, TunnelService.class).setAction(TunnelService.DISCONNECT));
                        getWindow().getDecorView().postDelayed(this::status, 150);
                    }
                }
                default -> { }
            }
        } catch (Exception ignored) {
            send("Не удалось выполнить действие. Попробуй ещё раз.", false);
        }
    }

    private void save(JSONObject value) throws Exception {
        saveCollection(value, otherProfiles);
        send(null, false);
    }

    private void saveCollection(JSONObject active, JSONArray others) throws Exception {
        storage.save(new JSONObject().put("active", active).put("others", others));
        profile = active;
        otherProfiles = others;
    }

    private void activateProfile(JSONObject target) throws Exception {
        JSONArray next = new JSONArray();
        var url = target.getString("url");
        if (profile.has("url") && !url.equals(profile.optString("url"))) next.put(profile);
        for (int i = 0; i < otherProfiles.length(); i++) {
            var p = otherProfiles.getJSONObject(i);
            if (!url.equals(p.optString("url"))) next.put(p);
        }
        saveCollection(target, next);
        delays = new JSONArray();
        TunnelService.clearError();
        send(null, false);
    }

    private void ping() {
        var nodes = servers();
        checking = true;
        delays = new JSONArray();
        send(null, false);
        network.execute(() -> {
            JSONArray result = new JSONArray();
            String failure = null;
            try {
                for (int start = 0; start < nodes.length() && !isDestroyed(); start += 5) {
                    JSONArray configs = new JSONArray();
                    for (int i = start; i < Math.min(start + 5, nodes.length()); i++)
                        configs.put(new JSONObject().put("xrayJson", new JSONObject().put("outbounds",
                            new JSONArray().put(nodes.getJSONObject(i))).toString()));
                    var batch = Xray.invoke("pingBatch", new JSONObject().put("configs", configs)
                        .put("timeout", 5).put("url", "https://bot.rapier.su/")).getJSONArray("results");
                    for (int i = 0; i < configs.length(); i++) {
                        var item = batch.getJSONObject(i);
                        result.put(item.optBoolean("success") ? item.getInt("delay") : -1);
                    }
                    var partial = new JSONArray(result.toString());
                    runOnUiThread(() -> { delays = partial; send(null, false); });
                }
            } catch (Exception | LinkageError e) { failure = "Не удалось выполнить проверку серверов."; }
            final String feedback = failure;
            runOnUiThread(() -> { checking = false; send(feedback, false); });
        });
    }

    private void status() {
        TunnelService.Snapshot session = TunnelService.snapshot();
        int port = session.port();
        if (port != lastPort) {
            received = 0;
            sent = 0;
            lastPort = port;
        }
        if (port == 0 || readingTraffic) {
            send(null, false);
            return;
        }
        readingTraffic = true;
        network.execute(() -> {
            long[] counters;
            try { counters = Xray.traffic(port); }
            catch (Exception error) { counters = null; }
            long[] result = counters;
            runOnUiThread(() -> {
                readingTraffic = false;
                if (result != null && TunnelService.snapshot().port() == port) {
                    received = result[0];
                    sent = result[1];
                }
                send(null, false);
            });
        });
    }

    private boolean editable() {
        String phase = TunnelService.snapshot().phase();
        return !checking && !importing && !requestingPermission && ("error".equals(phase) || "disconnected".equals(phase));
    }

    private JSONArray servers() {
        JSONArray value = profile.optJSONArray("servers");
        return value == null ? new JSONArray() : value;
    }

    private void importProfile(String url) {
        importing = true;
        send(null, false);
        String id = storage.clientId();
        network.execute(() -> {
            try {
                JSONObject fetched = Profiles.fetch(url, id);
                runOnUiThread(() -> {
                    importing = false;
                    if (isDestroyed()) return;
                    try {
                        JSONObject previous = servers().optJSONObject(profile.optInt("selected", -1));
                        JSONArray next = fetched.getJSONArray("servers");
                        if (previous != null && url.equals(profile.optString("url"))) {
                            String name = Profiles.serverName(previous);
                            for (int index = 0; index < next.length(); index++) {
                                if (!name.equals(Profiles.serverName(next.getJSONObject(index)))) continue;
                                fetched.put("selected", index);
                                break;
                            }
                        }
                        activateProfile(fetched);
                        TunnelService.clearError();
                        send(null, true);
                    } catch (Exception ignored) {
                        send("Не удалось сохранить подписку на устройстве.", false);
                    }
                });
            } catch (Exception error) {
                String feedback = error instanceof IllegalArgumentException
                    ? error.getMessage() : "Не удалось загрузить подписку. Проверь соединение и попробуй ещё раз.";
                runOnUiThread(() -> {
                    importing = false;
                    send(feedback, false);
                });
            }
        });
    }

    private void requestConnection() throws Exception {
        if ("only".equals(routing.siteMode()) && !routing.hasSiteRules()) {
            TunnelService.failToStart("Добавь хотя бы один сайт в список для VPN.");
            send(null, false);
            return;
        }
        if (!routing.canConnect()) {
            TunnelService.failToStart("Выбери хотя бы одно установленное приложение в настройках маршрутизации.");
            send(null, false);
            return;
        }
        long expiry = profile.optLong("expiry");
        long limit = profile.optLong("limit");
        if (servers().length() == 0) return;
        if ((expiry > 0 && expiry <= System.currentTimeMillis() / 1000) ||
            (limit > 0 && profile.optLong("used") >= limit)) {
            send("Доступ по подписке закончился. Продли её и обнови ссылку в настройках.", false);
            return;
        }
        if (!storage.option("tun", true)) {
            if (!"all".equals(routing.mode())) {
                send("Для правил приложений включи TUN или выбери «Все приложения» для локального прокси.", false);
                return;
            }
            connect();
            return;
        }
        Intent permission = VpnService.prepare(this);
        if (permission == null) {
            connect();
            return;
        }
        requestingPermission = true;
        send(null, false);
        startActivityForResult(permission, VPN_PERMISSION);
    }

    @Override
    protected void onActivityResult(int request, int result, Intent data) {
        super.onActivityResult(request, result, data);
        if (request == PHOTO_REQUEST) {
            if (result == RESULT_OK && data != null && data.getData() != null) background(data.getData(), false);
            return;
        }
        if (request != VPN_PERMISSION) return;
        requestingPermission = false;
        if (result == RESULT_OK) connect();
        else send("Android запрашивает разрешение на VPN-подключение.", false);
    }

    private void background(android.net.Uri source, boolean reset) {
        network.execute(() -> {
            try {
                var value = Wallpaper.update(this, source, reset);
                var packet = new JSONObject().put("background", value);
                runOnUiThread(() -> { if (!isDestroyed()) deliver(packet); });
            } catch (Exception error) {
                runOnUiThread(() -> { if (!isDestroyed()) send("Не удалось открыть фото. Выбери другое изображение.", false); });
            }
        });
    }

    private void connect() {
        try {
            JSONArray candidates = Profiles.candidates(profile);
            if (candidates.length() == 0) return;
            TunnelService.prepare();
            startForegroundService(new Intent(this, TunnelService.class).setAction(TunnelService.CONNECT)
                .putExtra("servers", candidates.toString()));
        } catch (Exception error) {
            TunnelService.failToStart();
        }
        send(null, false);
    }

    private void send(String error, boolean imported) {
        if (isDestroyed()) return;
        try {
            TunnelService.Snapshot session = TunnelService.snapshot();
            JSONArray names = new JSONArray();
            JSONArray servers = servers();
            for (int index = 0; index < servers.length(); index++) names.put(Profiles.serverName(servers.getJSONObject(index)));
            JSONObject state = new JSONObject()
                .put("phase", requestingPermission ? "connecting" : session.phase())
                .put("error", session.error()).put("activeServer", session.server()).put("startedAt", session.startedAt())
                .put("received", session.port() == lastPort ? received : 0).put("sent", session.port() == lastPort ? sent : 0)
                .put("importing", importing).put("theme", storage.theme()).put("selected", profile.optInt("selected", -1))
                .put("servers", names).put("expiry", profile.optLong("expiry")).put("used", profile.optLong("used")).put("limit", profile.optLong("limit"));
            state.put("platform", "android").put("version", BuildConfig.VERSION_NAME).put("dim", storage.dim()).put("alwaysOn", TunnelService.managed).put("animations", storage.animations())
                .put("routingMode", routing.mode()).put("routingApps", routing.selected())
                .put("siteMode", routing.siteMode()).put("routingSites", routing.sites());
            JSONArray summaries = new JSONArray();
            for (int i=0; i<otherProfiles.length(); i++) {
                var p = otherProfiles.getJSONObject(i);
                summaries.put(new JSONObject().put("name", p.optString("name", "Подписка Rapier"))
                    .put("expiry", p.optLong("expiry")).put("updated", p.optLong("updated")));
            }
            state.put("otherProfiles", summaries).put("profileName", profile.optString("name", "Подписка Rapier"))
                .put("website", profile.optString("website")).put("support", profile.optString("support"))
                .put("updated", profile.optLong("updated")).put("checking", checking).put("delays", delays)
                .put("tun", storage.option("tun", true)).put("autoPing", storage.option("autoPing", false))
                .put("resolvedTheme", resolvedTheme(storage.theme())).put("palette", storage.palette())
                .put("black", storage.option("black", false)).put("scale", storage.scale());
            JSONObject packet = new JSONObject().put("state", state).put("imported", imported);
            if (error != null) packet.put("error", error);
            deliver(packet);
        } catch (JSONException ignored) { }
    }

    private void deliver(JSONObject packet) {
        page.evaluateJavascript("globalThis.rapierReceive?.(" + JSONObject.quote(packet.toString()) + ")", null);
    }

    @Override
    protected void onDestroy() {
        network.shutdown();
        page.removeJavascriptInterface("RapierAndroid");
        frame.removeView(page);
        page.destroy();
        super.onDestroy();
    }
}
