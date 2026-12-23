package su.rapier.proxy;

import android.content.Context;
import android.content.SharedPreferences;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import android.util.Base64;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.security.KeyStore;
import java.util.HashMap;
import java.util.UUID;

import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;
import javax.net.ssl.HttpsURLConnection;

final class Profiles {
    private static final String KEY = "RapierProxyProfile";
    private static final int MAX_BODY = 1_048_576;
    private final SharedPreferences preferences;

    Profiles(Context context) {
        preferences = context.getSharedPreferences("rapier", Context.MODE_PRIVATE);
    }

    boolean option(String key, boolean fallback) { return preferences.getBoolean(key, fallback); }
    String palette() { return preferences.getString("palette", "default"); }
    static JSONArray candidates(JSONObject profile) throws Exception {
        JSONArray candidates = new JSONArray();
        JSONArray all = profile.optJSONArray("servers");
        if (all == null) return candidates;
        JSONObject manual = all.optJSONObject(profile.optInt("selected", -1));
        if (manual != null) candidates.put(manual);
        else for (int i = 0; i < Math.min(all.length(), 5); i++) candidates.put(all.getJSONObject(i));
        return candidates;
    }

    int dim() { return preferences.getInt("dim", 15); }
    int scale() { return preferences.getInt("scale", 100); }
    void setOption(String key, Object value) {
        var change = preferences.edit();
        switch (key) {
            case "tun", "autoPing", "black" -> { if (value instanceof Boolean b) change.putBoolean(key, b); }
            case "palette" -> {
                if (value instanceof String s && s.matches("default|coral|amber|ice|lime|aqua|lilac|pink|#[0-9a-fA-F]{6}")) change.putString(key, s);
            }
            case "dim" -> {
                if (value instanceof Number n && n.intValue() >= 0 && n.intValue() <= 75) change.putInt(key, n.intValue());
            }
            case "scale" -> {
                if (value instanceof Number n && (n.intValue()==90 || n.intValue()==100 || n.intValue()==110 || n.intValue()==125))
                    change.putInt(key, n.intValue());
            }
        }
        change.apply();
    }

    static String webLink(String value) {
        if (value == null) return "";
        try {
            var uri = new java.net.URI(value.trim());
            if ("https".equalsIgnoreCase(uri.getScheme()) && uri.getHost() != null && uri.getUserInfo() == null &&
                !uri.getPath().toLowerCase(java.util.Locale.ROOT).startsWith("/sub/")) return uri.toASCIIString();
        } catch (Exception ignored) { }
        return "";
    }

    String theme() {
        return preferences.getString("theme", "rapier");
    }

    void setTheme(String theme) {
        preferences.edit().putString("theme", theme).apply();
    }

    boolean animations() { return preferences.getBoolean("animations", true); }

    void setAnimations(boolean enabled) {
        preferences.edit().putBoolean("animations", enabled).apply();
    }

    String clientId() {
        String value = preferences.getString("device_id", null);
        if (value != null) return value;
        value = UUID.randomUUID().toString();
        preferences.edit().putString("device_id", value).apply();
        return value;
    }

    JSONObject read() {
        try {
            String saved = preferences.getString("profile", null);
            if (saved == null) return new JSONObject();
            byte[] bytes = Base64.decode(saved, Base64.NO_WRAP);
            Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
            cipher.init(Cipher.DECRYPT_MODE, getKey(), new GCMParameterSpec(128, bytes, 0, 12));
            return new JSONObject(new String(cipher.doFinal(bytes, 12, bytes.length - 12), StandardCharsets.UTF_8));
        } catch (Exception ignored) {
            return new JSONObject();
        }
    }

    void save(JSONObject profile) throws Exception {
        Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
        cipher.init(Cipher.ENCRYPT_MODE, getKey());
        ByteArrayOutputStream data = new ByteArrayOutputStream();
        data.write(cipher.getIV());
        data.write(cipher.doFinal(profile.toString().getBytes(StandardCharsets.UTF_8)));
        if (!preferences.edit().putString("profile", Base64.encodeToString(data.toByteArray(), Base64.NO_WRAP)).commit())
            throw new IOException("Не удалось сохранить подписку.");
    }

