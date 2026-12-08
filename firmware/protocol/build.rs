//! Generates the device contract's Rust types from its JSON Schema bundle with typify.
//!
//! The bundle is `artifacts/device/device-link.json`, compiled from `src/spec/device/main.tsp`
//! (`cd src/spec && bun run compile:device`). Nothing generated is committed. typify refuses the raw bundle, so it is
//! normalised first (docs/design/device-link.md, "Rust types: JSON Schema → typify"):
//!   1. `$defs` hoisted into `definitions`;
//!   2. `X.json` and `#/$defs/X` references rewritten to `#/definitions/X`;
//!   3. `const: "x"` turned into `enum: ["x"]`;
//!   4. the union variants inlined into the `oneOf`, so typify makes internally tagged enums;
//!   5. an `anyOf` of single-string enums merged into one enum (`OtaSlot.slot`).
//! `CloseCode` is a numeric enum without names in the schema; it is written by hand in `lib.rs` and checked against
//! the schema by a test. `KvmInput` is replaced by `lib.rs`'s own type, which checks 1–4 on decode (typify reads only
//! the minimum). typify checks string patterns with the `regress` regex engine; the generated checks are
//! routed to `src/pattern.rs` instead, and a pattern that module can't check fails the build.

use std::{env, fs, path::PathBuf};

#[path = "src/pattern.rs"]
mod pattern;

use serde_json::{Map, Value};

const UNIONS: [&str; 2] = ["DeviceMessage", "ServiceMessage"];
const HAND_WRITTEN: [&str; 1] = ["CloseCode"];

fn main() {
    let manifest = PathBuf::from(env::var("CARGO_MANIFEST_DIR").unwrap());
    let schema_path = env::var("WEBKVM_DEVICE_SCHEMA")
        .map(PathBuf::from)
        .unwrap_or_else(|_| manifest.join("../../artifacts/device/device-link.json"));
    println!("cargo:rerun-if-changed={}", schema_path.display());
    println!("cargo:rerun-if-env-changed=WEBKVM_DEVICE_SCHEMA");

    let raw = fs::read_to_string(&schema_path).unwrap_or_else(|e| {
        panic!(
            "\n\nThe device contract's JSON Schema is missing: {} ({e}).\n\
             Compile the contract first: cd src/spec && bun install && bun run compile:device\n\
             (or point WEBKVM_DEVICE_SCHEMA at a device-link.json).\n\n",
            schema_path.display()
        )
    });
    let bundle: Value = serde_json::from_str(&raw).expect("device-link.json is not JSON");

    let normalised = normalise(&bundle);
    let out = PathBuf::from(env::var("OUT_DIR").unwrap());
    fs::write(out.join("device-link.normalised.json"), serde_json::to_string_pretty(&normalised).unwrap()).unwrap();

    let root: schemars::schema::RootSchema =
        serde_json::from_value(normalised).expect("the normalised schema is not a schemars RootSchema");
    let mut settings = typify::TypeSpaceSettings::default();
    settings.with_replacement("KvmInput", "crate::KvmInput", [typify::TypeSpaceImpl::Display].into_iter());
    let mut space = typify::TypeSpace::new(&settings);
    space.add_root_schema(root).expect("typify refused the normalised schema");
    let tokens = space.to_stream().expect("typify could not render the types");
    let file = syn::parse2::<syn::File>(tokens).expect("typify's output is not Rust");
    fs::write(out.join("messages.rs"), without_regress(&prettyplease::unparse(&file))).unwrap();
}

/// Replaces each of typify's `regress` pattern checks with a call to `crate::pattern::matches`.
fn without_regress(code: &str) -> String {
    const START: &str = "static PATTERN:";
    const PATTERN: &str = "::regress::Regex::with_flags(";
    const CHECK: &str = "if PATTERN.find(value).is_none() {";
    let mut out = String::with_capacity(code.len());
    let mut rest = code;
    while let Some(start) = rest.find(START) {
        let tail = &rest[start..];
        let at = tail.find(PATTERN).expect("a typify pattern check without regress::Regex::with_flags") + PATTERN.len();
        let literal = tail[at..].trim_start().strip_prefix('"').expect("a typify pattern that isn't a string literal");
        let pattern = &literal[..literal.find('"').expect("an unterminated pattern literal")];
        assert!(
            pattern::parse(pattern).is_some(),
            "\n\nThe contract has the pattern {pattern:?}, which src/pattern.rs can't check. Extend it, or bring back \
             the regress dependency if the flash allows.\n\n"
        );
        let check = tail.find(CHECK).expect("a typify pattern check of an unexpected shape");
        out.push_str(&rest[..start]);
        out.push_str(&format!("if !crate::pattern::matches({pattern:?}, value) {{"));
        rest = &tail[check + CHECK.len()..];
    }
    out.push_str(rest);
    assert!(!out.contains("regress"), "typify's output still uses regress in a shape build.rs doesn't rewrite");
    out
}

fn normalise(bundle: &Value) -> Value {
    let defs = bundle.get("$defs").and_then(Value::as_object).expect("device-link.json has no $defs");

    let mut definitions = Map::new();
    for (name, def) in defs {
        if HAND_WRITTEN.contains(&name.as_str()) {
            continue;
        }
        let mut def = def.clone();
        rewrite(&mut def);
        definitions.insert(name.clone(), def);
    }

    for union in UNIONS {
        let variants: Vec<Value> = definitions[union]["oneOf"]
            .as_array()
            .unwrap_or_else(|| panic!("{union} has no oneOf"))
            .iter()
            .map(|v| {
                let target = v["$ref"].as_str().expect("a union variant is not a $ref");
                let name = target.trim_start_matches("#/definitions/");
                let mut inlined = definitions[name].clone();
                if let Some(obj) = inlined.as_object_mut() {
                    obj.insert("title".into(), Value::String(name.into()));
                }
                inlined
            })
            .collect();
        definitions[union]["oneOf"] = Value::Array(variants);
    }

    let mut root = Map::new();
    root.insert("$schema".into(), Value::String("http://json-schema.org/draft-07/schema#".into()));
    root.insert("definitions".into(), Value::Object(definitions));
    Value::Object(root)
}

fn rewrite(v: &mut Value) {
    match v {
        Value::Object(obj) => {
            obj.remove("$schema");
            obj.remove("$id");
            if let Some(Value::String(r)) = obj.get_mut("$ref") {
                let name = r.trim_start_matches("#/$defs/").trim_end_matches(".json").to_string();
                *r = format!("#/definitions/{name}");
            }
            if let Some(c) = obj.remove("const") {
                obj.insert("enum".into(), Value::Array(vec![c]));
            }
            for child in obj.values_mut() {
                rewrite(child);
            }
            merge_string_any_of(obj);
        }
        Value::Array(items) => items.iter_mut().for_each(rewrite),
        _ => {}
    }
}

fn merge_string_any_of(obj: &mut Map<String, Value>) {
    let Some(Value::Array(branches)) = obj.get("anyOf") else { return };
    let mut values = Vec::new();
    for b in branches {
        let is_string_enum = b.get("type") == Some(&Value::String("string".into()))
            && b.get("enum").and_then(Value::as_array).is_some()
            && b.as_object().map(|o| o.len()) == Some(2);
        if !is_string_enum {
            return;
        }
        values.extend(b["enum"].as_array().unwrap().iter().cloned());
    }
    obj.remove("anyOf");
    obj.insert("type".into(), Value::String("string".into()));
    obj.insert("enum".into(), Value::Array(values));
}
