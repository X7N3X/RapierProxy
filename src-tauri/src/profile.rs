use crate::{now, Res};
use base64::{engine::general_purpose as b64, Engine};
use reqwest::{blocking::Client, redirect::Policy};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::{collections::HashMap, io::Read, time::Duration};
use url::Url;

#[derive(Clone, Serialize, Deserialize)]
pub struct Node {
    pub name: String,
    pub proxy: Value,
}
#[derive(Clone, Serialize, Deserialize)]
pub struct Profile {
    pub url: String,
    pub name: String,
    pub selected: i32,
    pub updated: u64,
    pub expiry: u64,
    pub used: u64,
    pub limit: u64,
    pub support: String,
    pub website: String,
    pub nodes: Vec<Node>,
}

fn decode(data: &str) -> Option<String> {
    let s = data.split_ascii_whitespace().collect::<String>();
    [
        b64::STANDARD,
        b64::STANDARD_NO_PAD,
        b64::URL_SAFE,
        b64::URL_SAFE_NO_PAD,
    ]
    .iter()
    .find_map(|e| String::from_utf8(e.decode(&s).ok()?).ok())
}
pub fn subscription(s: &str) -> bool {
    Url::parse(s).is_ok_and(|u| {
        u.scheme() == "https"
            && u.host_str() == Some("bot.rapier.su")
            && u.port().is_none()
            && u.username().is_empty()
            && u.password().is_none()
            && u.path().starts_with("/sub/")
            && u.path().len() > 5
            && u.query().is_none()
            && u.fragment().is_none()
    })
}
pub fn link(s: &str) -> bool {
    Url::parse(s).is_ok_and(|u| {
        u.scheme() == "https"
            && u.host_str().is_some()
            && u.username().is_empty()
            && u.password().is_none()
            && !u.path().to_ascii_lowercase().starts_with("/sub/")
    })
}

fn parse_node(raw: &str) -> Option<Node> {
    let u = Url::parse(raw.trim()).ok()?;
    if u.scheme() != "vless" || u.password().is_some() {
        return None;
    }
    let id = uuid::Uuid::parse_str(u.username()).ok()?.to_string();
    let host = u.host_str()?.trim_matches(['[', ']']);
    let port = u.port().filter(|n| *n > 0)?;
    let args: HashMap<_, _> = u
        .query_pairs()
        .map(|(k, v)| (k.to_lowercase(), v.into_owned()))
        .collect();
    let get = |k: &str| args.get(k).map(String::as_str).unwrap_or("");
    if !matches!(get("encryption"), "" | "none")
        || !matches!(get("security"), "tls" | "reality" | "" | "none")
    {
        return None;
    }
    if args.values().any(|v| v.contains(['\n', '\r', '\0'])) {
        return None;
    }
    let name = percent_encoding::percent_decode_str(u.fragment().unwrap_or("Rapier"))
        .decode_utf8_lossy()
        .chars()
        .filter(|c| !c.is_control())
        .take(120)
        .collect::<String>();
    let network = match get("type") {
        "" | "tcp" if matches!(get("headertype"), "" | "none") => "tcp",
        "ws" => "ws",
        "grpc" => "grpc",
        _ => return None,
    };
    let mut proxy = json!({"name":"Rapier","type":"vless","server":host,"port":port,"uuid":id,
        "udp":true,"network":network,"tls":matches!(get("security"),"tls"|"reality"),"skip-cert-verify":false});
    for (from, to) in [
        ("sni", "servername"),
        ("fp", "client-fingerprint"),
        ("flow", "flow"),
    ] {
        if !get(from).is_empty() {
            proxy[to] = json!(get(from))
        }
    }
    if !get("alpn").is_empty() {
        proxy["alpn"] = json!(get("alpn").split(',').collect::<Vec<_>>())
    }
    if get("security") == "reality" {
        if get("pbk").is_empty() {
            return None;
        }
        proxy["reality-opts"] = json!({"public-key":get("pbk"),"short-id":get("sid")});
    }
    if network == "ws" {
        let path = if get("path").is_empty() {
            "/"
        } else {
            get("path")
        };
        proxy["ws-opts"] = json!({"path":path,"headers":{"Host":if get("host").is_empty(){host}else{get("host")}}});
    }
    if network == "grpc" {
        proxy["grpc-opts"] = json!({"grpc-service-name":get("servicename")})
    }
    Some(Node { name, proxy })
}

