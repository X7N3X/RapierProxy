param(
    [switch] $CreateKey,
    [string] $Version = '0.8.0',
    [string] $KeyDir = (Join-Path $env:LOCALAPPDATA 'RapierProxy.Signing')
)
$ErrorActionPreference = 'Stop'
$store = Join-Path $KeyDir 'rapier.p12'
$secret = Join-Path $KeyDir 'key.dpapi'
$apk = Join-Path $PSScriptRoot 'app/build/outputs/apk/release/app-release-unsigned.apk'
$dist = Join-Path $PSScriptRoot '../dist'
$out = Join-Path $dist "RapierProxy-$Version-android.apk"
$signer = Join-Path $env:ANDROID_HOME 'build-tools/35.0.0/apksigner.bat'
if (!(Test-Path -LiteralPath $apk)) { throw 'Run :app:assembleRelease first.' }
if (!(Test-Path -LiteralPath $signer)) { throw 'Install Android SDK Build Tools 35.0.0.' }
New-Item -ItemType Directory -Force -Path $dist | Out-Null
if ($CreateKey) {
    if ((Test-Path -LiteralPath $store) -or (Test-Path -LiteralPath $secret)) { throw 'Refusing to overwrite an existing signing key.' }
    New-Item -ItemType Directory -Force -Path $KeyDir | Out-Null
    $bytes = New-Object byte[] 36
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    $password = ConvertTo-SecureString -String ([Convert]::ToBase64String($bytes)) -AsPlainText -Force
    ConvertFrom-SecureString -SecureString $password | Set-Content -LiteralPath $secret -Encoding ascii
}
if (!(Test-Path -LiteralPath $secret)) { throw 'Missing key.dpapi. Restore the original key pair for updates.' }
try {
    $password = Get-Content -LiteralPath $secret | ConvertTo-SecureString
    $env:RAPIER_APK_PASSWORD = [Net.NetworkCredential]::new('', $password).Password
    if ($CreateKey) {
        & (Join-Path $env:JAVA_HOME 'bin/keytool.exe') -genkeypair -alias rapier -keystore $store -storetype PKCS12 -keyalg RSA -keysize 3072 -validity 12000 -dname 'CN=RapierProxy' -storepass:env RAPIER_APK_PASSWORD
        if ($LASTEXITCODE) { throw 'Could not create key.' }
    }
    & $signer sign --ks $store --ks-key-alias rapier --ks-pass env:RAPIER_APK_PASSWORD --v4-signing-enabled false --out $out $apk
    if ($LASTEXITCODE) { throw 'Signing failed.' }
    & $signer verify --verbose --print-certs $out
    if ($LASTEXITCODE) { throw 'Signature verification failed.' }
} finally {
    Remove-Item -LiteralPath Env:RAPIER_APK_PASSWORD -ErrorAction SilentlyContinue
}
