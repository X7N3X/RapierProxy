use crate::{
    core::{self, Engine},
    now,
    profile::{self, Profile},
    routing,
    storage::{Settings, Store},
    tunnel, Res,
};
use serde_json::{json, Value};
use std::sync::{
    atomic::{AtomicBool, Ordering},
    Mutex,
};
use tauri::{AppHandle, Manager};
use tauri_plugin_autostart::ManagerExt;
use tauri_plugin_dialog::DialogExt;

struct Session {
    guard: Option<tunnel::Guard>,
    engine: Engine,
    name: String,
    start: u64,
}
impl Session {
    fn connect(s: &Settings, cancel: &AtomicBool) -> Res<Self> {
        let p = s.profiles.first().ok_or("Добавь подписку.")?;
        if p.expiry > 0 && p.expiry <= now() / 1000 || p.limit > 0 && p.used >= p.limit {
            return Err("Проверь срок и лимит подписки.");
        }
        if s.routing_mode == "only"
            && !s
                .routing_apps
                .iter()
                .any(|a| std::path::Path::new(a).is_file())
        {
            return Err("Выбери доступные приложения для VPN.");
        }
        let candidates = if p.selected < 0 {
            &p.nodes[..p.nodes.len().min(5)]
        } else {
            p.nodes
                .get(p.selected as usize..=p.selected as usize)
                .ok_or("Выбери сервер.")?
        };
        let mut failure =
            "Сервер не ответил на проверку HTTPS. Проверь интернет или выбери другой сервер.";
        for n in candidates {
            if cancel.load(Ordering::Acquire) {
                break;
            }
            let (engine, spec) = match core::proxy(n, s) {
                Ok(v) => v,
                Err(e) => {
                    failure = e;
                    continue;
                }
            };
            if engine.delay("Rapier") < 0 {
                continue;
            }
            if cancel.load(Ordering::Acquire) {
                break;
            }
            let guard = if let Some(spec) = spec {
                let guard = tunnel::start(spec, cancel)?;
                if !guard.alive() || !engine.verify_route() || !guard.alive() {
                    return Err(
                        "Не удалось подтвердить трафик через TUN. Проверь, нет ли другого VPN.",
                    );
                }
                Some(guard)
            } else {
                None
            };
            return Ok(Self {
                guard,
                engine,
                name: n.name.clone(),
                start: now(),
            });
        }
        Err(failure)
    }
}
pub struct Client {
    store: Store,
    state: Mutex<State>,
    cancel: AtomicBool,
    pub tray: AtomicBool,
}
struct State {
    settings: Settings,
    blocked: bool,
    session: Option<Session>,
    phase: &'static str,
    error: &'static str,
    checking: bool,
    importing: bool,
    delays: Vec<i64>,
    received: u64,
    sent: u64,
    login: bool,
}
impl State {
    fn editable(&self) -> bool {
        !self.importing && !self.checking && matches!(self.phase, "error" | "disconnected")
    }
    fn reset(&mut self, err: &'static str) {
        self.session = None;
        self.error = err;
        self.phase = if err.is_empty() {
            "disconnected"
        } else {
            "error"
        };
        self.sent = 0;
        self.received = 0;
    }
    fn packet(&self) -> Value {
        let mut public = self.settings.public();
        let con = self.session.as_ref();
        let details = json!({"phase":self.phase,"error":self.error,"checking":self.checking,"importing":self.importing,
            "activeServer":con.map(|s|&s.name),"startedAt":con.map(|s|s.start),
            "delays":self.delays,"received":self.received,"sent":self.sent,"loginStart":self.login});
        public
            .as_object_mut()
            .unwrap()
            .extend(details.as_object().unwrap().clone());
        json!({"state":public})
    }
}
impl Client {
    pub fn new(store: Store, login: bool) -> Self {
        let settings = store.read();
        let error = settings.as_ref().err().copied().unwrap_or("");
        let settings = settings.unwrap_or_default();
        Self {
            store,
            tray: AtomicBool::new(settings.tray),
            cancel: AtomicBool::new(false),
            state: Mutex::new(State {
                settings,
                blocked: !error.is_empty(),
                login,
                session: None,
                error,
                phase: if error.is_empty() {
                    "disconnected"
                } else {
                    "error"
                },
                checking: false,
                importing: false,
                delays: vec![],
                received: 0,
                sent: 0,
            }),
        }
    }
    pub fn start_hidden(&self) -> bool {
        self.state.lock().unwrap().settings.start_hidden
    }
    pub fn close(&self) {
        self.cancel.store(true, Ordering::Release);
        if let Ok(mut s) = self.state.lock() {
            s.reset("")
        }
    }
    fn execute(&self, app: &AppHandle, m: Value) -> Res<Value> {
        let action = m["action"].as_str().ok_or("Нет действия.")?;
        let v = &m["value"];
        let text = v.as_str().unwrap_or("");
        if action.starts_with("background-") {
            if action == "background-pick" {
                let Some(f) = app
                    .dialog()
                    .file()
                    .add_filter("Фото", &["jpg", "jpeg", "png", "bmp", "webp"])
                    .blocking_pick_file()
                else {
                    return Ok(json!({}));
                };
                return self.store.photo(
                    Some(f.into_path().map_err(|_| "Выбери локальное фото.")?),
                    false,
                );
            }
            return self.store.photo(None, action == "background-reset");
        }
        let mut state = self.state.lock().unwrap();
        if action == "status" || action == "init" {
            if let Some(session) = state.session.as_mut() {
                if !session.engine.alive() || session.guard.as_ref().is_some_and(|g| !g.alive()) {
                    state.reset("Сетевое ядро остановлено.")
                } else if let Ok((down, up)) = session.engine.counters() {
                    state.received = down;
                    state.sent = up
                }
            }
            if action != "init"
                || !state.settings.connect_on_open
                || state.settings.profiles.is_empty()
                || !state.editable()
            {
                return Ok(state.packet());
            }
        }
        if state.blocked {
            return Err(state.error);
        }
        if action == "disconnect" {
            if state.phase == "connecting" {
                self.cancel.store(true, Ordering::Release);
                state.phase = "disconnecting";
            } else if state.phase == "connected" {
                state.reset("")
            }
            return Ok(state.packet());
        }
        if action == "profile-link" {
            let p = state.settings.profiles.first().ok_or("Нет профиля.")?;
            let url = if text == "support" {
                &p.support
            } else {
                &p.website
            };
            if !profile::link(url) {
                return Err("Недоступная ссылка.");
            }
            open::that(url).map_err(|_| "Не удалось открыть ссылку.")?;
            return Ok(json!({}));
        }
        if !state.editable() && !matches!(action, "appearance" | "theme" | "animations" | "startup")
        {
            return Ok(state.packet());
        }
        match action {
            "init" | "connect" => {
                let settings = state.settings.clone();
                state.reset("");
                state.phase = "connecting";
                self.cancel.store(false, Ordering::Release);
                drop(state);
                let result = Session::connect(&settings, &self.cancel);
                let mut state = self.state.lock().unwrap();
                if self.cancel.load(Ordering::Acquire) {
                    state.reset("")
                } else {
                    match result {
                        Ok(session) => {
                            state.phase = "connected";
                            state.session = Some(session)
                        }
                        Err(e) => {
                            state.reset(e);
                            if let Some(w) = app.get_webview_window("main") {
                                let _ = w.show();
                            }
                        }
                    }
                }
                return Ok(state.packet());
            }
            "ping" => {
                let nodes = state
                    .settings
                    .profiles
                    .first()
                    .ok_or("Нет подписки.")?
                    .nodes
                    .clone();
                state.checking = true;
                state.delays.clear();
                drop(state);
                let result = core::ping(&nodes);
                let mut state = self.state.lock().unwrap();
                state.checking = false;
                state.delays = result?;
                return Ok(state.packet());
            }
            "import" | "refresh" => {
                let url = if action == "import" {
                    text.to_string()
                } else {
                    state
                        .settings
                        .profiles
                        .first()
                        .ok_or("Нет подписки.")?
                        .url
                        .clone()
                };
                if !profile::subscription(&url) {
                    return Err("Нужна ссылка подписки Rapier.");
                }
                self.store.save(&state.settings)?;
                let device = state.settings.device.clone();
                state.importing = true;
                drop(state);
                let result = profile::fetch(&url, &device);
                let mut state = self.state.lock().unwrap();
                state.importing = false;
                let mut next = state.settings.clone();
                activate(&mut next, result?);
                self.store.save(&next)?;
                state.settings = next;
                state.delays.clear();
                state.reset("");
                let mut packet = state.packet();
                packet["imported"] = json!(true);
                return Ok(packet);
            }
            "startup" => {
                let mgr = app.autolaunch();
                if v == true {
                    mgr.enable()
                } else {
                    mgr.disable()
                }
                .map_err(|_| "Не удалось изменить автозапуск.")?;
                state.login = mgr.is_enabled().unwrap_or(false);
                return Ok(state.packet());
            }
            _ => {}
        }
        let mut next = state.settings.clone();
        let index = v.as_i64().unwrap_or(-2);
        match action {
            "theme" if matches!(text, "rapier" | "dark" | "light" | "auto") => {
                next.theme = text.into()
            }
            "appearance" => next.appearance(m["key"].as_str().unwrap_or(""), v)?,
            "animations" => next.animations = v == true,
            "tun" => next.tun = v == true,
            "site-mode" if routing::mode(text) => next.site_mode = text.into(),
            "routing-mode" if routing::mode(text) => next.routing_mode = text.into(),
            "site-add" if routing::domain(text) && next.routing_sites.len() < 512 => {
                if !next.routing_sites.iter().any(|p| p == text) {
                    next.routing_sites.push(text.into())
                }
            }
            "site-remove" => next.routing_sites.retain(|p| p != text),
            "routing-toggle" => next.routing_apps.retain(|p| p != text),
            "routing-pick" => {
                drop(state);
                let mut picker = app
                    .dialog()
                    .file()
                    .set_title("Выбери исполняемые файлы приложений");
                if cfg!(windows) {
                    picker = picker.add_filter("Приложения", &["exe"])
                }
                let choices = picker.blocking_pick_files().unwrap_or_default();
                state = self.state.lock().unwrap();
                if !state.editable() {
                    return Ok(state.packet());
                }
                next = state.settings.clone();
                for file in choices {
                    let mut path = file.into_path().map_err(|_| "Нужен локальный файл.")?;
                    if cfg!(target_os = "macos") && path.extension().is_some_and(|v| v == "app") {
                        let info = path.join("Contents/Info.plist");
                        let name = std::process::Command::new("/usr/bin/plutil")
                            .args(["-extract", "CFBundleExecutable", "raw", "-o", "-"])
                            .arg(info)
                            .output()
                            .map_err(|_| "Не удалось определить исполняемый файл.")?;
                        path = path
                            .join("Contents/MacOS")
                            .join(String::from_utf8_lossy(&name.stdout).trim());
                    }
                    if !path.is_file() {
                        return Err("Выбери исполняемый файл приложения.");
                    }
                    let id = std::fs::canonicalize(&path)
                        .unwrap_or(path)
                        .to_string_lossy()
                        .trim_start_matches(r"\\?\")
                        .to_string();
                    if !routing::app_path(&id) {
                        return Err("Недопустимый путь к приложению.");
                    }
                    if next.routing_apps.len() < 100 && !next.routing_apps.contains(&id) {
                        next.routing_apps.push(id)
                    }
                }
            }
            "select" => {
                let p = next.profiles.first_mut().ok_or("Нет подписки.")?;
                if index >= -1 && index < p.nodes.len() as i64 {
                    p.selected = index as i32
                }
            }
            "profile-use" if index >= 0 && index < next.profiles.len() as i64 - 1 => {
                let p = next.profiles.remove(index as usize + 1);
                next.profiles.insert(0, p);
                state.delays.clear();
                state.reset("")
            }
            "remove" if !next.profiles.is_empty() => {
                next.profiles.remove(0);
                state.delays.clear();
                state.reset("")
            }
            _ => return Err("Действие недоступно. Проверь параметры."),
        }
        self.store.save(&next)?;
        self.tray.store(next.tray, Ordering::Release);
        state.settings = next;
        Ok(state.packet())
    }
}
fn activate(settings: &mut Settings, mut p: Profile) {
    if let Some(i) = settings.profiles.iter().position(|old| old.url == p.url) {
        let old = settings.profiles.remove(i);
        if let Some(node) = old.nodes.get(old.selected as usize) {
            p.selected = p
                .nodes
                .iter()
                .position(|n| n.name == node.name)
                .map_or(-1, |i| i as i32)
        }
    }
    settings.profiles.insert(0, p);
}

#[tauri::command]
pub async fn handle(app: AppHandle, window: tauri::WebviewWindow, message: Value) -> Res<Value> {
    if app.try_state::<tempfile::TempDir>().is_some() {
        match message["action"].as_str() {
            Some("ui-ready") => {
                app.exit(0);
                return Ok(json!({}));
            }
            Some("init" | "status" | "background-load") => {}
            _ => return Err("Проверка интерфейса."),
        }
    }
    if window.label() != "main" || message.to_string().len() > 8192 {
        return Err("Недопустимый запрос.");
    }
    tauri::async_runtime::spawn_blocking(move || {
        let client = app.state::<Client>();
        match client.execute(&app, message) {
            Ok(m) => Ok(m),
            Err(error) => {
                let mut packet = client.state.lock().unwrap().packet();
                packet["error"] = json!(error);
                Ok(packet)
            }
        }
    })
    .await
    .map_err(|_| "Ошибка приложения.")?
}
