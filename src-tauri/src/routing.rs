use crate::{storage::Settings, Res};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::net::IpAddr;

pub fn domain(s: &str) -> bool {
    s.len() <= 253
        && s.contains('.')
        && s.rsplit('.')
            .next()
            .is_some_and(|t| t.len() >= 2 && t.bytes().all(|c| c.is_ascii_lowercase()))
        && s.split('.').all(|label| {
            !label.is_empty()
                && label.len() <= 63
                && !label.starts_with('-')
                && !label.ends_with('-')
                && label
                    .bytes()
                    .all(|c| c.is_ascii_lowercase() || c.is_ascii_digit() || c == b'-')
        })
}
pub fn app_path(s: &str) -> bool {
    std::path::Path::new(s).is_absolute() && s.len() <= 2048 && !s.contains([',', '\0', '\r', '\n'])
}
pub fn mode(s: &str) -> bool {
    matches!(s, "all" | "only" | "exclude")
}
#[derive(Serialize, Deserialize, Clone)]
pub struct Rules {
    apps: Vec<String>,
    sites: Vec<String>,
    app_mode: String,
    site_mode: String,
}
impl Rules {
    pub fn from_settings(s: &Settings) -> Self {
        Self {
            apps: s.routing_apps.clone(),
            sites: s.routing_sites.clone(),
            app_mode: s.routing_mode.clone(),
            site_mode: s.site_mode.clone(),
        }
    }
    pub fn build(&self) -> Res<Vec<String>> {
        let (a, d) = (self.app_mode.as_str(), self.site_mode.as_str());
        if !mode(a)
            || !mode(d)
            || self.apps.len() > 100
            || self.sites.len() > 512
            || !self.apps.iter().all(|p| app_path(p))
            || !self.sites.iter().all(|s| domain(s))
        {
            return Err("Проверь правила маршрутизации.");
        }
        if a == "only" && self.apps.is_empty() {
            return Err("Сначала выбери приложения для VPN.");
        }
        if d == "only" && self.sites.is_empty() {
            return Err("Сначала добавь сайты для VPN.");
        }
        let mut rules = vec![];
        // Exclusions win. Two allowlists are a union on every desktop platform.
        for (m, typ, list) in [
            (d, "DOMAIN-SUFFIX", &self.sites),
            (a, "PROCESS-PATH", &self.apps),
        ] {
            if m == "exclude" {
                rules.extend(list.iter().map(|v| format!("{typ},{v},DIRECT")))
            }
        }
        for (m, typ, list) in [
            (d, "DOMAIN-SUFFIX", &self.sites),
            (a, "PROCESS-PATH", &self.apps),
        ] {
            if m == "only" {
                rules.extend(list.iter().map(|v| format!("{typ},{v},Rapier")))
            }
        }
        rules.push(
            if a == "only" || d == "only" {
                "MATCH,DIRECT"
            } else {
                "MATCH,Rapier"
            }
            .to_owned(),
        );
        Ok(rules)
    }
}
#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Tunnel {
    pub bridge: u16,
    pub password: String,
    pub peer: IpAddr,
    pub rules: Rules,
}

pub fn base() -> Value {
    json!({"mode":"rule","log-level":"error","allow-lan":false,"bind-address":"127.0.0.1",
           "geo-auto-update":false,"ipv6":true,"find-process-mode":"off","profile":{"store-selected":false},
           "rules":["MATCH,Rapier"]})
}
impl Tunnel {
    pub fn config(&self) -> Res<Value> {
        if self.bridge < 1024 || uuid::Uuid::parse_str(&self.password).is_err() {
            return Err("Ошибка локального канала.");
        }
        let mut c = base();
        c["proxies"] = json!([{"name":"Rapier","type":"socks5","server":"127.0.0.1","port":self.bridge,
            "username":"rapier","password":self.password,"udp":true}]);
        let exe = if cfg!(windows) {
            "rapier-desktop.exe"
        } else {
            "rapier-desktop"
        };
        let mut rules = vec![
            format!("AND,((PROCESS-NAME,{exe}),(DOMAIN,cp.cloudflare.com)),Rapier"),
            format!("AND,((PROCESS-NAME,{exe}),(DOMAIN,www.gstatic.com)),Rapier"),
        ];
        rules.extend(self.rules.build()?);
        c["rules"] = json!(rules);
        c["find-process-mode"] = json!("always");
        if self.rules.site_mode != "all" {
            c["sniffer"] = json!({"enable":true,"force-dns-mapping":true,"parse-pure-ip":true,
                "override-destination":false,"sniff":{"HTTP":{"ports":[80,8080]},"TLS":{"ports":[443,8443]},"QUIC":{"ports":[443,8443]}}});
        }
        c["dns"] = json!({"enable":true,"ipv6":true,"enhanced-mode":"redir-host",
             "nameserver":["https://1.1.1.1/dns-query#Rapier","https://8.8.8.8/dns-query#Rapier"]});
        let peer = format!(
            "{}/{}",
            self.peer,
            if self.peer.is_ipv4() { 32 } else { 128 }
        );
        c["tun"] = json!({"enable":false,"stack":"mixed","mtu":1400,"auto-route":true,"strict-route":true,
            "auto-detect-interface":true,"dns-hijack":["any:53","tcp://any:53"],"route-exclude-address":[peer]});
        if !cfg!(target_os = "macos") {
            c["tun"]["device"] = json!("RapierProxy")
        }
        Ok(c)
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn all_combinations() {
        let path = std::env::current_exe()
            .unwrap()
            .to_string_lossy()
            .to_string();
        for a in ["all", "only", "exclude"] {
            for d in ["all", "only", "exclude"] {
                let rules = Rules {
                    apps: vec![path.clone()],
                    sites: vec!["example.org".into()],
                    app_mode: a.into(),
                    site_mode: d.into(),
                }
                .build()
                .unwrap();
                for app in [false, true] {
                    for site in [false, true] {
                        let target = rules
                            .iter()
                            .find(|r| {
                                r.starts_with("MATCH")
                                    || app && r.starts_with("PROCESS")
                                    || site && r.starts_with("DOMAIN")
                            })
                            .unwrap();
                        let expected = !(app && a == "exclude" || site && d == "exclude")
                            && (a != "only" && d != "only"
                                || app && a == "only"
                                || site && d == "only");
                        assert_eq!(target.ends_with(",Rapier"), expected);
                    }
                }
            }
        }
        assert!(!domain("x.org,DIRECT"));
        assert!(!app_path("/tmp/test,DIRECT"));
    }
}
