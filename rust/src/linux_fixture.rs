fn main() {
    let args: Vec<_> = std::env::args().collect();
    let name = std::path::Path::new(&args[0])
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or_default()
        .to_owned();
    std::process::exit(sharpite_native::run_linux_fixture(&name, args));
}
