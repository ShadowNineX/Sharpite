fn main() {
    // The x86 installer-detection heuristic matches "update" in the file
    // name. Declare the same asInvoker context as the original helper.
    println!("cargo:rustc-link-arg=/MANIFEST:EMBED");
    println!("cargo:rustc-link-arg=/MANIFESTUAC:level='asInvoker' uiAccess='false'");
}
