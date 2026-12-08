fn main() {
    embuild::espidf::sysenv::output();

    // The firmware's version is WebKVM's: the pipeline passes it in; a local build uses the crate's.
    println!("cargo:rerun-if-env-changed=WEBKVM_VERSION");
    let version = std::env::var("WEBKVM_VERSION").unwrap_or_else(|_| std::env::var("CARGO_PKG_VERSION").unwrap());
    println!("cargo:rustc-env=WEBKVM_FIRMWARE_VERSION={version}");

    // BENCH ONLY: WEBKVM_BENCH_PLAIN_WS=1 builds an image whose link dials plain ws:// without TLS, for a local
    // WebKVM that has no certificate (README, "Bench image without TLS"). Unset, as in every release, it is wss://.
    println!("cargo:rerun-if-env-changed=WEBKVM_BENCH_PLAIN_WS");
    println!("cargo::rustc-check-cfg=cfg(bench_plain_ws)");
    if std::env::var("WEBKVM_BENCH_PLAIN_WS").as_deref() == Ok("1") {
        println!("cargo:rustc-cfg=bench_plain_ws");
    }
}
