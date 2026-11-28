//! Tauri application shell and renderer IPC exports.

use tauri::Manager;

mod behavior;
mod bridge;
pub use behavior::{drain_reports, submit_proposal};
pub use bridge::{current_renderer_epoch, dispatch_intent, next_intent_seq};

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run() {
    if let Err(error) = tauri::Builder::default()
        .plugin(tauri_plugin_opener::init())
        .manage(bridge::RendererBridge::default())
        .manage(behavior::BehaviorService::default())
        .setup(|app| {
            let handle = app.handle().clone();
            std::thread::spawn(move || loop {
                std::thread::sleep(std::time::Duration::from_secs(1));
                if let Some(bridge) = handle.try_state::<bridge::RendererBridge>() {
                    if bridge.expire_heartbeat(std::time::Instant::now()) {
                        behavior::renderer_offline(&handle);
                    }
                }
                behavior::wake_dispatcher(&handle);
            });
            Ok(())
        })
        .on_window_event(|window, event| {
            if let tauri::WindowEvent::Focused(focused) = event {
                behavior::handle_event(
                    window.app_handle(),
                    rarity_behavior::BehaviorEvent::WindowFocusChanged(*focused),
                );
            }
        })
        .invoke_handler(tauri::generate_handler![
            bridge::renderer_hello,
            bridge::renderer_ready,
            bridge::renderer_heartbeat,
            bridge::submit_intent_report,
        ])
        .run(tauri::generate_context!())
    {
        eprintln!("error while running tauri application: {error}");
    }
}
