//! The setup page's form, checked, and the progress it shows.

use serde::Serialize;

/// Crockford base32, the alphabet of setup codes.
const CROCKFORD: &str = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

/// The setup code as the service shows it, `XXXX-XXXX`. Case, spaces and dashes don't matter; the letters Crockford
/// leaves out are read as the digits they look like (O as 0, I and L as 1).
pub fn normalize_setup_code(input: &str) -> Result<String, &'static str> {
    let mut code = String::with_capacity(9);
    for c in input.chars() {
        let c = match c.to_ascii_uppercase() {
            ' ' | '-' => continue,
            'O' => '0',
            'I' | 'L' => '1',
            c => c,
        };
        if !CROCKFORD.contains(c) {
            return Err("The setup code has a character that isn't in it: copy it from WebKVM's Add device page.");
        }
        code.push(c);
    }
    if code.len() != 8 {
        return Err("The setup code has 8 characters, like 7K2M-Q9XD.");
    }
    code.insert(4, '-');
    Ok(code)
}

/// The link host as typed: a host name, optionally with a port. A pasted `https://…/` or `wss://…/device/link` is
/// cut down to the host.
pub fn normalize_link_host(input: &str) -> Result<String, &'static str> {
    let mut host = input.trim();
    for scheme in ["wss://", "https://", "ws://", "http://"] {
        if host.len() >= scheme.len() && host[..scheme.len()].eq_ignore_ascii_case(scheme) {
            host = &host[scheme.len()..];
        }
    }
    let host = host.trim_end_matches('/');
    let host = host.strip_suffix(crate::LINK_PATH).unwrap_or(host).trim_end_matches('/');
    if host.is_empty() {
        return Err("Enter WebKVM's link host, as its Add device page shows it.");
    }
    let valid = host.chars().all(|c| c.is_ascii_alphanumeric() || matches!(c, '.' | '-' | ':' | '[' | ']'));
    if !valid || host.len() > 253 {
        return Err("The link host is a host name, like webkvm-lan.example.com, without a path.");
    }
    Ok(host.to_ascii_lowercase())
}

/// The link's URL on a host.
pub fn link_url(host: &str) -> String {
    format!("wss://{host}{}", crate::LINK_PATH)
}

/// A Wi-Fi network name: 1 to 32 bytes.
pub fn check_ssid(ssid: &str) -> Result<(), &'static str> {
    if ssid.is_empty() || ssid.len() > 32 {
        return Err("Pick the home Wi-Fi network, or type its name (at most 32 characters).");
    }
    Ok(())
}

/// A Wi-Fi password: none for an open network, 8 to 63 characters, or 64 hex digits.
pub fn check_wifi_password(password: &str) -> Result<(), &'static str> {
    let hex64 = password.len() == 64 && password.chars().all(|c| c.is_ascii_hexdigit());
    if password.is_empty() || (8..=63).contains(&password.len()) || hex64 {
        Ok(())
    } else {
        Err("A Wi-Fi password has 8 to 63 characters.")
    }
}

/// The submitted form, checked.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SetupForm {
    pub ssid: String,
    pub password: String,
    pub link_host: String,
    pub setup_code: String,
}

impl SetupForm {
    /// Checks the fields from `application/x-www-form-urlencoded` pairs.
    pub fn from_pairs<'a>(pairs: impl IntoIterator<Item = (String, String)> + 'a) -> Result<Self, &'static str> {
        let (mut ssid, mut password, mut host, mut code) = (None, None, None, None);
        for (k, v) in pairs {
            match k.as_str() {
                "ssid" => ssid = Some(v),
                "password" => password = Some(v),
                "host" => host = Some(v),
                "code" => code = Some(v),
                _ => {}
            }
        }
        let ssid = ssid.unwrap_or_default();
        let password = password.unwrap_or_default();
        check_ssid(&ssid)?;
        check_wifi_password(&password)?;
        Ok(Self {
            ssid,
            password,
            link_host: normalize_link_host(&host.unwrap_or_default())?,
            setup_code: normalize_setup_code(&code.unwrap_or_default())?,
        })
    }
}

/// Decodes `application/x-www-form-urlencoded`.
pub fn parse_form(body: &str) -> Vec<(String, String)> {
    body.split('&')
        .filter(|p| !p.is_empty())
        .map(|p| {
            let (k, v) = p.split_once('=').unwrap_or((p, ""));
            (url_decode(k), url_decode(v))
        })
        .collect()
}

