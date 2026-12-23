use sha2::{Digest, Sha256};
fn main() {
    let target = std::env::var("TARGET").unwrap();
    let suffix = if target.contains("windows") {
        ".exe"
    } else {
        ""
    };
    let file = format!("binaries/rapier-mihomo-{target}{suffix}");
    println!("cargo:rerun-if-changed={file}");
    let data = std::fs::read(file).expect("Run python scripts/desktop-core.py before cargo build");
    println!("cargo:rustc-env=CORE_HASH={:x}", Sha256::digest(data));
    tauri_build::build()
}
