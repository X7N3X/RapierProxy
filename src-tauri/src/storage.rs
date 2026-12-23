use crate::{profile::Profile, Res};
use aes_gcm::{
    aead::{rand_core::RngCore, Aead, OsRng},
    Aes256Gcm, KeyInit, Nonce,
};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::{
    io::Write,
    path::{Path, PathBuf},
};

#[derive(Clone, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct Settings {
    pub device: String,
    pub profiles: Vec<Profile>,
    pub theme: String,
    pub palette: String,
    pub black: bool,
    pub animations: bool,
    pub scale: i32,
    pub dim: i32,
    pub tun: bool,
    pub auto_ping: bool,
    pub tray: bool,
    pub start_hidden: bool,
    pub connect_on_open: bool,
    pub routing_mode: String,
    pub routing_apps: Vec<String>,
    pub site_mode: String,
    pub routing_sites: Vec<String>,
}
impl Default for Settings {
    fn default() -> Self {
        Self {
            device: uuid::Uuid::new_v4().to_string(),
            profiles: vec![],
            theme: "rapier".into(),
            palette: "default".into(),
            black: false,
            animations: true,
            scale: 100,
            dim: 15,
            tun: true,
            auto_ping: false,
            tray: false,
            start_hidden: false,
            connect_on_open: false,
            routing_mode: "all".into(),
            routing_apps: vec![],
            site_mode: "all".into(),
            routing_sites: vec![],
        }
    }
}
impl Settings {
    pub fn public(&self) -> Value {
        let p = self.profiles.first();
        json!({
            "version":env!("CARGO_PKG_VERSION"),"platform":std::env::consts::OS,
            "theme":self.theme,"palette":self.palette,"black":self.black,"scale":self.scale,
            "dim":self.dim,"animations":self.animations,"tray":self.tray,"startHidden":self.start_hidden,
            "connectOnOpen":self.connect_on_open,"tun":self.tun,"autoPing":self.auto_ping,
            "routingMode":self.routing_mode,"siteMode":self.site_mode,"routingSites":self.routing_sites,
            "routingApps":self.routing_apps.iter().map(|a|json!({"id":a,"name":Path::new(a).file_name().unwrap_or_default().to_string_lossy()})).collect::<Vec<_>>(),
            "profileName":p.map(|v|&v.name),"expiry":p.map(|v|v.expiry),"updated":p.map(|v|v.updated),
            "website":p.map(|v|&v.website),"support":p.map(|v|&v.support),"limit":p.map(|v|v.limit),"used":p.map(|v|v.used),
            "selected":p.map_or(-1,|v|v.selected),"servers":p.map(|v|v.nodes.iter().map(|n|&n.name).collect::<Vec<_>>()).unwrap_or_default(),
            "otherProfiles":self.profiles.iter().skip(1).map(|p|json!({"name":p.name,"expiry":p.expiry,"updated":p.updated})).collect::<Vec<_>>()
        })
    }
    pub fn appearance(&mut self, key: &str, v: &Value) -> Res<()> {
        let flag = || v.as_bool().ok_or("Недопустимое значение.");
        let n = v.as_i64().unwrap_or(-1);
        let s = v.as_str().unwrap_or("");
        match key {
            "black" => self.black = flag()?,
            "autoPing" => self.auto_ping = flag()?,
            "tray" => self.tray = flag()?,
            "startHidden" => self.start_hidden = flag()?,
            "connectOnOpen" => self.connect_on_open = flag()?,
            "scale" if matches!(n, 90 | 100 | 110 | 125) => self.scale = n as i32,
            "dim" if (0..=75).contains(&n) => self.dim = n as i32,
            "palette"
                if matches!(
                    s,
                    "default" | "coral" | "amber" | "ice" | "lime" | "aqua" | "lilac" | "pink"
                ) || (s.len() == 7
                    && s.starts_with('#')
                    && s[1..].bytes().all(|c| c.is_ascii_hexdigit())) =>
            {
                self.palette = s.into()
            }
            _ => return Err("Проверь значение настройки."),
        }
        Ok(())
    }
}
const STORE_ERR: &str =
    "Не удалось открыть хранилище профилей. Проверь доступ к системной связке ключей.";
