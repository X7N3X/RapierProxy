#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]
mod client;
mod core;
mod profile;
mod routing;
mod storage;
mod tunnel;
use std::sync::atomic::Ordering;
use tauri::{
    menu::{Menu, MenuItem},
    tray::TrayIconBuilder,
    Manager,
};
use tauri_plugin_autostart::ManagerExt;
type Res<T> = Result<T, &'static str>;
fn now() -> u64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap_or_default()
        .as_millis() as u64
}

fn show(app: &tauri::AppHandle) {
    if let Some(window) = app.get_webview_window("main") {
        let _ = window.show();
        let _ = window.unminimize();
        let _ = window.set_focus();
    }
}
fn main() {
    let args: Vec<_> = std::env::args().skip(1).collect();
    if args.first().is_some_and(|s| s == "--tun-helper") {
        if args.len() != 3 || tunnel::helper(&args[1], &args[2]).is_err() {
            std::process::exit(1)
        }
        return;
    }
    let login = args.iter().any(|a| a == "--startup");
    let check = args.iter().any(|a| a == "--check-ui");
    let scratch = check.then(|| tempfile::tempdir().expect("test directory"));
    tauri::Builder::default()
        .plugin(tauri_plugin_single_instance::init(|app, _, _| show(app)))
        .plugin(tauri_plugin_dialog::init())
        .plugin(
            tauri_plugin_autostart::Builder::new()
                .arg("--startup")
                .build(),
        )
        .invoke_handler(tauri::generate_handler![client::handle])
        .setup(move |app| {
            let dir = if let Some(tmp)=scratch {
                let path=tmp.path().to_owned();
                app.manage(tmp);
                path
            } else { app.path().app_local_data_dir()? };
            std::fs::create_dir_all(&dir)?;
            let state = client::Client::new(
                storage::Store(dir),
                app.autolaunch().is_enabled().unwrap_or(false),
            );
            let hidden = login && state.start_hidden();
            app.manage(state);
            let open = MenuItem::with_id(app, "open", "Открыть RapierProxy", true, None::<&str>)?;
            let exit = MenuItem::with_id(app, "exit", "Выйти", true, None::<&str>)?;
            let menu = Menu::with_items(app, &[&open, &exit])?;
            TrayIconBuilder::new()
                .icon(app.default_window_icon().unwrap().clone())
                .tooltip("RapierProxy")
                .menu(&menu)
                .on_menu_event(|app, event| match event.id.as_ref() {
                    "open" => show(app),
                    "exit" => app.exit(0),
                    _ => {}
                })
                .build(app)?;
            if check {
                let window=app.get_webview_window("main").unwrap();
                std::thread::spawn(move||{
                    for _ in 0..40 {
                        std::thread::sleep(std::time::Duration::from_millis(500));
                        let _=window.eval(r#"
                            if(document.getElementById('about-version')?.textContent === '0.8.0'
                                && document.getElementById('wallpaper')?.naturalWidth > 0
                                && document.getElementById('connect-label')?.textContent === 'Добавить подписку')
                              window.__TAURI__.core.invoke('handle',{message:{action:'ui-ready'}});
                        "#);
                    }
                    window.app_handle().exit(2);
                });
            } else if !hidden {
                app.get_webview_window("main").unwrap().show()?
            }
            Ok(())
        })
        .on_window_event(|w, e| {
            if let tauri::WindowEvent::CloseRequested { api, .. } = e {
                if w.state::<client::Client>().tray.load(Ordering::Acquire) {
                    api.prevent_close();
                    let _ = w.hide();
                } else {
                    w.app_handle().exit(0)
                }
            }
        })
        .build(tauri::generate_context!())
        .expect("Не удалось запустить RapierProxy")
        .run(|app, event| {
            if matches!(event, tauri::RunEvent::Exit) {
                app.state::<client::Client>().close()
            }
        })
}
