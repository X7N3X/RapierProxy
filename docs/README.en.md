<p align="center">
  <img src="media/hero.jpg" width="100%" alt="RapierProxy desktop and Android clients">
</p>

<p align="center">
  <a href="../README.md">Русский</a> ·
  <a href="https://github.com/X7N3X/RapierProxy/releases/tag/v0.8.0">Downloads</a> ·
  <a href="https://github.com/X7N3X/RapierProxy/issues/new/choose">Report an issue</a>
</p>

# RapierProxy

A VPN client for Rapier subscriptions. Connect to a server, route traffic by application or website, and customize the home screen. The client interface is in Russian.

## Download 0.8.0 beta

| Platform | Package | Installation |
| --- | --- | --- |
| Windows 10/11 x64 | [Installer](https://github.com/X7N3X/RapierProxy/releases/download/v0.8.0/RapierProxy-0.8.0-windows-x64-setup.exe) | Run the installer and open RapierProxy Desktop. |
| Windows x64, portable | [ZIP](https://github.com/X7N3X/RapierProxy/releases/download/v0.8.0/RapierProxy-0.8.0-windows-x64.zip) | Extract the entire archive and open `rapier-desktop.exe`. |
| Android 9+ | [Signed APK](https://github.com/X7N3X/RapierProxy/releases/download/v0.8.0/RapierProxy-0.8.0-android.apk) | Open the APK on your device. |

Windows requires WebView2 Runtime. The Windows installer does not have an Authenticode signature. Check the [file hashes](https://github.com/X7N3X/RapierProxy/releases/download/v0.8.0/SHA256SUMS.txt) and the [APK signing certificate](../SECURITY.md#файлы-релиза-080).

### Experimental downloads

- Linux x64 — [AppImage](https://github.com/X7N3X/RapierProxy/releases/download/v0.8.0/RapierProxy-0.8.0-linux-x64.AppImage) · [DEB](https://github.com/X7N3X/RapierProxy/releases/download/v0.8.0/RapierProxy-0.8.0-linux-x64.deb) · [RPM](https://github.com/X7N3X/RapierProxy/releases/download/v0.8.0/RapierProxy-0.8.0-linux-x64.rpm) · [SHA-256](https://github.com/X7N3X/RapierProxy/releases/download/v0.8.0/SHA256SUMS-linux-x64.txt)
- macOS — [Apple Silicon](https://github.com/X7N3X/RapierProxy/releases/download/v0.8.0/RapierProxy-0.8.0-macos-arm64.dmg) · [Intel](https://github.com/X7N3X/RapierProxy/releases/download/v0.8.0/RapierProxy-0.8.0-macos-intel.dmg) · [SHA-256](https://github.com/X7N3X/RapierProxy/releases/download/v0.8.0/SHA256SUMS-macos.txt)

Linux requires Secret Service and, for TUN, polkit and access to `/dev/net/tun`. The macOS application has an ad hoc signature and is not notarized. macOS may block it. [CI checks](https://github.com/X7N3X/RapierProxy/actions/runs/51389481365) cover the UI and local networking. Device-wide VPN routing has not yet been verified.

## Connect

1. Obtain your private subscription URL from Rapier. The client accepts HTTPS links under `bot.rapier.su/sub/`. Keep the full URL private.
2. Select **Профили → Добавить подписку** (Profiles → Add subscription) and paste your link.
3. Open the server list, select **Проверить** (Test), then choose a server or **Автовыбор** (Automatic).
4. With TUN enabled, press **Подключить** (Connect) and approve the system prompt. Check the destination you intend to use.

If upgrading from Windows 0.7.1, quit the previous client from the tray first. Desktop 0.8.0 uses a separate data directory. Add the subscription again. On Android, a release APK cannot update an app signed with a different debug key.

## Routing

![Server selection and routing examples](media/gallery.jpg)

Disconnect before changing rules in **Настройки** (Settings). Each list supports all traffic, selected entries only, or all except selected entries. Domain rules include subdomains. Exclusions take priority.

When both lists are in selected-only mode, **Desktop with TUN** routes all traffic from selected apps plus selected websites from any app. **Android** routes selected websites within selected apps. Domain and process detection may vary by connection.

For a manual HTTP proxy, disable TUN, select all apps and configure the intended program to use `127.0.0.1:10809`. Other applications can connect directly.

## Privacy and support

Profiles are stored locally. The subscription service receives the subscription token and an installation identifier when you import or refresh a profile. Custom background copies are stored locally without encryption.

Never post a subscription URL, QR code, device identifier, full log or personal profile in an issue. Use [private reporting](https://github.com/X7N3X/RapierProxy/security/advisories/new) for security issues.

[Build instructions](../DESKTOP.md) · [Contributing](../CONTRIBUTING.md) · [Third-party components](../THIRD_PARTY.md)
