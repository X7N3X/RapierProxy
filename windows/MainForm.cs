using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace RapierProxy;

internal sealed partial class MainForm : Form
{
    private const string Page = "https://rapierproxy.local/index.html";
    private readonly WebView2 view = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(7, 11, 9) };
    private readonly string dataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RapierProxy");
    private readonly PreferenceStore store;
    private readonly bool autoConnect;
    private Preferences preferences;
    private string phase = "disconnected";
    private string error = "";
    private string activeServer = "";
    private long startedAt;
    private long received;
    private long sent;
    private int metricsPort;
    private bool importing;
    private bool readingMetrics;
    private bool readyToClose;
    private bool waitingToClose;
    private CancellationTokenSource? connecting;
    private PeerRoute? peerRoute;
    private MihomoTun? windowsTun;
    private readonly HttpClient localClient = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(2) };

    private readonly bool startup;

    public MainForm(bool autoConnect, bool startup = false)
    {
        this.startup = startup;
        Directory.CreateDirectory(dataDirectory);
        store = new PreferenceStore(dataDirectory);
        preferences = store.Read();
        this.autoConnect = autoConnect || (preferences.ConnectOnOpen && preferences.Profile is not null);
        Text = "RapierProxy — Отключено";
        Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        ClientSize = new Size(920, 580);
        MinimumSize = new Size(490, 450);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(7, 11, 9);
        Controls.Add(view);
        HandleCreated += (_, _) => UpdateCaption();
        Shown += Initialize;
        FormClosing += OnClosing;
    }

    private async void Initialize(object? sender, EventArgs args)
    {
        try
        {
            var webViewFolder = IsAdministrator() ? "WebViewAdmin" : "WebView";
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(dataDirectory, webViewFolder));
            await view.EnsureCoreWebView2Async(environment);
            var core = view.CoreWebView2;
            core.SetVirtualHostNameToFolderMapping("rapierproxy.local", Path.Combine(AppContext.BaseDirectory, "ui"), CoreWebView2HostResourceAccessKind.Deny);
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.NavigationStarting += (_, navigation) => navigation.Cancel = navigation.Uri != Page;
            core.NewWindowRequested += (_, request) => request.Handled = true;
            core.PermissionRequested += (_, request) => request.State = CoreWebView2PermissionState.Deny;
            core.DownloadStarting += (_, request) => request.Cancel = true;
            core.WebResourceRequested += (_, request) =>
            {
                if (request.Request.Uri.StartsWith("https://rapierproxy.local/", StringComparison.Ordinal)) return;
                request.Response = environment.CreateWebResourceResponse(null, 403, "Forbidden", "");
            };
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebMessageReceived += Receive;
            if (startup && preferences.StartHidden) MinimizeToTray();
            if (autoConnect)
            {
                core.NavigationCompleted += (_, args) =>
                {
                    if (!args.IsSuccess) return;
                    if (preferences.Profile is null)
                        ConnectionError("Подписка недоступна в этой учётной записи Windows. Открой RapierProxy в той же учётной записи, где добавлял ссылку.");
                    else
                        _ = Connect();
                };
            }
            core.Navigate(Page);
        }
        catch (Exception)
        {
            MessageBox.Show(this, "Не удалось открыть интерфейс. Проверь установку Microsoft Edge WebView2 Runtime.",
                "RapierProxy", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void Receive(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (args.Source != Page || readyToClose || args.WebMessageAsJson.Length > 4096) return;
        try
        {
            if (JsonNode.Parse(args.WebMessageAsJson) is not JsonObject message) return;
            switch (message["action"]?.ToString())
            {
                case "ping" when Editable && preferences.Profile is { } pingProfile:
                    await Ping(pingProfile);
                    break;
                case "profile-use" when Editable && message["value"] is JsonValue pv && pv.TryGetValue<int>(out var i):
                    var others = preferences.OtherProfiles ?? [];
                    if ((uint)i < others.Length) Activate(others[i]);
                    break;
                case "profile-link":
                    var link = message["value"]?.ToString() == "support" ? preferences.Profile?.Support : preferences.Profile?.Website;
                    if (Profile.WebLink(link) is { } url) Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                    break;
                case "tun" when Editable && message["value"] is JsonValue tv && tv.TryGetValue<bool>(out var tun):
                    UpdatePreferences(preferences with { Tun = tun });
                    Send();
                    break;
                case "startup" when message["value"] is JsonValue login && login.TryGetValue<bool>(out var run):
                    SetLoginStart(run);
                    Send();
                    break;
                case "background-pick":
                    BeginInvoke(new Action(PickBackground));
                    break;
                case "background-reset":
                    if (!savingBackground) { File.Delete(PhotoPath); SendBackground(); }
                    break;
                case "background-load":
                    SendBackground();
                    break;
                case "appearance":
                    SetOption(message);
                    break;
                case "status":
                    if (phase == "connected" && windowsTun is { IsRunning: false })
                    {
                        await Disconnect();
                        ConnectionError("VPN-адаптер завершил работу (RP-ADAPTER).");
                        break;
                    }
                    if (phase == "connected" && !readingMetrics)
                    {
                        var port = metricsPort;
                        readingMetrics = true;
                        try
                        {
                            var counters = await Counters(port, CancellationToken.None);
                            if (phase == "connected" && port == metricsPort)
                                (received, sent) = counters;
                        }
                        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or JsonException) { }
                        finally { readingMetrics = false; }
                    }
                    Send();
                    break;
                case "theme" when message["value"]?.ToString() is "rapier" or "dark" or "light" or "auto":
                    UpdatePreferences(preferences with { Theme = message["value"]!.ToString() });
                    Send();
                    break;
                case "animations" when message["value"] is JsonValue motion && motion.TryGetValue<bool>(out var enabled):
                    UpdatePreferences(preferences with { Animations = enabled });
                    Send();
                    break;
                case "site-mode" when Editable && AppRouting.IsMode(message["value"]?.ToString()):
                    UpdatePreferences(preferences with { SiteMode = message["value"]!.ToString() });
                    Send();
                    break;
                case "site-add" when Editable && message["value"]?.ToString() is { } site && SiteRouting.IsDomain(site):
                    UpdatePreferences(preferences with { RoutingSites = (preferences.RoutingSites ?? [])
                        .Append(site).Distinct(StringComparer.Ordinal).ToArray() });
                    Send();
                    break;
                case "site-remove" when Editable:
                    UpdatePreferences(preferences with { RoutingSites = (preferences.RoutingSites ?? [])
                        .Where(siteName => siteName != message["value"]?.ToString()).ToArray() });
                    Send();
                    break;
                case "routing-mode" when Editable && AppRouting.IsMode(message["value"]?.ToString()):
                    UpdatePreferences(preferences with { RoutingMode = message["value"]!.ToString() });
                    Send();
                    break;
                case "routing-pick" when Editable:
                    ChooseRoutingApps();
                    break;
                case "routing-toggle" when Editable && message["value"] is JsonValue pathValue:
                    var appPath = pathValue.ToString();
                    UpdatePreferences(preferences with { RoutingApps = (preferences.RoutingApps ?? [])
                        .Where(item => !item.Equals(appPath, StringComparison.OrdinalIgnoreCase)).ToArray() });
                    Send();
                    break;
                case "select" when Editable && message["value"] is JsonValue selection:
                    if (selection.TryGetValue<int>(out var value) && value >= -1 && value < (preferences.Profile?.Servers.Length ?? 0))
                    {
                        UpdatePreferences(preferences with { Selected = value });
                        Send();
                    }
                    break;
                case "import" when Editable:
                    await Import(message["value"]?.ToString() ?? "");
                    break;
                case "refresh" when Editable && preferences.Profile is not null:
                    await Import(preferences.Profile.Url);
                    break;
                case "remove" when Editable:
                    var remaining = preferences.OtherProfiles ?? [];
                    UpdatePreferences(preferences with { Profile = remaining.FirstOrDefault(), OtherProfiles = remaining.Skip(1).ToArray(), Selected = -1 });
                    delays = [];
                    error = "";
                    phase = "disconnected";
                    Send();
                    break;
                case "connect" when Editable:
                    await Connect();
                    break;
                case "disconnect" when phase == "connected":
                    await Disconnect();
                    break;
                case "disconnect" when phase == "connecting":
                    connecting?.Cancel();
                    phase = "disconnecting";
                    Send();
                    break;
            }
        }
        catch (Exception)
        {
            Send("Не удалось выполнить действие. Попробуй ещё раз.");
        }
    }

    private bool Editable => !checking && !importing && (phase is "disconnected" or "error");

    private void ChooseRoutingApps()
    {
        using var picker = new OpenFileDialog
        {
            Title = "Выбрать приложения",
            Filter = "Приложения Windows (*.exe)|*.exe",
            Multiselect = true,
            CheckFileExists = true,
            RestoreDirectory = true,
        };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        var apps = picker.FileNames.Where(path => AppRouting.IsExecutable(path) &&
            !path.Equals(Application.ExecutablePath, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (apps.Length == 0)
        {
            Send("Выбери файл .exe с подходящим путём. RapierProxy обслуживает соединение сам.");
            return;
        }
        UpdatePreferences(preferences with { RoutingApps = (preferences.RoutingApps ?? []).Concat(apps)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(100).ToArray() });
        Send();
    }

    private void UpdatePreferences(Preferences value)
    {
        store.Save(value);
        preferences = value;
    }

    private async Task Import(string input)
    {
        if (!Profile.ValidateUrl(input, out var uri))
        {
            Send("Вставь ссылку подписки https://bot.rapier.su/sub/… из Rapier.");
            return;
        }
        importing = true;
        Send();
        try
        {
            store.Save(preferences);
            var profile = await Profile.Fetch(uri!, preferences.ClientId);
            var selected = -1;
            if (preferences.Profile is { } previous && previous.Url == profile.Url && preferences.Selected >= 0 &&
                preferences.Selected < previous.Servers.Length)
            {
                var name = Profile.ServerName(previous.Servers[preferences.Selected]);
                selected = Array.FindIndex(profile.Servers, node => Profile.ServerName(node) == name);
            }
            Activate(profile, selected);
            error = "";
            phase = "disconnected";
            importing = false;
            Send(imported: true);
        }
        catch (Exception exception)
        {
            importing = false;
            Send(exception is InvalidOperationException ? exception.Message : "Не удалось загрузить подписку. Проверь соединение и попробуй ещё раз.");
        }
    }

    private static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private async Task Connect()
    {
        if (!Editable || preferences.Profile is not { Servers.Length: > 0 } profile) return;
        var routingMode = AppRouting.IsMode(preferences.RoutingMode) ? preferences.RoutingMode : "all";
        var routingApps = (preferences.RoutingApps ?? []).Where(AppRouting.IsExecutable).Where(File.Exists).ToArray();
        var siteMode = AppRouting.IsMode(preferences.SiteMode) ? preferences.SiteMode : "all";
        var routingSites = (preferences.RoutingSites ?? []).Where(SiteRouting.IsDomain).ToArray();
        if (siteMode == "only" && routingSites.Length == 0)
        {
            ConnectionError("Добавь хотя бы один сайт в список для VPN.");
            return;
        }
        if (!preferences.Tun && routingMode != "all")
        {
            ConnectionError("Для правил приложений включи TUN или выбери «Все приложения» для локального прокси.");
            return;
        }
        if (routingMode == "only" && routingApps.Length == 0)
        {
            ConnectionError("Выбери хотя бы одно доступное приложение в настройках маршрутизации.");
            return;
        }
        if ((profile.Expiry > 0 && profile.Expiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) ||
            (profile.Limit > 0 && profile.Used >= profile.Limit))
        {
            ConnectionError("Доступ по подписке закончился. Продли её и обнови ссылку в настройках.");
            return;
        }
        if (preferences.Tun && NetworkPreflight.FindCompetingTunnel() is { } competing)
        {
            ConnectionError($"Маршрут интернета уже использует адаптер «{competing}». Отключи VPN или режим TUN в этом клиенте и снова нажми «Подключить».");
            return;
        }
        if (preferences.Tun && !IsAdministrator())
        {
            try
            {
                var process = Process.Start(new ProcessStartInfo(Application.ExecutablePath, startup && !Visible ? "--connect --startup" : "--connect")
                {
                    Verb = "runas",
                    UseShellExecute = true,
                    WorkingDirectory = AppContext.BaseDirectory,
                });
                if (process is not null) { elevating = true; Close(); }
                else ConnectionError("Windows не запустила RapierProxy с правами администратора.");
            }
            catch (Win32Exception exception)
            {
                ConnectionError(exception.NativeErrorCode == 1223
                    ? "Запрос Windows отменён. Подтверди разрешение администратора, чтобы создать VPN-адаптер."
                    : "Windows не дала разрешение на создание VPN-адаптера. Запусти RapierProxy с правами администратора.");
            }
            return;
        }

        phase = "connecting";
        error = "";
        var cancellation = new CancellationTokenSource();
        connecting = cancellation;
        Send();
        var servers = preferences.Selected >= 0 && preferences.Selected < profile.Servers.Length
            ? [profile.Servers[preferences.Selected]] : profile.Servers.Take(5).ToArray();
        var failure = "";
        try
        {
            foreach (var server in servers)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                try
                {
                    failure = "Windows не удалось получить адрес сервера. Проверь интернет (RP-SERVER-DNS).";
                    var resolved = await Xray.ResolveServer(server, cancellation.Token);
                    cancellation.Token.ThrowIfCancellationRequested();
                    failure = "Windows не смогла закрепить прямой маршрут к серверу (RP-UPSTREAM-ROUTE).";
                    var peer = Xray.GetServerAddress(resolved);
                    if (preferences.Tun) peerRoute = PeerRoute.Protect(peer);
                    failure = "RapierProxy не смог запустить ядро подключения (RP-CORE).";
                    var reply = await Task.Run(() => Xray.Invoke("getFreePorts", new() { ["count"] = 3 }));
                    var ports = reply["ports"]!.AsArray();
                    metricsPort = ports[0]!.GetValue<int>();
                    var bridgePort = ports[1]!.GetValue<int>();
                    var controllerPort = ports[2]!.GetValue<int>();
                    var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
                    var config = Xray.BridgeConfig(resolved, bridgePort, metricsPort, password);
                    if (!preferences.Tun)
                    {
                        failure = "Не удалось запустить локальный HTTP-прокси. Проверь, свободен ли порт 10809.";
                        AddLocalHttp(config, siteMode, routingSites);
                    }
                    await Task.Run(() => Xray.Invoke("runXray", new() { ["xrayJson"] = config.ToJsonString() }));
                    if (preferences.Tun)
                    {
                        failure = "Windows не смогла запустить VPN-адаптер RapierProxy (RP-ADAPTER).";
                        windowsTun = await MihomoTun.Start(Path.Combine(dataDirectory, "Mihomo"), peer, bridgePort,
                            controllerPort, password, routingMode, routingApps, siteMode, routingSites, cancellation.Token);
                        failure = "VPN-адаптер запустился, но Windows оставила интернет на другом маршруте (RP-ROUTE).";
                        await WaitForRoute(cancellation.Token);
                        failure = "VPN-маршрут включился, но запрос через него не получил ответа (RP-TRAFFIC).";
                        (received, sent) = await VerifyTunnel(metricsPort, cancellation.Token);
                    }
                    else
                    {
                        failure = "Проверка локального прокси через сервер не прошла.";
                        // With site rules the public listener can deliberately send the health URL directly.
                        var proxy = SiteRouting.Active(siteMode, routingSites)
                            ? new WebProxy($"socks5://127.0.0.1:{bridgePort}") { Credentials = new NetworkCredential("rapier", password) }
                            : new WebProxy("http://127.0.0.1:10809");
                        (received, sent) = await VerifyTunnel(metricsPort, cancellation.Token, proxy);
                    }
                    phase = "connected";
                    startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    activeServer = Profile.ServerName(server);
                    Send();
                    return;
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellation.IsCancellationRequested)
                {
                    await StopCore();
                    if (exception is DllNotFoundException or BadImageFormatException) throw;
                }
            }
            throw new InvalidOperationException();
        }
        catch (Exception exception)
        {
            await StopCore();
            ResetConnection(cancellation.IsCancellationRequested ? "disconnected" : "error");
            if (!cancellation.IsCancellationRequested)
            {
                if (exception is DllNotFoundException or BadImageFormatException)
                    error = "Не удалось загрузить Xray. Распакуй весь архив RapierProxy в одну папку.";
                else
                    error = failure;
                if (!Visible && startup) RestoreWindow();
            }
            Send();
        }
        finally
        {
            connecting = null;
            cancellation.Dispose();
        }
    }

    private static async Task WaitForRoute(CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 12; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (NetworkPreflight.UsesRapierRoute()) return;
            await Task.Delay(200, cancellationToken);
        }
        throw new InvalidOperationException();
    }

    private async Task<(long, long)> VerifyTunnel(int port, CancellationToken cancellationToken, IWebProxy? proxy = null)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = proxy is not null, Proxy = proxy })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        foreach (var endpoint in new[] { "https://cp.cloudflare.com/generate_204", "https://www.gstatic.com/generate_204" })
        {
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probe.CancelAfter(TimeSpan.FromSeconds(6));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, probe.Token);
                if ((int)response.StatusCode is < 200 or >= 500) continue;
                var counters = await Counters(port, probe.Token);
                if (counters.Item1 > 0 && counters.Item2 > 0) return counters;
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        }
        throw new InvalidOperationException();
    }

    private async Task<(long, long)> Counters(int port, CancellationToken cancellationToken)
    {
        var counters = await localClient.GetFromJsonAsync<JsonNode>($"http://127.0.0.1:{port}/debug/vars", cancellationToken);
        var inbound = counters?["stats"]?["inbound"];
        long Sum(string direction) => (inbound?["tunnel"]?[direction]?.GetValue<long>() ?? 0) +
            (inbound?["manual"]?[direction]?.GetValue<long>() ?? 0);
        return (Sum("downlink"), Sum("uplink"));
    }

    private async Task Disconnect()
    {
        phase = "disconnecting";
        Send();
        try
        {
            await StopCore();
            ResetConnection();
        }
        catch
        {
            phase = "connected";
            error = "Не удалось отключить VPN. Закрой приложение, чтобы завершить подключение.";
        }
        Send();
    }

    private async Task StopCore()
    {
        var tunnel = windowsTun;
        windowsTun = null;
        try
        {
            if (tunnel is not null) await tunnel.Stop();
        }
        finally
        {
            try { await Task.Run(() => Xray.Invoke("stopXray")); }
            catch (Exception exception) when (exception is DllNotFoundException or BadImageFormatException) { }
            finally
            {
                peerRoute?.Dispose();
                peerRoute = null;
            }
        }
    }

    private void ResetConnection(string next = "disconnected") =>
        (phase, error, activeServer, metricsPort, startedAt, received, sent) = (next, "", "", 0, 0, 0, 0);

    private void ConnectionError(string message)
    {
        phase = "error";
        if (!Visible && startup) RestoreWindow();
        error = message;
        Send();
    }

    private void Send(string? feedback = null, bool imported = false)
    {
        if (IsDisposed || Disposing || view.IsDisposed) return;
        UpdateCaption();
        if (view.CoreWebView2 is null) return;
        var profile = preferences.Profile;
        view.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
        {
            error = feedback,
            imported,
            state = new
            {
                phase, error, activeServer, startedAt, received, sent, importing,
                theme = preferences.Theme, resolvedTheme = ResolvedTheme(), tun = preferences.Tun, checking, delays,
                suppressAutoPing = autoConnect && phase == "disconnected",
                palette = preferences.Palette, scale = preferences.Scale, black = preferences.Black, autoPing = preferences.AutoPing, tray = preferences.Tray,
                profileName = profile?.DisplayName, updated = profile?.Updated, support = profile?.Support, website = profile?.Website,
                otherProfiles = (preferences.OtherProfiles ?? []).Select(p => new { name = p.DisplayName, updated = p.Updated, expiry = p.Expiry }),
                selected = preferences.Selected,
                servers = profile?.Servers.Select(Profile.ServerName) ?? [],
                expiry = profile?.Expiry ?? 0,
                used = profile?.Used ?? 0,
                limit = profile?.Limit ?? 0,
                platform = "windows",
                version = "0.7.1", dim = preferences.Dim, loginStart = LoginStart(),
                startHidden = preferences.StartHidden, connectOnOpen = preferences.ConnectOnOpen,
                animations = preferences.Animations,
                routingMode = preferences.RoutingMode,
                routingApps = (preferences.RoutingApps ?? []).Select(path => new { id = path, name = Path.GetFileName(path) }),
                siteMode = preferences.SiteMode,
                routingSites = preferences.RoutingSites ?? [],
            },
        }));
    }

    private async void OnClosing(object? sender, FormClosingEventArgs args)
    {
        if (preferences.Tray && !exitFromTray && !elevating && args.CloseReason == CloseReason.UserClosing)
        {
            args.Cancel = true;
            MinimizeToTray();
            return;
        }
        if (readyToClose || (phase is "disconnected" or "error")) return;
        args.Cancel = true;
        if (waitingToClose) return;
        waitingToClose = true;
        connecting?.Cancel();
        while (connecting is not null || phase == "disconnecting") await Task.Delay(75);
        if (phase == "connected") await Disconnect();
        readyToClose = true;
        Close();
    }
}
