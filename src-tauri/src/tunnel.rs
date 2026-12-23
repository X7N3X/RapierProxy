//! Only the TUN bridge is elevated. The subscription and VLESS credentials stay
//! in the user process. No file names for configuration or command lines cross IPC.
use crate::{core::Engine, routing::Tunnel, Res};
use std::{
    io::{Read, Write},
    net::{Shutdown, TcpListener, TcpStream},
    sync::atomic::{AtomicBool, Ordering},
    thread::sleep,
    time::{Duration, Instant},
};
use uuid::Uuid;
const ERR: &str =
    "Не удалось запустить TUN. Подтверди системный запрос и проверь, нет ли другого VPN.";
const CANCEL: &str = "Запуск TUN отменён.";
const LOCAL: &str = "127.0.0.1";

fn launch(port: u16, nonce: Uuid) -> Res<Option<std::process::Child>> {
    let exe = std::env::current_exe().map_err(|_| ERR)?;
    let args = format!("--tun-helper {port} {nonce}");
    #[cfg(windows)]
    {
        use std::{ffi::OsStr, os::windows::ffi::OsStrExt, ptr::null};
        use windows_sys::Win32::UI::Shell::ShellExecuteW;
        fn wide(s: &OsStr) -> Vec<u16> {
            s.encode_wide().chain([0]).collect()
        }
        let result = unsafe {
            ShellExecuteW(
                std::ptr::null_mut(),
                wide(OsStr::new("runas")).as_ptr(),
                wide(exe.as_os_str()).as_ptr(),
                wide(OsStr::new(&args)).as_ptr(),
                null(),
                0,
            )
        };
        if (result as isize) <= 32 {
            return Err(CANCEL);
        }
        Ok(None)
    }
    #[cfg(target_os = "linux")]
    {
        let path = std::env::var_os("APPIMAGE")
            .map(std::path::PathBuf::from)
            .unwrap_or(exe);
        let child = std::process::Command::new("/usr/bin/pkexec")
            .arg(path)
            .args(args.split_whitespace())
            .spawn()
            .map_err(|_| {
                "Для TUN нужен polkit (pkexec). Установи его или выбери режим HTTP-прокси."
            })?;
        Ok(Some(child))
    }
    #[cfg(target_os = "macos")]
    {
        let script = r#"on run argv
            do shell script (quoted form of (item 1 of argv) & " " & item 2 of argv) with administrator privileges
        end run"#;
        let child = std::process::Command::new("/usr/bin/osascript")
            .args(["-e", script])
            .arg(exe)
            .arg(args)
            .spawn()
            .map_err(|_| ERR)?;
        Ok(Some(child))
    }
}
pub struct Guard(TcpStream);
impl Guard {
    pub fn alive(&self) -> bool {
        let mut b = [0u8; 1];
        match self.0.peek(&mut b) {
            Err(e) => e.kind() == std::io::ErrorKind::WouldBlock,
            _ => false,
        }
    }
}
impl Drop for Guard {
    fn drop(&mut self) {
        let _ = self.0.set_nonblocking(false);
        let _ = self.0.set_read_timeout(Some(Duration::from_secs(3)));
        let _ = self.0.shutdown(Shutdown::Write);
        let _ = self.0.read(&mut [0u8; 1]);
    }
}
pub fn start(spec: Tunnel, cancel: &AtomicBool) -> Res<Guard> {
    let listener = TcpListener::bind((LOCAL, 0)).map_err(|_| ERR)?;
    listener.set_nonblocking(true).map_err(|_| ERR)?;
    let nonce = Uuid::new_v4();
    let mut launcher = launch(listener.local_addr().map_err(|_| ERR)?.port(), nonce)?;
    let end = Instant::now() + Duration::from_secs(75);
    loop {
        if cancel.load(Ordering::Acquire) || Instant::now() > end {
            return Err(CANCEL);
        }
        if let Some(p) = &mut launcher {
            if p.try_wait().map_err(|_| ERR)?.is_some() {
                return Err(CANCEL);
            }
        }
        if let Ok((mut stream, _)) = listener.accept() {
            stream
                .set_read_timeout(Some(Duration::from_secs(2)))
                .map_err(|_| ERR)?;
            let mut proof = [0; 16];
            if stream.read_exact(&mut proof).is_err() || &proof != nonce.as_bytes() {
                continue;
            }
            if let Some(mut p) = launcher.take() {
                std::thread::spawn(move || {
                    let _ = p.wait();
                });
            }
            stream
                .set_read_timeout(Some(Duration::from_secs(24)))
                .map_err(|_| ERR)?;
            let payload = serde_json::to_vec(&spec).map_err(|_| ERR)?;
            stream
                .write_all(&(payload.len() as u32).to_be_bytes())
                .and_then(|_| stream.write_all(&payload))
                .map_err(|_| ERR)?;
            let mut ready = [0; 1];
            stream.read_exact(&mut ready).map_err(|_| ERR)?;
            if ready != [1] {
                return Err(ERR);
            }
            stream.set_nonblocking(true).map_err(|_| ERR)?;
            return Ok(Guard(stream));
        }
        sleep(Duration::from_millis(100));
    }
}
pub fn helper(port: &str, token: &str) -> Res<()> {
    let port = port.parse::<u16>().map_err(|_| ERR)?;
    let token = Uuid::parse_str(token).map_err(|_| ERR)?;
    let mut stream = TcpStream::connect((LOCAL, port)).map_err(|_| ERR)?;
    stream
        .set_read_timeout(Some(Duration::from_secs(4)))
        .map_err(|_| ERR)?;
    stream.write_all(token.as_bytes()).map_err(|_| ERR)?;
    let mut len = [0u8; 4];
    stream.read_exact(&mut len).map_err(|_| ERR)?;
    let len = u32::from_be_bytes(len) as usize;
    if len > 512 * 1024 {
        return Err(ERR);
    }
    let mut payload = vec![0; len];
    stream.read_exact(&mut payload).map_err(|_| ERR)?;
    let spec = serde_json::from_slice::<Tunnel>(&payload).map_err(|_| ERR)?;
    let mut core = Engine::tunnel(spec)?;
    stream.write_all(&[1]).map_err(|_| ERR)?;
    stream
        .set_read_timeout(Some(Duration::from_millis(400)))
        .map_err(|_| ERR)?;
    while core.alive() {
        match stream.read(&mut [0; 1]) {
            Err(e)
                if matches!(
                    e.kind(),
                    std::io::ErrorKind::WouldBlock | std::io::ErrorKind::TimedOut
                ) =>
            {
                continue
            }
            _ => break,
        }
    }
    drop(core);
    let _ = stream.write_all(&[0]);
    Ok(())
}
