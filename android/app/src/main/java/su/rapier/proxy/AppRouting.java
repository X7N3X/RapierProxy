package su.rapier.proxy;

import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.PackageManager;
import android.net.VpnService;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

import java.text.Collator;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.Set;

final class AppRouting {
    private final Context context;
    private final SharedPreferences settings;
    private final PackageManager packages;
    private final LinkedHashMap<String, String> names = new LinkedHashMap<>();

    AppRouting(Context context) {
        this.context = context;
        settings = context.getSharedPreferences("routing", Context.MODE_PRIVATE);
        packages = context.getPackageManager();
    }

    String mode() { return settings.getString("mode", "all"); }

    String siteMode() { return settings.getString("siteMode", "all"); }

    void setSiteMode(String mode) {
        if ("all".equals(mode) || "only".equals(mode) || "exclude".equals(mode))
            settings.edit().putString("siteMode", mode).apply();
    }

    boolean hasSiteRules() { return !"all".equals(siteMode()) && sites().length() > 0; }

    private Set<String> siteSet() {
        return new java.util.TreeSet<>(settings.getStringSet("sites", java.util.Collections.emptySet()));
    }

    JSONArray sites() {
        return new JSONArray(siteSet());
    }

    void updateSite(String domain, boolean add) {
        if (domain.length() > 253 || !domain.matches("(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\\.)+[a-z](?:[a-z0-9-]{0,61}[a-z0-9])?"))
            return;
        var updated = siteSet();
        if (add) updated.add(domain);
        else updated.remove(domain);
        settings.edit().putStringSet("sites", updated).apply();
    }

    void setMode(String mode) {
        if ("all".equals(mode) || "only".equals(mode) || "exclude".equals(mode))
            settings.edit().putString("mode", mode).apply();
    }

    private Set<String> selection() {
        return new LinkedHashSet<>(settings.getStringSet("apps", java.util.Collections.emptySet()));
    }

    void toggle(String id) {
        var selected = selection();
        if (!selected.remove(id) && names.containsKey(id) && selected.size() < 100) selected.add(id);
        settings.edit().putStringSet("apps", selected).apply();
    }

    JSONArray installed() throws JSONException {
        names.clear();
        var launcher = new Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_LAUNCHER);
        for (var app : packages.queryIntentActivities(launcher, 0)) {
            String id = app.activityInfo.packageName;
            if (!id.equals(context.getPackageName())) names.putIfAbsent(id, app.loadLabel(packages).toString());
        }
        var ids = new java.util.ArrayList<>(names.keySet());
        var sort = Collator.getInstance();
        ids.sort((left, right) -> sort.compare(names.get(left), names.get(right)));
        var rows = new JSONArray();
        for (var id : ids) rows.put(row(id));
        return rows;
    }

    JSONArray selected() throws JSONException {
        var rows = new JSONArray();
        for (var id : selection()) rows.put(row(id));
        return rows;
    }

    private JSONObject row(String id) throws JSONException {
        String name = names.get(id);
        if (name == null) {
            try { name = packages.getApplicationLabel(packages.getApplicationInfo(id, 0)).toString(); }
            catch (PackageManager.NameNotFoundException error) { name = id; }
            names.put(id, name);
        }
        return new JSONObject().put("id", id).put("name", name);
    }

    boolean canConnect() {
        if (!"only".equals(mode())) return true;
        for (String id : selection()) {
            try {
                if (packages.getApplicationInfo(id, 0).enabled) return true;
            } catch (PackageManager.NameNotFoundException error) { }
        }
        return false;
    }

    boolean apply(VpnService.Builder builder) throws PackageManager.NameNotFoundException {
        String mode = mode();
        if ("all".equals(mode)) return true;
        int added = 0;
        for (String id : selection()) {
            try {
                if (!packages.getApplicationInfo(id, 0).enabled) continue;
                if ("only".equals(mode)) builder.addAllowedApplication(id);
                else builder.addDisallowedApplication(id);
                added++;
            } catch (PackageManager.NameNotFoundException error) { }
        }
        if ("only".equals(mode)) {
            if (added == 0) return false;
            builder.addAllowedApplication(context.getPackageName());
        }
        return true;
    }
}