    private SecretKey getKey() throws Exception {
        KeyStore store = KeyStore.getInstance("AndroidKeyStore");
        store.load(null);
        if (store.getKey(KEY, null) instanceof SecretKey existing) return existing;
        KeyGenerator generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore");
        generator.init(new KeyGenParameterSpec.Builder(KEY, KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
            .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
            .build());
        return generator.generateKey();
    }

    static String serverName(JSONObject server) {
        String name = server.optString("tag", "");
        return name.trim().isEmpty() ? "Сервер Rapier" : name;
    }

    static JSONObject fetch(String address, String clientId) throws Exception {
        URL url;
        try {
            url = new URL(address);
            if (!"https".equals(url.getProtocol()) || !"bot.rapier.su".equalsIgnoreCase(url.getHost()) ||
                (url.getPort() != -1 && url.getPort() != 443) || !url.getPath().startsWith("/sub/") ||
                url.getPath().length() <= 5 || url.getUserInfo() != null || url.getQuery() != null || url.getRef() != null)
                throw new IOException();
        } catch (IOException error) {
            throw new IllegalArgumentException("Вставь ссылку подписки https://bot.rapier.su/sub/… из Rapier.");
        }

        HttpsURLConnection request = (HttpsURLConnection) url.openConnection(java.net.Proxy.NO_PROXY);
        try {
            request.setConnectTimeout(9000);
            request.setReadTimeout(11000);
            request.setInstanceFollowRedirects(false);
            request.setRequestProperty("User-Agent", "RapierProxy/0.1 (Android)");
            request.setRequestProperty("X-Device-Id", clientId);
            int status = request.getResponseCode();
            if (status < 200 || status >= 300) {
                String message = (status == 401 || status == 403 || status == 404)
                    ? "Ссылка недействительна или доступ по подписке закрыт."
                    : "Сервис подписок сейчас недоступен. Попробуй ещё раз.";
                throw new IllegalArgumentException(message);
            }
            String text;
            try (InputStream stream = request.getInputStream()) {
                ByteArrayOutputStream buffer = new ByteArrayOutputStream();
                byte[] chunk = new byte[8192];
                int count;
                while ((count = stream.read(chunk)) != -1) {
                    if (buffer.size() + count > MAX_BODY) throw new IllegalArgumentException("Ответ подписки слишком большой.");
                    buffer.write(chunk, 0, count);
                }
                text = new String(buffer.toByteArray(), StandardCharsets.UTF_8);
            }
            JSONArray outbounds;
            try {
                outbounds = Xray.invoke("convertShareLinksToXrayJson", new JSONObject().put("text", text)).getJSONArray("outbounds");
            } catch (Exception error) {
                throw new IllegalArgumentException("В ответе подписки нет поддерживаемых серверов Rapier.");
            }
            JSONArray servers = new JSONArray();
            for (int index = 0; index < outbounds.length() && servers.length() < 64; index++) {
                JSONObject node = outbounds.optJSONObject(index);
                if (node != null && "vless".equals(node.optString("protocol"))) servers.put(node);
            }
            if (servers.length() == 0) throw new IllegalArgumentException("В подписке нет VLESS-серверов.");
            HashMap<String, Long> fields = new HashMap<>();
            String header = request.getHeaderField("subscription-userinfo");
            if (header != null) {
                for (String pair : header.split(";")) {
                    String[] parts = pair.split("=", 2);
                    if (parts.length != 2) continue;
                    try {
                        long value = Long.parseLong(parts[1].trim());
                        if (value >= 0) fields.put(parts[0].trim().toLowerCase(java.util.Locale.ROOT), value);
                    } catch (NumberFormatException ignored) { }
                }
            }
            long upload = fields.getOrDefault("upload", 0L);
            long download = fields.getOrDefault("download", 0L);
            long used = Long.MAX_VALUE - upload < download ? Long.MAX_VALUE : upload + download;
            String title = request.getHeaderField("profile-title");
            if (title != null && title.regionMatches(true, 0, "base64:", 0, 7)) {
                try { title = new String(Base64.decode(title.substring(7), Base64.DEFAULT), StandardCharsets.UTF_8); }
                catch (IllegalArgumentException ignored) { title = ""; }
            }
            return new JSONObject().put("updated", System.currentTimeMillis())
                .put("name", title == null || title.trim().isEmpty() ? "Подписка Rapier" : title)
                .put("support", webLink(request.getHeaderField("support-url")))
                .put("website", webLink(request.getHeaderField("profile-web-page-url")))
                .put("url", address).put("servers", servers).put("selected", -1)
                .put("expiry", fields.getOrDefault("expire", 0L))
                .put("used", used).put("limit", fields.getOrDefault("total", 0L));
        } finally {
            request.disconnect();
        }
    }
}
