"""Stage the pinned, target-specific network components for Tauri. No profiles involved."""
import argparse
import gzip
import hashlib
import io
from pathlib import Path
import urllib.request
import zipfile

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / "src-tauri"
VERSION = "v1.19.34"
BASE = "https://github.com/MetaCubeX/mihomo/releases/download/" + VERSION
TARGETS = {
    "x86_64-pc-windows-msvc": ("windows-amd64-compatible", "cd6738d4648cc1a5f48049a1343b697ab510889d648f045c5c780fc1ab443a79"),
    "x86_64-unknown-linux-gnu": ("linux-amd64-compatible", "2763f5b414527f7baf6dc57e3f82f3ab561eedf34bfd7c2f2cde1f7e592efe06"),
    "x86_64-apple-darwin": ("darwin-amd64-compatible", "703bceaa494732fa456f47e6ac2f06bf0bc5593d4c927d5f61e10f1a31039c37"),
    "aarch64-apple-darwin": ("darwin-arm64", "1a7a20eca63fbbaec90137717465bfde488d0db2a3a79b8fadebf9b2545b6e4c"),
}

def download(url, sha, cache, name):
    data = (cache / name).read_bytes() if cache and (cache / name).is_file() else urllib.request.urlopen(url,timeout=180).read()
    if hashlib.sha256(data).hexdigest() != sha:
        raise ValueError(f"SHA256 mismatch for {name}")
    return data

def stage(target, cache):
    name, digest = TARGETS[target]
    win = "windows" in target
    binaries, runtime = OUT/"binaries", OUT/"runtime"
    for folder in (binaries, runtime):
        folder.mkdir(parents=True, exist_ok=True)
    suffix = "zip" if win else "gz"
    asset = f"mihomo-{name}-{VERSION}.{suffix}"
    data = download(f"{BASE}/{asset}", digest, cache, "mihomo.zip" if win else asset)
    if win:
        with zipfile.ZipFile(io.BytesIO(data)) as archive:
            binary = archive.read(next(n for n in archive.namelist() if n.endswith(".exe")))
        driver = download("https://www.wintun.net/builds/wintun-0.14.1.zip",
            "07c256185d6ee3652e09fa55c0b673e2624b565e02c4b9091c79ca7d2f24ef51", cache, "wintun.zip")
        with zipfile.ZipFile(io.BytesIO(driver)) as archive:
            (runtime/"wintun.dll").write_bytes(archive.read("wintun/bin/amd64/wintun.dll"))
            (runtime/"Wintun-LICENSE.txt").write_bytes(archive.read("wintun/LICENSE.txt"))
    else:
        binary = gzip.decompress(data)
    executable = binaries/("rapier-mihomo-"+target+(".exe" if win else ""))
    executable.write_bytes(binary)
    executable.chmod(0o755)
    license_data = download(f"https://raw.githubusercontent.com/MetaCubeX/mihomo/{VERSION}/LICENSE",
        "3972dc9744f6499f0f9b2dbf76696f2ae7ad8af9b23dde66d6af86c9dfb36986",
        ROOT/"native/windows", "Mihomo-LICENSE.txt")
    (runtime/"Mihomo-LICENSE.txt").write_bytes(license_data)
    print(target, "OK", len(binary))

if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("target",choices=TARGETS)
    p.add_argument("--cache",type=Path)
    args = p.parse_args()
    stage(args.target,args.cache)
