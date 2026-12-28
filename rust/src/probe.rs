fn main() {
    #[cfg(target_os = "macos")]
    if let Some(scope) = std::env::args().nth(1) {
        sharpite_native::run_macos_probe(&scope);
        return;
    }
    sharpite_native::run_native_probe();
}
