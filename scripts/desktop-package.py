"""Verify the expected native outputs and copy only distribution files."""
from pathlib import Path
import argparse
import hashlib
import json
import os
import shutil
import zipfile

ROOT = Path(__file__).resolve().parents[1]
APP = ROOT / "src-tauri"
BUILD = Path(os.environ.get("CARGO_TARGET_DIR", APP / "target")) / "release"
VERSION = json.loads((APP/"tauri.conf.json").read_text(encoding="utf-8"))["version"]
TARGETS = {
    "x86_64-pc-windows-msvc": ("windows-x64", ["nsis/*.exe"]),
    "x86_64-unknown-linux-gnu": ("linux-x64", ["deb/*.deb", "rpm/*.rpm", "appimage/*.AppImage"]),
    "x86_64-apple-darwin": ("macos-intel", ["dmg/*.dmg"]),
    "aarch64-apple-darwin": ("macos-arm64", ["dmg/*.dmg"]),
}
def require(path):
    if not path.is_file() or path.stat().st_size == 0:
        raise RuntimeError(f"Missing file: {path.name}")
    return path

def package(target):
    folder = ROOT/"dist"/"desktop"/target
    folder.mkdir(exist_ok=True, parents=True)
    label, patterns = TARGETS[target]
    prefix = f"RapierProxy-{VERSION}-{label}"
    files = []
    for pattern in patterns:
        items = list((BUILD/"bundle").glob(pattern))
        if len(items) != 1:
            raise RuntimeError(f"Expected a single {pattern}, found {len(items)}")
        src = require(items[0])
        dest = folder/(prefix+("-setup" if src.suffix == ".exe" else "")+src.suffix)
        shutil.copy2(src,dest)
        files.append(dest)
    if label == "windows-x64":
        portable = folder/(prefix+".zip")
        with zipfile.ZipFile(portable,"w",compression=zipfile.ZIP_DEFLATED) as z:
            for name in ("rapier-desktop.exe","rapier-mihomo.exe","Mihomo-LICENSE.txt","wintun.dll","Wintun-LICENSE.txt"):
                z.write(require(BUILD/name),name)
            z.write(require(ROOT/"DESKTOP.md"),"DESKTOP.md")
        files.append(portable)
    with (folder/"SHA256SUMS.txt").open("w",encoding="ascii",newline="\n") as out:
        for path in files:
            digest = hashlib.sha256(path.read_bytes()).hexdigest()
            print(digest,path.name,sep="  ",file=out)
            print(path.name, path.stat().st_size)
if __name__=="__main__":
    p=argparse.ArgumentParser()
    p.add_argument("target",choices=TARGETS)
    package(p.parse_args().target)
