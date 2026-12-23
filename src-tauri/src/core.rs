use crate::{
    profile::Node,
    routing::{self, Rules, Tunnel},
    storage::Settings,
    Res,
};
use reqwest::blocking::Client;
use serde_json::{json, Value};
use std::{
    io::Write,
    net::{IpAddr, TcpListener, ToSocketAddrs},
    process::{Child, Command, Stdio},
    thread::sleep,
    time::{Duration, Instant},
};
use tempfile::TempDir;
use uuid::Uuid;
const START: &str = "Не удалось запустить Mihomo. Проверь состав установки и занятые порты.";
const TUN: &str = "Не удалось включить TUN. Проверь права, драйвер и другие VPN.";
pub fn free_port() -> Res<u16> {
    TcpListener::bind(("127.0.0.1", 0))
        .and_then(|l| l.local_addr())
        .map(|a| a.port())
        .map_err(|_| START)
}
pub struct Engine {
    child: Child,
    _dir: TempDir,
    endpoint: String,
    secret: String,
    client: Client,
    tun: bool,
}
impl Engine {
    pub fn alive(&mut self) -> bool {
        matches!(self.child.try_wait(), Ok(None))
    }
    pub fn start(mut config: Value) -> Res<Self> {
        let dir = tempfile::Builder::new()
            .prefix("rapier-")
            .tempdir()
            .map_err(|_| START)?;
        let mut path = std::env::current_exe().map_err(|_| START)?;
        path.set_file_name(if cfg!(windows) {
            "rapier-mihomo.exe"
        } else {
            "rapier-mihomo"
        });
        #[cfg(test)]
        if !path.exists() {
            let file = path.file_name().unwrap();
            path = path
                .ancestors()
                .take(7)
                .map(|p| p.join(file))
                .find(|p| p.is_file())
                .expect("bundled test engine")
        }
        #[cfg(not(target_os = "macos"))]
        {
            use sha2::{Digest, Sha256};
            let check = |p: &std::path::Path, hash: &str| -> Res<()> {
                if format!("{:x}", Sha256::digest(std::fs::read(p).map_err(|_| START)?)) != hash {
                    return Err("Контрольная сумма сетевого компонента не совпадает. Переустанови приложение.");
                }
                Ok(())
            };
            check(&path, env!("CORE_HASH"))?;
            #[cfg(windows)]
            check(
                &path.with_file_name("wintun.dll"),
                "e5da8447dc2c320edc0fc52fa01885c103de8c118481f683643cacc3220dafce",
            )?;
        }
        #[cfg(target_os = "macos")]
        if path.to_string_lossy().contains(".app/Contents/MacOS/")
            && !Command::new("/usr/bin/codesign")
                .args(["--verify", "--deep", "--strict"])
                .arg(path.ancestors().nth(3).ok_or(START)?)
                .status()
                .map_err(|_| START)?
                .success()
        {
            return Err("Проверка подписи приложения не пройдена.");
        }
        let endpoint = format!("127.0.0.1:{}", free_port()?);
        let secret = Uuid::new_v4().simple().to_string();
        config["external-controller"] = json!(endpoint);
        config["secret"] = json!(secret);
        let client = Client::builder()
            .no_proxy()
            .timeout(Duration::from_millis(1200))
            .build()
            .map_err(|_| START)?;
        let mut cmd = Command::new(path);
        cmd.arg("-d")
            .arg(dir.path())
            .args(["-f", "-"])
            .current_dir(dir.path())
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .stdin(Stdio::piped());
        for (k, _) in std::env::vars_os() {
            if k.to_string_lossy().to_uppercase().starts_with("CLASH_") {
                cmd.env_remove(k);
            }
        }
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            cmd.creation_flags(0x08000000);
        }
        let child = cmd.spawn().map_err(|_| START)?;
        let mut core = Self {
            child,
            _dir: dir,
            secret,
            endpoint: format!("http://{endpoint}"),
            client,
            tun: false,
        };
        core.child
            .stdin
            .take()
            .ok_or(START)?
            .write_all(config.to_string().as_bytes())
            .map_err(|_| START)?;
        let deadline = Instant::now() + Duration::from_secs(10);
        loop {
            if !core.alive() || Instant::now() > deadline {
                return Err(START);
            }
            if core.get("version").is_ok() {
                return Ok(core);
            }
            sleep(Duration::from_millis(100));
        }
    }
    fn get(&self, route: &str) -> Res<Value> {
        self.client
            .get(format!("{}/{}", self.endpoint, route))
            .bearer_auth(&self.secret)
            .send()
            .and_then(|r| r.error_for_status())
            .and_then(|r| r.json())
            .map_err(|_| START)
    }
    fn set_tun(&mut self, tun: Value) -> Res<()> {
        self.client
            .patch(format!("{}/configs", self.endpoint))
            .bearer_auth(&self.secret)
            .timeout(Duration::from_secs(8))
            .json(&json!({"tun":tun}))
            .send()
            .and_then(|r| r.error_for_status())
            .map_err(|_| TUN)?;
        self.tun = tun["enable"] == true;
        Ok(())
    }
    pub fn tunnel(spec: Tunnel) -> Res<Self> {
        let mut config = spec.config()?;
        let mut core = Self::start(config.clone())?;
        config["tun"]["enable"] = json!(true);
        core.set_tun(config["tun"].take())?;
        if core.get("configs")?["tun"]["enable"] != true {
            return Err(TUN);
        }
        Ok(core)
    }
    pub fn delay(&self, proxy: &str) -> i64 {
        self.client
            .get(format!("{}/proxies/{proxy}/delay", self.endpoint))
            .bearer_auth(&self.secret)
            .query(&[("url", "https://bot.rapier.su/"), ("timeout", "5000")])
            .timeout(Duration::from_secs(7))
            .send()
            .and_then(|r| r.error_for_status())
            .and_then(|r| r.json::<Value>())
            .ok()
            .and_then(|r| r["delay"].as_i64())
            .unwrap_or(-1)
    }
    // A direct /delay request can work while the OS still routes around the
    // adapter. Also require bytes to cross the authenticated local bridge.
    pub fn verify_route(&self) -> bool {
        let Ok(http) = Client::builder()
            .no_proxy()
            .redirect(reqwest::redirect::Policy::none())
            .timeout(Duration::from_secs(5))
            .build()
        else {
            return false;
        };
        for endpoint in [
            "https://cp.cloudflare.com/generate_204",
            "https://www.gstatic.com/generate_204",
        ] {
            sleep(Duration::from_millis(450));
            let Ok((down, up)) = self.counters() else {
                continue;
            };
            if http
                .get(endpoint)
                .send()
                .is_ok_and(|r| r.status().as_u16() == 204)
            {
                for _ in 0..5 {
                    sleep(Duration::from_millis(200));
                    if self.counters().is_ok_and(|(d, u)| d > down && u > up) {
                        return true;
                    }
                }
            }
        }
        false
    }
    pub fn counters(&self) -> Res<(u64, u64)> {
        let r = self.get("connections")?;
        Ok((
            r["downloadTotal"].as_u64().unwrap_or(0),
            r["uploadTotal"].as_u64().unwrap_or(0),
        ))
    }
}
impl Drop for Engine {
    fn drop(&mut self) {
        if self.tun && self.alive() {
            let _ = self.set_tun(json!({"enable":false}));
        }
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

pub fn ping(nodes: &[Node]) -> Res<Vec<i64>> {
    let mut c = routing::base();
    c["proxies"] = Value::Array(
        nodes
            .iter()
            .enumerate()
            .map(|(i, n)| {
                let mut proxy = n.proxy.clone();
                proxy["name"] = json!(format!("test{i}"));
                proxy
            })
            .collect(),
    );
    c["rules"] = json!(["MATCH,REJECT"]);
    let engine = Engine::start(c)?;
    let mut result = vec![];
    for start in (0..nodes.len()).step_by(5) {
        std::thread::scope(|scope| {
            let jobs: Vec<_> = (start..(start + 5).min(nodes.len()))
                .map(|i| {
                    let core = &engine;
                    scope.spawn(move || core.delay(&format!("test{i}")))
                })
                .collect();
            for job in jobs {
                result.push(job.join().unwrap_or(-1))
            }
        })
    }
    Ok(result)
}
pub fn proxy(node: &Node, s: &Settings) -> Res<(Engine, Option<Tunnel>)> {
    let mut c = routing::base();
    let mut proxy = node.proxy.clone();
    let rules = Rules::from_settings(s);
    let list = rules.build()?;
    let spec = if s.tun {
        let host = proxy["server"].as_str().ok_or(START)?.to_owned();
        let candidates = (host.as_str(), 443)
            .to_socket_addrs()
            .map_err(|_| "Не удалось определить адрес сервера.")?;
        let mut ips: Vec<_> = candidates.map(|a| a.ip()).collect();
        ips.sort_by_key(IpAddr::is_ipv6);
        let peer = *ips.first().ok_or("Не удалось определить адрес сервера.")?;
        if proxy["tls"] == true && proxy["servername"].is_null() {
            proxy["servername"] = json!(host)
        }
        proxy["server"] = json!(peer.to_string());
        let bridge = free_port()?;
        let password = Uuid::new_v4().to_string();
        c["socks-port"] = json!(bridge);
        c["authentication"] = json!([format!("rapier:{password}")]);
        Some(Tunnel {
            peer,
            bridge,
            password,
            rules,
        })
    } else {
        if s.routing_mode != "all" {
            return Err("Для маршрутизации приложений нужен TUN.");
        }
        c["port"] = json!(10809);
        c["rules"] = json!(list);
        None
    };
    c["proxies"] = json!([proxy]);
    let core = Engine::start(c)?;
    if !s.tun && core.get("configs")?["port"] != 10809 {
        return Err(START);
    }
    Ok((core, spec))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn authenticated_bridge_roundtrip() {
        use std::io::Read;
        // A loopback-only origin, two real cores, no TUN and no remote DNS.
        let origin = TcpListener::bind("127.0.0.1:0").unwrap();
        let url = format!("http://{}/health", origin.local_addr().unwrap());
        let server = std::thread::spawn(move || {
            let (mut socket, _) = origin.accept().unwrap();
            let mut buf = [0u8; 2048];
            assert!(socket.read(&mut buf).unwrap() > 0);
            socket
                .write_all(
                    b"HTTP/1.1 200 OK\r\nContent-Length: 6\r\nConnection: close\r\n\r\nrapier",
                )
                .unwrap();
        });
        let node = Node {
            name: "local".into(),
            proxy: json!({"name":"Rapier","type":"direct"}),
        };
        let mut direct = node;
        direct.proxy["server"] = json!("127.0.0.1");
        let (engine, spec) = proxy(&direct, &Settings::default()).unwrap();
        let mut cfg = spec.unwrap().config().unwrap();
        cfg["dns"]["enable"] = json!(false);
        let port = free_port().unwrap();
        cfg["port"] = json!(port);
        let bridge = Engine::start(cfg).unwrap();
        let local = reqwest::Proxy::http(format!("http://127.0.0.1:{port}")).unwrap();
        let http = Client::builder()
            .proxy(local)
            .timeout(Duration::from_secs(5))
            .build()
            .unwrap();
        assert_eq!(http.get(url).send().unwrap().text().unwrap(), "rapier");
        server.join().unwrap();
        assert!(bridge.counters().unwrap().0 > 0);
        assert!(engine.counters().unwrap().0 > 0);
    }
    #[test]
    fn local_engine() {
        let node=crate::profile::parse_nodes("vless://00000000-0000-4000-8000-000000000001@127.0.0.1:1?security=tls&type=ws&path=%2Frp&host=example.org&sni=example.org#Test").unwrap().remove(0);
        let (engine, spec) = proxy(&node, &Settings::default()).unwrap();
        assert_eq!(engine.counters().unwrap(), (0, 0));
        let cfg = spec.unwrap().config().unwrap();
        assert_eq!(cfg["tun"]["enable"], false);
        let bridge = Engine::start(cfg).unwrap();
        assert_eq!(bridge.get("configs").unwrap()["tun"]["enable"], false);
    }
}
