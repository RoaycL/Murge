//! Transport and verification for the signed Windows release feeds.
use super::{
    installer_file_name, parse_release_version, DOWNLOAD_TIMEOUT, FEED_PROBE_TIMEOUT, MANIFEST_NAME,
};
use base64::Engine;
use minisign_verify::{PublicKey, Signature};
use serde::Deserialize;
use std::collections::HashMap;
use url::Url;

const MANIFEST_LIMIT: usize = 1024 * 1024;
const INSTALLER_LIMIT: usize = 512 * 1024 * 1024;
const CONFIG: &str = include_str!("../../updater.json");

#[derive(Clone)]
pub(super) struct Offer {
    pub version: String,
    pub body: Option<String>,
    pub download_url: Url,
    pub signature: String,
}

#[derive(Deserialize)]
struct Manifest {
    version: String,
    notes: Option<String>,
    platforms: HashMap<String, Asset>,
}

#[derive(Deserialize)]
struct Asset {
    url: String,
    signature: String,
}

fn decode(text: &str) -> Result<String, String> {
    let bytes = base64::engine::general_purpose::STANDARD
        .decode(text.trim())
        .map_err(|e| e.to_string())?;
    String::from_utf8(bytes).map_err(|e| e.to_string())
}

pub(super) fn pinned_key() -> Result<PublicKey, String> {
    let config: serde_json::Value = serde_json::from_str(CONFIG).map_err(|e| e.to_string())?;
    if config["requireSignedVersion"] != true {
        return Err("更新签名策略缺少版本绑定".into());
    }
    let encoded = config["pubkey"].as_str().ok_or("未配置更新签名公钥")?;
    PublicKey::decode(&decode(encoded)?).map_err(|e| e.to_string())
}

// Reject duplicate metadata rather than letting two parsers pick different
// values. This preflight is repeated on the authenticated comment below.
fn check_comment(comment: &str, version: &str, file_name: &str) -> Result<(), String> {
    let mut fields = HashMap::new();
    for field in comment.split('\t') {
        if let Some((key, value)) = field.split_once(':') {
            if fields.insert(key, value).is_some() {
                return Err("更新签名包含重复字段".into());
            }
        }
    }
    let signed = fields.get("version").and_then(|v| parse_release_version(v));
    if signed.is_none() || signed != parse_release_version(version) {
        return Err("更新签名与发布版本不匹配".into());
    }
    if fields.get("file").copied() != Some(file_name) {
        return Err("更新签名与安装包文件名不匹配".into());
    }
    Ok(())
}

pub(super) fn signed_fields_match(
    signature: &str,
    version: &str,
    file_name: &str,
) -> Result<(), String> {
    let preflight = Signature::decode(&decode(signature)?).map_err(|e| e.to_string())?;
    check_comment(preflight.trusted_comment(), version, file_name)
}

fn parse_manifest(bytes: &[u8], arch: &str, product: &str) -> Result<Offer, String> {
    let mut feed: Manifest = serde_json::from_slice(bytes).map_err(|e| e.to_string())?;
    let version = parse_release_version(&feed.version)
        .ok_or("无效的更新版本号")?
        .to_string();
    let suffix = match arch {
        "x86_64" => "x64",
        "aarch64" => "arm64",
        _ => return Err("当前架构不支持自动更新".into()),
    };
    let asset = feed
        .platforms
        .remove(&format!("windows-{arch}"))
        .ok_or("更新清单缺少当前架构的安装包")?;
    let download_url = Url::parse(&asset.url).map_err(|e| e.to_string())?;
    if installer_file_name(&download_url) != format!("{product}_{version}_{suffix}-setup.exe") {
        return Err("安装包的产品、版本或架构不匹配".into());
    }
    Ok(Offer {
        version,
        body: feed.notes,
        download_url,
        signature: asset.signature,
    })
}

async fn fetch(
    url: &str,
    timeout: std::time::Duration,
    limit: usize,
    mut progress: impl FnMut(usize, Option<u64>) -> bool,
) -> Result<Vec<u8>, String> {
    let client = reqwest::Client::builder()
        .https_only(true)
        .user_agent(concat!("Murge-Updater/", env!("CARGO_PKG_VERSION")))
        .timeout(timeout)
        .build()
        .map_err(|e| e.to_string())?;
    let mut response = client
        .get(url)
        .send()
        .await
        .map_err(|e| e.without_url().to_string())?;
    if response.status() != reqwest::StatusCode::OK {
        return Err(format!("更新源返回 {}", response.status()));
    }
    let total = response.content_length();
    if total.is_some_and(|n| n > limit as u64) {
        return Err("更新文件超过大小限制".into());
    }
    let mut bytes = Vec::new();
    while let Some(chunk) = response
        .chunk()
        .await
        .map_err(|e| e.without_url().to_string())?
    {
        if chunk.len() > limit - bytes.len() {
            return Err("更新文件超过大小限制".into());
        }
        bytes.try_reserve(chunk.len()).map_err(|e| e.to_string())?;
        bytes.extend_from_slice(&chunk);
        if !progress(chunk.len(), total) {
            return Err("更新通道已切换".into());
        }
    }
    Ok(bytes)
}