fn key(existing: bool) -> Res<Aes256Gcm> {
    let entry = keyring::Entry::new("su.rapier.desktop", "settings-v1").map_err(|_| STORE_ERR)?;
    let bytes = match entry.get_secret() {
        Ok(v) => v,
        Err(keyring::Error::NoEntry) if !existing => {
            let mut k = vec![0; 32];
            OsRng.fill_bytes(&mut k);
            entry.set_secret(&k).map_err(|_| STORE_ERR)?;
            k
        }
        _ => return Err(STORE_ERR),
    };
    Aes256Gcm::new_from_slice(&bytes).map_err(|_| STORE_ERR)
}
pub fn atomic(path: &Path, data: &[u8]) -> Res<()> {
    let err = "Не удалось записать файл настроек.";
    let mut f = tempfile::NamedTempFile::new_in(path.parent().ok_or(err)?).map_err(|_| err)?;
    f.write_all(data)
        .and_then(|_| f.as_file().sync_all())
        .map_err(|_| err)?;
    f.persist(path).map_err(|_| err)?;
    Ok(())
}
pub struct Store(pub PathBuf);
impl Store {
    pub fn read(&self) -> Res<Settings> {
        let file = self.0.join("settings.v1");
        if !file.try_exists().map_err(|_| STORE_ERR)? {
            return Ok(Settings::default());
        }
        let data = std::fs::read(file).map_err(|_| STORE_ERR)?;
        if data.len() < 28 {
            return Err(STORE_ERR);
        }
        let raw = key(true)?
            .decrypt(Nonce::from_slice(&data[..12]), &data[12..])
            .map_err(|_| STORE_ERR)?;
        serde_json::from_slice(&raw).map_err(|_| STORE_ERR)
    }
    pub fn save(&self, s: &Settings) -> Res<()> {
        let path = self.0.join("settings.v1");
        let mut nonce = [0u8; 12];
        OsRng.fill_bytes(&mut nonce);
        let raw = serde_json::to_vec(s).map_err(|_| STORE_ERR)?;
        let encrypted = key(path.try_exists().map_err(|_| STORE_ERR)?)?
            .encrypt(Nonce::from_slice(&nonce), raw.as_slice())
            .map_err(|_| STORE_ERR)?;
        let mut data = nonce.to_vec();
        data.extend(encrypted);
        atomic(&path, &data)
    }
    pub fn photo(&self, source: Option<PathBuf>, reset: bool) -> Res<Value> {
        use base64::{engine::general_purpose::STANDARD, Engine};
        let path = self.0.join("background.jpg");
        let err = "Не удалось загрузить фото. Выбери изображение до 32 МБ.";
        if reset && path.exists() {
            std::fs::remove_file(&path).map_err(|_| err)?
        }
        if let Some(src) = source {
            if !src.is_file() || src.metadata().map_err(|_| err)?.len() > 32 * 1024 * 1024 {
                return Err(err);
            }
            let mut reader = image::ImageReader::open(src).map_err(|_| err)?;
            let mut limits = image::Limits::default();
            limits.max_alloc = Some(256 * 1024 * 1024);
            reader.limits(limits);
            use image::ImageDecoder;
            let mut decoder = reader.into_decoder().map_err(|_| err)?;
            let rotation = decoder.orientation().ok();
            let mut img = image::DynamicImage::from_decoder(decoder).map_err(|_| err)?;
            if let Some(o) = rotation {
                img.apply_orientation(o)
            }
            if img.width().max(img.height()) > 2200 {
                img = img.thumbnail(2200, 2200)
            }
            let mut out = vec![];
            image::codecs::jpeg::JpegEncoder::new_with_quality(&mut out, 89)
                .encode_image(&img.to_rgb8())
                .map_err(|_| err)?;
            atomic(&path, &out)?;
        }
        Ok(
            json!({"background":if path.exists(){STANDARD.encode(std::fs::read(path).map_err(|_|err)?)}else{String::new()}}),
        )
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn no_secrets_in_state() {
        let mut s = Settings::default();
        assert!(!s.public().to_string().contains(&s.device));
        assert!(s.appearance("dim", &json!(120)).is_err());
        assert!(s.appearance("palette", &json!("#abc012")).is_ok());
    }
}
