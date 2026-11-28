//! Tauri application shell and renderer IPC exports.

mod bridge;
pub use bridge::{current_renderer_epoch, dispatch_intent, next_intent_seq};

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run() {
    if let Err(error) = tauri::Builder::default()
        .plugin(tauri_plugin_opener::init())
        .manage(bridge::RendererBridge::default())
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