pub(super) async fn check(base: &str) -> Result<Offer, String> {
    let url = format!("{base}/{MANIFEST_NAME}");
    let bytes = fetch(&url, FEED_PROBE_TIMEOUT, MANIFEST_LIMIT, |_, _| true).await?;
    parse_manifest(
        &bytes,
        std::env::consts::ARCH,
        &crate::brand::load_brand()?.product_name,
    )
}

pub(super) async fn download(
    url: &str,
    progress: impl FnMut(usize, Option<u64>) -> bool,
) -> Result<Vec<u8>, String> {
    fetch(url, DOWNLOAD_TIMEOUT, INSTALLER_LIMIT, progress).await
}

fn verify_with_key(key: &PublicKey, offer: &Offer, bytes: &[u8]) -> Result<(), String> {
    let signature = Signature::decode(&decode(&offer.signature)?).map_err(|e| e.to_string())?;
    // Existing releases use both Ed and ED. Both require a valid file
    // signature AND a valid global signature covering the trusted comment.
    key.verify(bytes, &signature, true)
        .map_err(|e| e.to_string())?;
    check_comment(
        signature.trusted_comment(),
        &offer.version,
        &installer_file_name(&offer.download_url),
    )?;
    if !bytes.starts_with(b"MZ") {
        return Err("更新包不是 Windows 安装程序".into());
    }
    Ok(())
}

pub(super) fn verify(offer: &Offer, bytes: &[u8]) -> Result<(), String> {
    verify_with_key(&pinned_key()?, offer, bytes)
}

#[cfg(any(windows, test))]
fn match_verified_bytes(mut locked: impl std::io::Read, bytes: &[u8]) -> Result<(), String> {
    let mut block = [0u8; 32768];
    for chunk in bytes.chunks(block.len()) {
        let part = &mut block[..chunk.len()];
        locked.read_exact(part).map_err(|e| e.to_string())?;
        if part != chunk {
            return Err("安装包写入后内容不一致".into());
        }
    }
    if locked.read(&mut block[..1]).map_err(|e| e.to_string())? != 0 {
        return Err("安装包写入后长度不一致".into());
    }
    Ok(())
}

#[cfg(windows)]
fn installer_dir() -> std::io::Result<tempfile::TempDir> {
    use std::os::windows::fs::MetadataExt;
    use windows::Win32::Storage::FileSystem::FILE_ATTRIBUTE_REPARSE_POINT;

    let root = std::env::temp_dir().join("MurgeUpdates");
    std::fs::create_dir_all(&root)?;
    let plain_dir = |path: &std::path::Path| {
        path.symlink_metadata()
            .is_ok_and(|m| m.is_dir() && m.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT.0 == 0)
    };
    if !plain_dir(&root) {
        return Err(std::io::Error::other("无效的更新暂存目录"));
    }
    // An NSIS process can reopen its own executable after launch. Retain it
    // until the next install, and never recursively delete staging contents.
    for entry in std::fs::read_dir(&root)?.flatten() {
        let path = entry.path();
        if entry.file_name().to_string_lossy().starts_with("setup-") && plain_dir(&path) {
            let _ = std::fs::remove_file(path.join("setup.exe"));
            let _ = std::fs::remove_dir(path);
        }
    }
    tempfile::Builder::new().prefix("setup-").tempdir_in(root)
}

