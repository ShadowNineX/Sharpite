use std::{env, fs, path::PathBuf};
fn main() {
    println!("cargo:rerun-if-env-changed=SHARPITE_CEF_ROOT");
    let sdk = PathBuf::from(
        env::var_os("SHARPITE_CEF_ROOT")
            .expect("Use eng/build-chromium to prepare the verified SDK"),
    );
    let include = sdk.join("include");
    let version = fs::read_to_string(include.join("cef_version.h")).expect("CEF version header");
    assert!(version.contains(r#"#define CEF_VERSION "156.0.35+gee5e2fa+chromium-156.0.8078.149""#));
    let (library, hash) = match env::var("TARGET").unwrap().as_str() {
        "x86_64-pc-windows-msvc" => ("libcef", "8f211699a44daedd96ae2a89bbf3a8f2abc229f3"),
        "x86_64-unknown-linux-gnu" => {
            println!("cargo:rustc-link-arg-bin=sharpite_browser=-Wl,-rpath,$ORIGIN");
            println!("cargo:rustc-link-lib=X11");
            ("cef", "6dc09eb2834fe5b61d7d8c42bbb8d8c27a2bb1b6")
        }
        _ => panic!("Chromium requires Windows x64 MSVC or Linux x64 GNU"),
    };
    let api =
        fs::read_to_string(include.join("cef_api_versions.h")).expect("CEF API version header");
    assert!(api.contains(&format!("#define CEF_API_HASH_15600 \"{hash}\"")));
    println!("cargo:rustc-env=CEF_API_HASH={hash}");
    println!(
        "cargo:rustc-link-search=native={}",
        sdk.join("Release").display()
    );
    println!("cargo:rustc-link-lib=dylib={library}");
}
