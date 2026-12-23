using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RapierProxy;

internal sealed record Profile(string Url, JsonObject[] Servers, long Expiry, long Used, long Limit,
    string Title = "", string? Support = null, string? Website = null, long Updated = 0)
{
    public string DisplayName => string.IsNullOrWhiteSpace(Title) ? "Подписка Rapier" : Title;
    public static string? WebLink(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https" && u.UserInfo.Length == 0 &&
        u.Host.Length > 0 && !u.AbsolutePath.StartsWith("/sub/", StringComparison.OrdinalIgnoreCase)
            ? u.AbsoluteUri : null;

    public static string ServerName(JsonObject node) =>
        node["tag"] is JsonValue tag && !string.IsNullOrWhiteSpace(tag.ToString())
            ? tag.ToString() : "Сервер Rapier";

    public static async Task<Profile> Fetch(Uri uri, string clientId)
    {
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false };
        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20),
            MaxResponseContentBufferSize = 1_048_576,
        };
        using var message = new HttpRequestMessage(HttpMethod.Get, uri);
        message.Headers.UserAgent.ParseAdd("RapierProxy/0.1 (Windows)");
        message.Headers.Add("X-Device-Id", clientId);
        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseContentRead);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(response.StatusCode switch
            {
                HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.NotFound =>
                    "Ссылка недействительна или доступ по подписке закрыт.",
                _ => "Сервис подписок сейчас недоступен. Попробуй ещё раз."
            });

        var text = await response.Content.ReadAsStringAsync();
        if (text.Length > 1_048_576) throw new InvalidOperationException("Ответ подписки слишком большой.");
        JsonObject[] servers;
        try
        {
            var options = await Task.Run(() => Xray.Invoke("convertShareLinksToXrayJson", new() { ["text"] = text }));
            servers = options["outbounds"]!.AsArray().OfType<JsonObject>()
                .Where(server => server["protocol"]?.ToString() == "vless").Take(64).ToArray();
        }
        catch (Exception exception) when (exception is InvalidOperationException or JsonException)
        {
            throw new InvalidOperationException("В ответе подписки нет поддерживаемых серверов Rapier.");
        }
        if (servers.Length == 0) throw new InvalidOperationException("В подписке нет VLESS-серверов.");

        var info = response.Headers.TryGetValues("subscription-userinfo", out var headers)
            ? headers.FirstOrDefault() ?? "" : "";
        var fields = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in info.Split(';'))
        {
            var parts = pair.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && long.TryParse(parts[1], out var value) && value >= 0)
                fields[parts[0]] = value;
        }
        var used = (long)Math.Min(long.MaxValue, (decimal)fields.GetValueOrDefault("upload") + fields.GetValueOrDefault("download"));
        string? Header(string key) => response.Headers.TryGetValues(key, out var values) ? values.FirstOrDefault()?.Trim() : null;
        var title = Header("profile-title") ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"') ?? "";
        if (title.StartsWith("base64:", StringComparison.OrdinalIgnoreCase))
        {
            try { title = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(title[7..])); }
            catch (FormatException) { title = ""; }
        }
        return new(uri.AbsoluteUri, servers, fields.GetValueOrDefault("expire"), used, fields.GetValueOrDefault("total"),
            title, WebLink(Header("support-url")), WebLink(Header("profile-web-page-url")), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public static bool ValidateUrl(string input, out Uri? uri) =>
        Uri.TryCreate(input, UriKind.Absolute, out uri) && uri.Scheme == "https" &&
        uri.IdnHost.Equals("bot.rapier.su", StringComparison.OrdinalIgnoreCase) && uri.IsDefaultPort &&
        uri.AbsolutePath.StartsWith("/sub/", StringComparison.Ordinal) && uri.AbsolutePath.Length > 5 &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 && uri.Query.Length == 0;
}

internal sealed record Preferences(string Theme, int Selected, string ClientId, Profile? Profile,
    string RoutingMode = "all", string[]? RoutingApps = null, string SiteMode = "all",
    string[]? RoutingSites = null, bool Animations = true, Profile[]? OtherProfiles = null, bool Tun = true,
    string Palette = "default", int Scale = 100, bool Black = false, bool AutoPing = false, bool Tray = false,
    int Dim = 15, bool StartHidden = false, bool ConnectOnOpen = false);

internal sealed class PreferenceStore(string directory)
{
    private readonly string file = Path.Combine(directory, "profile.dat");

    public Preferences Read()
    {
        try
        {
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(file), null, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<Preferences>(plain) ?? Default();
        }
        catch (Exception error) when (error is IOException or CryptographicException or JsonException)
        {
            return Default();
        }
    }

    public void Save(Preferences data)
    {
        var encrypted = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(data), null, DataProtectionScope.CurrentUser);
        var temporary = file + ".tmp";
        File.WriteAllBytes(temporary, encrypted);
        File.Move(temporary, file, true);
    }

    private static Preferences Default() => new("rapier", -1, Guid.NewGuid().ToString("N"), null);
}