fn url_decode(s: &str) -> String {
    let bytes = s.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut i = 0;
    while i < bytes.len() {
        match bytes[i] {
            b'+' => out.push(b' '),
            b'%' if i + 2 < bytes.len() && bytes[i + 1].is_ascii_hexdigit() && bytes[i + 2].is_ascii_hexdigit() => {
                let hex = std::str::from_utf8(&bytes[i + 1..i + 3]).expect("two hex digits are UTF-8");
                out.push(u8::from_str_radix(hex, 16).expect("two hex digits"));
                i += 2;
            }
            b => out.push(b),
        }
        i += 1;
    }
    String::from_utf8_lossy(&out).into_owned()
}

/// What the setup page shows, as `GET /status` answers it.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(tag = "step", rename_all = "kebab-case")]
pub enum Progress {
    /// Waiting for the form.
    Form,
    JoiningWifi {
        ssid: String,
    },
    WifiFailed {
        message: String,
    },
    Connecting {
        host: String,
    },
    LinkFailed {
        message: String,
    },
    /// The owner types this code into WebKVM.
    Confirm {
        code: String,
    },
    Done,
    /// WebKVM cancelled the setup (4003); a new setup code is needed.
    Cancelled,
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn setup_codes_are_normalised() {
        assert_eq!(normalize_setup_code("7k2m-q9xd").unwrap(), "7K2M-Q9XD");
        assert_eq!(normalize_setup_code(" 7K2M Q9XD ").unwrap(), "7K2M-Q9XD");
        assert_eq!(normalize_setup_code("7K2MQ9XD").unwrap(), "7K2M-Q9XD");
        assert_eq!(normalize_setup_code("OIL0-0000").unwrap(), "0110-0000");
        assert!(normalize_setup_code("7K2M-Q9X").is_err());
        assert!(normalize_setup_code("7K2M-Q9XU").is_err());
        assert!(normalize_setup_code("").is_err());
    }

    #[test]
    fn link_hosts_are_cut_to_the_host() {
        assert_eq!(normalize_link_host("webkvm-lan.ovea.pro").unwrap(), "webkvm-lan.ovea.pro");
        assert_eq!(normalize_link_host(" https://WebKVM-lan.ovea.pro/ ").unwrap(), "webkvm-lan.ovea.pro");
        assert_eq!(normalize_link_host("wss://webkvm-lan.ovea.pro/device/link").unwrap(), "webkvm-lan.ovea.pro");
        assert_eq!(normalize_link_host("webkvm.local:8443").unwrap(), "webkvm.local:8443");
        assert!(normalize_link_host("").is_err());
        assert!(normalize_link_host("host/other").is_err());
        assert!(normalize_link_host("a b").is_err());
        assert_eq!(link_url("webkvm-lan.ovea.pro"), "wss://webkvm-lan.ovea.pro/device/link");
    }

    #[test]
    fn wifi_fields_are_checked() {
        assert!(check_ssid("").is_err());
        assert!(check_ssid(&"x".repeat(33)).is_err());
        assert!(check_ssid("Home").is_ok());
        assert!(check_wifi_password("").is_ok());
        assert!(check_wifi_password("short").is_err());
        assert!(check_wifi_password("long enough").is_ok());
        assert!(check_wifi_password(&"a".repeat(64)).is_ok());
        assert!(check_wifi_password(&"g".repeat(64)).is_err());
    }

    #[test]
    fn the_form_is_decoded_and_checked() {
        let pairs = parse_form("ssid=My+Home%21&password=p%40ss+word&host=webkvm-lan.ovea.pro&code=7k2m-q9xd&x=1");
        let form = SetupForm::from_pairs(pairs).unwrap();
        assert_eq!(
            form,
            SetupForm {
                ssid: "My Home!".into(),
                password: "p@ss word".into(),
                link_host: "webkvm-lan.ovea.pro".into(),
                setup_code: "7K2M-Q9XD".into(),
            }
        );
        assert!(SetupForm::from_pairs(parse_form("ssid=a&host=h&code=")).is_err());
        assert_eq!(
            parse_form("a=%E2%9C%93&b=%zz&c=%4"),
            vec![("a".into(), "✓".into()), ("b".into(), "%zz".into()), ("c".into(), "%4".into()),]
        );
    }

    #[test]
    fn progress_serialises_for_the_page() {
        let json = serde_json::to_string(&Progress::Confirm { code: "896724".into() }).unwrap();
        assert_eq!(json, r#"{"step":"confirm","code":"896724"}"#);
        assert_eq!(serde_json::to_string(&Progress::Form).unwrap(), r#"{"step":"form"}"#);
    }
}
