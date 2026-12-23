param(
    [ValidateSet('All', 'Windows', 'Android')][string] $Target = 'All',
    [string] $Cache = (Join-Path $env:LOCALAPPDATA 'RapierProxy.Build'),
    [string] $Gradle,
    [string] $Iscc,
    [switch] $SignAndroid
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$windowsVersion = '0.7.1'
$androidVersion = '0.8.0'
$xrayTag = 'v26.11.9'
$release = "https://github.com/XTLS/libXray/releases/download/$xrayTag"
$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force $Cache,$dist | Out-Null
$Cache = (Resolve-Path -LiteralPath $Cache).Path

function Get-Archive([string] $Url, [string] $Name, [string] $Hash, [string] $Folder) {
    $archive = Join-Path $Cache $Name
    if (!(Test-Path -LiteralPath $archive)) {
        Invoke-WebRequest -UseBasicParsing -Uri $Url -OutFile "$archive.download"
        Move-Item -LiteralPath "$archive.download" -Destination $archive
    }
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $Hash) {
        throw "SHA-256 не совпадает для $archive"
    }
    $output = Join-Path $Cache $Folder
    Expand-Archive -LiteralPath $archive -DestinationPath $output -Force
    return $output
}

if ($Target -in 'All','Windows') {
    $core = Get-Archive "$release/libxray-windows-x64.zip" 'libxray-windows.zip' `
        '666a1af3dcf8079d545b583c41efe60b25bcd689a8317042cfd748a42b34071e' 'win-core'
    $driver = Get-Archive 'https://www.wintun.net/builds/wintun-0.14.1.zip' 'wintun.zip' `
        '07c256185d6ee3652e09fa55c0b673e2624b565e02c4b9091c79ca7d2f24ef51' 'wintun-files'
    $mihomoTag = 'v1.19.34'
    $mihomo = Get-Archive "https://github.com/MetaCubeX/mihomo/releases/download/$mihomoTag/mihomo-windows-amd64-compatible-$mihomoTag.zip" 'mihomo.zip' `
        'cd6738d4648cc1a5f48049a1343b697ab510889d648f045c5c780fc1ab443a79' 'mihomo-win'
    $native = Join-Path $root 'native/windows'
    New-Item -ItemType Directory -Force $native | Out-Null
    Copy-Item -LiteralPath (Join-Path $core 'libxray-windows-x64/libXray.dll') -Destination $native -Force
    Copy-Item -LiteralPath (Join-Path $driver 'wintun/bin/amd64/wintun.dll') -Destination $native -Force
    Copy-Item -LiteralPath (Join-Path $driver 'wintun/LICENSE.txt') -Destination (Join-Path $native 'Wintun-LICENSE.txt') -Force
    $mihomoExecutable = Get-ChildItem -LiteralPath $mihomo -Filter 'mihomo*.exe' -File -Recurse | Select-Object -First 1
    if (!$mihomoExecutable) { throw 'В архиве Mihomo нет исполняемого файла.' }
    Copy-Item -LiteralPath $mihomoExecutable.FullName -Destination (Join-Path $native 'mihomo.exe') -Force
    Invoke-WebRequest -UseBasicParsing "https://raw.githubusercontent.com/MetaCubeX/mihomo/$mihomoTag/LICENSE" -OutFile (Join-Path $native 'Mihomo-LICENSE.txt')
    Invoke-WebRequest -UseBasicParsing "https://raw.githubusercontent.com/XTLS/libXray/$xrayTag/LICENSE" -OutFile (Join-Path $native 'libXray-LICENSE.txt')
    Invoke-WebRequest -UseBasicParsing "https://raw.githubusercontent.com/XTLS/Xray-core/$xrayTag/LICENSE" -OutFile (Join-Path $native 'Xray-core-LICENSE.txt')
    $publish = Join-Path $dist "windows-x64-$windowsVersion"
    & dotnet publish (Join-Path $root 'windows/RapierProxy.csproj') -c Release -r win-x64 --self-contained true -o $publish --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Сборка Windows завершилась с ошибкой.' }
    Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination $publish -Force
    if ($Iscc) {
        & $Iscc "/DAppVersion=$windowsVersion" (Join-Path $root 'windows/setup.iss')
        if ($LASTEXITCODE) { throw 'Inno Setup failed.' }
    }
    Compress-Archive -Path (Join-Path $publish '*') -DestinationPath (Join-Path $dist "RapierProxy-$windowsVersion-windows-x64.zip") -Force
}

if ($Target -in 'All','Android') {
    $core = Get-Archive "$release/libxray-android.zip" 'libxray-android.zip' `
        '1b1aa12124a7112af983a6cea74c77f27aadc6b650acf3c5a57019619ba9fa48' 'android-core'
    $native = Join-Path $root 'native/android'
    New-Item -ItemType Directory -Force $native | Out-Null
    Copy-Item -LiteralPath (Join-Path $core 'libxray-android/libXray.aar') -Destination $native -Force
    $licenseAssets = Join-Path $native 'notices'
    New-Item -ItemType Directory -Force $licenseAssets | Out-Null
    Invoke-WebRequest -UseBasicParsing "https://raw.githubusercontent.com/XTLS/libXray/$xrayTag/LICENSE" -OutFile (Join-Path $licenseAssets 'libXray-LICENSE.txt')
    Invoke-WebRequest -UseBasicParsing "https://raw.githubusercontent.com/XTLS/Xray-core/$xrayTag/LICENSE" -OutFile (Join-Path $licenseAssets 'Xray-core-LICENSE.txt')
    $android = Join-Path $root 'android'
    if (!$Gradle) { $Gradle = Join-Path $android 'gradlew.bat' }
    Push-Location $android
    try {
        $tasks = @(':app:assembleDebug')
        if ($SignAndroid) { $tasks += ':app:assembleRelease' }
        & $Gradle @tasks --console=plain
        if ($LASTEXITCODE -ne 0) { throw 'Сборка Android завершилась с ошибкой.' }
    } finally {
        Pop-Location
    }
    if ($SignAndroid) { & (Join-Path $android 'sign-release.ps1') -Version $androidVersion }
    Copy-Item -LiteralPath (Join-Path $android 'app/build/outputs/apk/debug/app-debug.apk') `
        -Destination (Join-Path $dist "RapierProxy-$androidVersion-android-debug.apk") -Force
}
