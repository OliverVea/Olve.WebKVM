fn main() {
    embuild::espidf::sysenv::output();

    // The firmware's version is not compiled in: tools/firmware-image.py writes it into each image's app header.

    // BENCH ONLY: WEBKVM_BENCH_PLAIN_WS=1 builds an image whose link dials plain ws:// without TLS, for a local
    // WebKVM that has no certificate (README, "Bench image without TLS"). Unset, as in every release, it is wss://.
    println!("cargo:rerun-if-env-changed=WEBKVM_BENCH_PLAIN_WS");
    println!("cargo::rustc-check-cfg=cfg(bench_plain_ws)");
    if std::env::var("WEBKVM_BENCH_PLAIN_WS").as_deref() == Ok("1") {
        println!("cargo:rustc-cfg=bench_plain_ws");
    }
}
