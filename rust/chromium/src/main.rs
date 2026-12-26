#[cfg(target_os = "linux")]
fn main() {
    std::process::exit(sharpite_browser::main_linux());
}