pub fn parse_nodes(s: &str) -> Res<Vec<Node>> {
    let data = if s.trim_start().starts_with("vless://") {
        s.to_string()
    } else {
        decode(s).unwrap_or_default()
    };
    let nodes: Vec<_> = data.lines().filter_map(parse_node).take(64).collect();
    if nodes.is_empty() {
        Err("В подписке нет поддерживаемых серверов VLESS (TCP, WS, gRPC).")
    } else {
        Ok(nodes)
    }
}

pub fn fetch(address: &str, device: &str) -> Res<Profile> {
    if !subscription(address) {
        return Err("Вставь ссылку https://bot.rapier.su/sub/… из Rapier.");
    }
    let err = "Не удалось обновить подписку. Проверь ссылку и подключение.";
    let response = Client::builder()
        .no_proxy()
        .timeout(Duration::from_secs(20))
        .redirect(Policy::none())
        .build()
        .map_err(|_| err)?
        .get(address)
        .header("X-Device-Id", device)
        .header(
            "User-Agent",
            format!(
                "RapierProxy/{} ({})",
                env!("CARGO_PKG_VERSION"),
                std::env::consts::OS
            ),
        )
        .send()
        .map_err(|_| err)?;
    if !response.status().is_success() {
        return Err(err);
    }
    let headers = response.headers().clone();
    let header = |k: &str| {
        headers
            .get(k)
            .and_then(|v| v.to_str().ok())
            .unwrap_or("")
            .trim()
    };
    let mut body = String::new();
    response
        .take(1048577)
        .read_to_string(&mut body)
        .map_err(|_| err)?;
    if body.len() > 1048576 {
        return Err("Подписка слишком большая.");
    }
    let info = header("subscription-userinfo");
    let field = |key: &str| -> u64 {
        info.split(';')
            .filter_map(|s| s.trim().split_once('='))
            .find(|(k, _)| k.trim().eq_ignore_ascii_case(key))
            .and_then(|(_, v)| v.trim().parse().ok())
            .unwrap_or(0)
    };
    let title = header("profile-title");
    let name = title
        .strip_prefix("base64:")
        .and_then(decode)
        .unwrap_or_else(|| title.to_string());
    let contact = |k: &str| {
        if link(header(k)) {
            header(k).to_string()
        } else {
            String::new()
        }
    };
    Ok(Profile {
        url: address.into(),
        name: if name.trim().is_empty() {
            "Rapier".into()
        } else {
            name
        },
        selected: -1,
        updated: now(),
        expiry: field("expire"),
        limit: field("total"),
        used: field("download").saturating_add(field("upload")),
        support: contact("support-url"),
        website: contact("profile-web-page-url"),
        nodes: parse_nodes(&body)?,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn valid_urls() {
        assert!(subscription("https://bot.rapier.su/sub/test"));
        for raw in [
            "https://bot.rapier.su.evil.example/sub/test",
            "http://bot.rapier.su/sub/a",
            "https://user@bot.rapier.su/sub/a",
            "https://bot.rapier.su/sub/a?q=x",
        ] {
            assert!(!subscription(raw))
        }
        assert!(!link("file:///etc/hosts"));
    }
    pub const TEST:&str="vless://00000000-0000-4000-8000-000000000001@127.0.0.1:443?security=tls&type=ws&path=%2Frp&host=example.org&sni=example.org#Test%20EU";
    #[test]
    fn raw_and_encoded() {
        for raw in [TEST.to_string(), b64::STANDARD.encode(TEST)] {
            let nodes = parse_nodes(&raw).unwrap();
            assert_eq!(nodes[0].name, "Test EU");
            assert_eq!(nodes[0].proxy["ws-opts"]["path"], "/rp");
            assert_eq!(nodes[0].proxy["skip-cert-verify"], false);
        }
        assert!(parse_nodes(&TEST.replace("type=ws", "type=bad")).is_err());
    }
}
