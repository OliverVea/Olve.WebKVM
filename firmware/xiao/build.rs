fn main() {
    embuild::espidf::sysenv::output();

    // The firmware's version is WebKVM's: the pipeline passes it in; a local build uses the crate's.
    println!("cargo:rerun-if-env-changed=WEBKVM_VERSION");
    let version = std::env::var("WEBKVM_VERSION").unwrap_or_else(|_| std::env::var("CARGO_PKG_VERSION").unwrap());
    println!("cargo:rustc-env=WEBKVM_FIRMWARE_VERSION={version}");
}
