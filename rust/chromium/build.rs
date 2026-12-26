use std::{env, fs, path::PathBuf};
fn main() {
    println!("cargo:rerun-if-env-changed=SHARPITE_CEF_ROOT");
    let sdk = PathBuf::from(
        env::var_os("SHARPITE_CEF_ROOT")
            .expect("Use eng/build-chromium to prepare the verified SDK"),
    );
    let include = sdk.join("include");
    for header in ["cef_version.h", "cef_api_versions.h"] {
        println!("cargo:rerun-if-changed={}", include.join(header).display());
    }
    let version = fs::read_to_string(include.join("cef_version.h")).expect("CEF version header");
    assert!(version.contains(r#"#define CEF_VERSION "156.0.35+gee5e2fa+chromium-156.0.8078.149""#));
    let commit = "ee5e2fa6b9f1e76853dbb0e88f866bbbca58ee78";
    assert!(version.contains(&format!("#define CEF_COMMIT_HASH \"{commit}\"")));
    println!("cargo:rustc-env=CEF_COMMIT={commit}");
    // Both sets of platform hashes come from the projections' 156.0.31
    // include/cef_api_versions.h. Require the pinned runtime SDK to agree
    // on the bindings' actual layout as well as the stable API baseline.
    let (library, stable, bindings) = match env::var("TARGET").unwrap().as_str() {
        "x86_64-pc-windows-msvc" => (
            "libcef",
            "8f211699a44daedd96ae2a89bbf3a8f2abc229f3",
            "675a366a0df2e2fc012e078c9abbd7c37423b80e",
        ),
        "x86_64-unknown-linux-gnu" => {
            println!("cargo:rustc-link-arg-bin=sharpite_browser=-Wl,-rpath,$ORIGIN");
            println!("cargo:rustc-link-lib=X11");
            (
                "cef",
                "6dc09eb2834fe5b61d7d8c42bbb8d8c27a2bb1b6",
                "c90d62adf436038d9633b3bd18225126357b35ac",
            )
        }
        _ => panic!("Chromium requires Windows x64 MSVC or Linux x64 GNU"),
    };
    let api =
        fs::read_to_string(include.join("cef_api_versions.h")).expect("CEF API version header");
    assert!(api.contains(&format!("#define CEF_API_HASH_15600 \"{stable}\"")));
    assert!(api.contains(&format!("#define CEF_API_HASH_999999 \"{bindings}\"")));
    println!("cargo:rustc-env=CEF_API_HASH={bindings}");
    println!(
        "cargo:rustc-link-search=native={}",
        sdk.join("Release").display()
    );
    println!("cargo:rustc-link-lib=dylib={library}");
}
