using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace RapierProxy;

internal sealed partial class MainForm
{
    private bool checking;
    private int?[] delays = [];
    private NotifyIcon? trayIcon;
    private bool exitFromTray, elevating;
    private string? captionTheme;

    private void Activate(Profile profile, int selected = -1)
    {
        var others = new List<Profile>();
        if (preferences.Profile is { } previous && previous.Url != profile.Url) others.Add(previous);
        others.AddRange((preferences.OtherProfiles ?? []).Where(p => p.Url != profile.Url));
        UpdatePreferences(preferences with { Profile = profile, Selected = selected, OtherProfiles = others.ToArray() });
        delays = [];
        error = "";
        phase = "disconnected";
        Send();
    }

    private async Task Ping(Profile profile)
    {
        checking = true;
        delays = new int?[profile.Servers.Length];
        Send();
        try
        {
            for (var start = 0; start < delays.Length && !IsDisposed; start += 5)
            {
                var configs = new JsonArray();
                foreach (var node in profile.Servers.Skip(start).Take(5))
                    configs.Add(new JsonObject { ["xrayJson"] = new JsonObject {
                        ["outbounds"] = new JsonArray(node.DeepClone()) }.ToJsonString() });
                var answer = await Task.Run(() => Xray.Invoke("pingBatch", new() {
                    ["configs"] = configs, ["timeout"] = 5, ["url"] = "https://bot.rapier.su/" }));
                var items = answer["results"]!.AsArray();
                for (var i = 0; i < configs.Count; i++)
                    delays[start + i] = items[i]?["success"]?.GetValue<bool>() == true ? items[i]!["delay"]!.GetValue<int>() : -1;
                Send();
            }
        }
        finally { checking = false; Send(); }
    }

    private void SetOption(JsonObject message)
    {
        var value = message["value"];
        var next = message["key"]?.ToString() switch
        {
            "palette" when value?.ToString() is "default" or "coral" or "amber" or "ice" or "lime" or "aqua" or "lilac" or "pink" => preferences with { Palette = value.ToString() },
            "palette" when value?.ToString() is { Length: 7 } hex && hex[0] == '#' && hex.Skip(1).All(Uri.IsHexDigit) => preferences with { Palette = hex },
            "scale" when int.TryParse(value?.ToString(), out var scale) && scale is 90 or 100 or 110 or 125 => preferences with { Scale = scale },
            "autoPing" when value is JsonValue a && a.TryGetValue<bool>(out var auto) => preferences with { AutoPing = auto },
            "black" when value is JsonValue b && b.TryGetValue<bool>(out var black) => preferences with { Black = black },
            "dim" when int.TryParse(value?.ToString(), out var dim) && dim is >= 0 and <= 75 => preferences with { Dim = dim },
            "startHidden" when value is JsonValue h && h.TryGetValue<bool>(out var hidden) => preferences with { StartHidden = hidden },
            "connectOnOpen" when value is JsonValue c && c.TryGetValue<bool>(out var connect) => preferences with { ConnectOnOpen = connect },
            "tray" when value is JsonValue t && t.TryGetValue<bool>(out var tray) => preferences with { Tray = tray },
            _ => preferences
        };
        if (next != preferences) UpdatePreferences(next);
        Send();
    }

    private void MinimizeToTray()
    {
        if (trayIcon is null)
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("Открыть RapierProxy", null, (_, _) => RestoreWindow());
            menu.Items.Add("Выйти", null, (_, _) => { exitFromTray = true; Close(); });
            trayIcon = new NotifyIcon { Icon = Icon, ContextMenuStrip = menu };
            trayIcon.DoubleClick += (_, _) => RestoreWindow();
            FormClosed += (_, _) => { trayIcon.Dispose(); menu.Dispose(); };
        }
        trayIcon.Text = Text;
        trayIcon.Visible = true;
        Hide();
    }

    private void RestoreWindow()
    {
        Show();
        WindowState = FormWindowState.Normal;
        base.Activate();
        if (trayIcon is not null) trayIcon.Visible = false;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);

    private string ResolvedTheme() => preferences.Theme == "auto"
        ? Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0 ? "dark" : "light"
        : preferences.Theme;

    private void UpdateCaption()
    {
        var status = phase switch {
            "connected" => preferences.Tun ? "VPN подключён" : "Прокси подключён",
            "connecting" => "Подключение…", "disconnecting" => "Отключение…",
            "error" => "Ошибка подключения", _ => "Отключено"
        };
        var title = $"RapierProxy — {status}";
        if (Text != title) Text = title;
        if (trayIcon is not null) trayIcon.Text = title;
        if (!IsHandleCreated) return;
        var resolved = ResolvedTheme();
        var theme = resolved + preferences.Black;
        if (captionTheme == theme) return;
        captionTheme = theme;
        int dark = resolved == "light" ? 0 : 1;
        if (DwmSetWindowAttribute(Handle, 20, ref dark, 4) != 0)
            DwmSetWindowAttribute(Handle, 19, ref dark, 4);
        var rgb = resolved switch {
            "light" => Color.FromArgb(233,241,237), _ when preferences.Black => Color.Black,
            "dark" => Color.FromArgb(13,16,26), _ => Color.FromArgb(4,17,16)
        };
        int background = ColorTranslator.ToWin32(rgb), foreground = dark == 1 ? 0xf5f5f5 : 0x202020;
        DwmSetWindowAttribute(Handle, 35, ref background, 4);
        DwmSetWindowAttribute(Handle, 36, ref foreground, 4);
    }

    private static void AddLocalHttp(JsonObject config, string mode, string[] sites)
    {
        config["inbounds"]!.AsArray().Add(new JsonObject {
            ["tag"] = "manual", ["listen"] = "127.0.0.1", ["port"] = 10809, ["protocol"] = "http"
        });
        if (!SiteRouting.Active(mode, sites)) return;
        config["outbounds"]!.AsArray().Add(new JsonObject { ["protocol"] = "freedom", ["tag"] = "direct" });
        var domains = new JsonArray();
        foreach (var site in sites) domains.Add("domain:" + site);
        var rules = new JsonArray(new JsonObject { ["type"] = "field", ["inboundTag"] = new JsonArray("manual"),
            ["domain"] = domains, ["outboundTag"] = mode == "only" ? "vpn" : "direct" });
        if (mode == "only") rules.Add(new JsonObject { ["type"] = "field", ["inboundTag"] = new JsonArray("manual"), ["outboundTag"] = "direct" });
        config["routing"] = new JsonObject { ["rules"] = rules };
    }
}