#[cfg(windows)]
pub(super) fn install(bytes: &[u8], restart: bool) -> Result<(), String> {
    use std::fs::{File, OpenOptions};
    use std::io::Write;
    use std::os::windows::fs::OpenOptionsExt;
    use windows::{
        core::{w, HSTRING, PCWSTR},
        Win32::{
            Storage::FileSystem::FILE_SHARE_READ,
            System::Com::{CoInitializeEx, CoUninitialize, COINIT_APARTMENTTHREADED},
            UI::{
                Shell::{ShellExecuteExW, SEE_MASK_NOASYNC, SHELLEXECUTEINFOW},
                WindowsAndMessaging::SW_SHOW,
            },
        },
    };

    let dir = installer_dir().map_err(|e| e.to_string())?;
    // Never use a network-provided string as a local path or command line.
    let path = dir.path().join("setup.exe");
    let mut file = File::create_new(&path).map_err(|e| e.to_string())?;
    file.write_all(bytes)
        .and_then(|_| file.sync_all())
        .map_err(|e| e.to_string())?;
    drop(file);

    // Compare the file with the verified bytes *after* reopening it read-only,
    // denying replacement or writes until Windows has launched the installer.
    let mut locked = OpenOptions::new()
        .read(true)
        .share_mode(FILE_SHARE_READ.0)
        .open(&path)
        .map_err(|e| e.to_string())?;
    match_verified_bytes(&mut locked, bytes)?;
    let executable = HSTRING::from(path.as_os_str());
    let directory = HSTRING::from(dir.path().as_os_str());
    let mut launch = SHELLEXECUTEINFOW {
        cbSize: std::mem::size_of::<SHELLEXECUTEINFOW>() as u32,
        fMask: SEE_MASK_NOASYNC,
        lpVerb: w!("open"),
        lpFile: PCWSTR(executable.as_ptr()),
        lpDirectory: PCWSTR(directory.as_ptr()),
        lpParameters: if restart {
            w!("/P /UPDATE /R")
        } else {
            w!("/P /UPDATE")
        },
        nShow: SW_SHOW.0,
        ..Default::default()
    };
    // SAFETY: all strings and the locked file outlive the synchronous launch.
    unsafe {
        let initialized = CoInitializeEx(None, COINIT_APARTMENTTHREADED).is_ok();
        let result = ShellExecuteExW(&mut launch);
        if initialized {
            CoUninitialize();
        }
        result.map_err(|e| e.to_string())?;
    }
    let _ = dir.keep();
    Ok(())
}

#[cfg(not(windows))]
pub(super) fn install(_bytes: &[u8], _restart: bool) -> Result<(), String> {
    Err(super::NOT_SUPPORTED.into())
}

#[cfg(test)]
mod tests {
    use super::*;
    use base64::engine::general_purpose::STANDARD;
    use serde_json::json;

    // Static, disposable-key fixtures covering both release signing formats.
    const FILE: &str = "Murge_9.9.9_x64-setup.exe";
    const DATA: &[u8] = b"MZ test fixture";
    const TEST_KEY: &str = "dW50cnVzdGVkIGNvbW1lbnQ6IHRlc3QKUldUQzlKWFZpMnBNN1hLK2N1emwxT1lCU0tHaGk1ZlRNbTl2VFM4MU9COWNmRm5uVmQ3Y3RWcngK";
    const MODERN: &str = "dW50cnVzdGVkIGNvbW1lbnQ6IHRlc3QKUlVUQzlKWFZpMnBNN2ZIeFRFeGJYMUVIZlg0V3JqS25WN2tFei9tUEVBcVh2SWJxZ09TTVlQdk9iWXZoZU5YTmI3TGlQcUF2OGdQMXB4YzAzdjZRZFovVlRmbnZIRERwWWdNPQp0cnVzdGVkIGNvbW1lbnQ6IHRpbWVzdGFtcDoxCWZpbGU6TXVyZ2VfOS45LjlfeDY0LXNldHVwLmV4ZQl2ZXJzaW9uOjkuOS45CmpKRE1XMS9KTUJZMHFnMXJNRitJck1XOG1qbUdGNURpakVyT2dKaXd5czhYZTlFb3VVVHRxYUwvWGVqaFhvMW1TL2JlM3dEMjVqN1FYYkdxWDFkekNnPT0K";
    const LEGACY: &str = "dW50cnVzdGVkIGNvbW1lbnQ6IHRlc3QKUldUQzlKWFZpMnBNN1dQVWwxVWpEdWlkWDdWTmtDdHgzTWxDaEZvUG41SUpwaElBUWRlQnBlSWI4UkpyYnZjcVFVQnJ0U0pleUY5Qm50Z2NPa2QxbmhKVXFBQUU0QVZsNmcwPQp0cnVzdGVkIGNvbW1lbnQ6IHRpbWVzdGFtcDoxCWZpbGU6TXVyZ2VfOS45LjlfeDY0LXNldHVwLmV4ZQl2ZXJzaW9uOjkuOS45CktDdDFBYXJrYUJwLzRCY3JtWXJ4RkNFQUNaUTJEMGNOUVU1WVVRaHVsNW5qN25xT1U5dFZMc0psREkwUkNoSGY0dWhuVVZISUhuV2dabllDd3I1Q0FRPT0K";

