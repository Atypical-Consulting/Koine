// Throwaway: prints what the page reports, then exits, so the probe runs unattended.
#[tauri::command]
fn report(app: tauri::AppHandle, text: String) {
    println!("PROBE {text}");
    app.exit(0);
}

fn main() {
    tauri::Builder::default()
        .invoke_handler(tauri::generate_handler![report])
        .run(tauri::generate_context!())
        .expect("probe failed to start");
}