    fn manifest(signature: &str) -> serde_json::Value {
        json!({
            "version": "9.9.9",
            "notes": "test release",
            "platforms": {
                "windows-x86_64": {
                    "url": format!("https://github.com/RoaycL/Murge/releases/download/v9.9.9/{FILE}"),
                    "signature": signature
                }
            }
        })
    }

    #[test]
    fn disk_copy_must_match_the_verified_installer_exactly() {
        let data = vec![0x5a; 65_537];
        match_verified_bytes(data.as_slice(), &data).unwrap();
        assert!(match_verified_bytes(&data[..65_536], &data).is_err());
        assert!(match_verified_bytes(data.as_slice(), &data[..65_536]).is_err());
        let mut changed = data.clone();
        changed[32_768] ^= 1;
        assert!(match_verified_bytes(changed.as_slice(), &data).is_err());
    }

    #[test]
    fn an_offer_must_claim_the_version_and_file_its_signature_names() {
        assert!(signed_fields_match(MODERN, "9.9.9", FILE).is_ok());
        assert!(signed_fields_match(MODERN, "v9.9.9", FILE).is_ok());
        assert!(signed_fields_match(MODERN, "99.0.0", FILE).is_err());
        assert!(signed_fields_match(MODERN, "9.9.9", "Murge_9.9.9_arm64-setup.exe").is_err());
        assert!(signed_fields_match("not base64", "9.9.9", FILE).is_err());
    }

    #[test]
    fn release_signatures_bind_bytes_metadata_and_key() {
        let key = PublicKey::decode(&decode(TEST_KEY).unwrap()).unwrap();
        for signature in [MODERN, LEGACY] {
            let offer = parse_manifest(
                manifest(signature).to_string().as_bytes(),
                "x86_64",
                "Murge",
            )
            .unwrap();
            verify_with_key(&key, &offer, DATA).unwrap();
            assert!(verify_with_key(&key, &offer, b"MZ other bytes").is_err());
            assert!(
                verify(&offer, DATA).is_err(),
                "test key is not the release key"
            );

            let mut renamed = offer.clone();
            renamed
                .download_url
                .set_path("/Murge_9.9.9_arm64-setup.exe");
            assert!(verify_with_key(&key, &renamed, DATA).is_err());
            let mut replay = offer.clone();
            replay.version = "9.9.10".to_string();
            assert!(verify_with_key(&key, &replay, DATA).is_err());

            // An edited trusted comment may pass preflight but must never stage.
            let mut tampered = offer.clone();
            let text = decode(signature)
                .unwrap()
                .replace("timestamp:1", "timestamp:2");
            tampered.signature = STANDARD.encode(text);
            signed_fields_match(&tampered.signature, &tampered.version, FILE).unwrap();
            assert!(verify_with_key(&key, &tampered, DATA).is_err());
        }
    }

    #[test]
    fn release_metadata_must_be_present_and_unambiguous() {
        let valid = format!("file:{FILE}\tversion:9.9.9");
        assert!(check_comment(&valid, "9.9.9", FILE).is_ok());
        for invalid in [
            format!("file:{FILE}"),
            "version:9.9.9".into(),
            format!("{valid}\tversion:9.9.9"),
            format!("{valid}\tfile:{FILE}"),
        ] {
            assert!(check_comment(&invalid, "9.9.9", FILE).is_err());
        }
    }

    #[test]
    fn manifest_binds_platform_product_and_release_version() {
        let mut feed = manifest(MODERN);
        let parse = |feed: &serde_json::Value, arch, product| {
            parse_manifest(feed.to_string().as_bytes(), arch, product)
        };
        assert!(parse(&feed, "aarch64", "Murge").is_err());
        assert!(parse(&feed, "x86_64", "Other").is_err());
        feed["version"] = json!("9.9.10");
        assert!(parse(&feed, "x86_64", "Murge").is_err());
        feed["version"] = json!("9.9.9");
        feed["platforms"]["windows-aarch64"] = feed["platforms"]["windows-x86_64"].clone();
        assert!(parse(&feed, "aarch64", "Murge").is_err());
        feed["platforms"]["windows-aarch64"]["url"] = json!(
            "https://github.com/RoaycL/Murge/releases/download/v9.9.9/Murge_9.9.9_arm64-setup.exe"
        );
        let offer = parse(&feed, "aarch64", "Murge").unwrap();
        assert!(signed_fields_match(
            &offer.signature,
            &offer.version,
            &installer_file_name(&offer.download_url)
        )
        .is_err());
    }
}
