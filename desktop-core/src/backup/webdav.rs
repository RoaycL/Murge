use super::archive::{Result, MAX_ARCHIVE};
use serde::Deserialize;
use serde_json::Value;
use std::time::Duration;

#[derive(Deserialize)]
pub struct Target {
    url: String,
    username: String,
    password: String,
}

pub fn validate(value: &Value) -> Result<Target> {
    let mut target: Target =
        serde_json::from_value(value.clone()).map_err(|_| "WebDAV 参数无效")?;
    if target.url.encode_utf16().count() > 2048
        || target.username.encode_utf16().count() > 256
        || target.password.encode_utf16().count() > 1024
    {
        return Err("WebDAV 参数无效".into());
    }
    let url = url::Url::parse(&target.url).map_err(|_| "请输入有效的 WebDAV 文件地址")?;
    if url.scheme() != "https"
        || url.host_str().is_none()
        || !url.username().is_empty()
        || url.password().is_some()
        || url.query().is_some()
        || url.fragment().is_some()
        || !url.path().to_lowercase().ends_with(".murge-backup")
    {
        return Err(
            "WebDAV 地址须为 HTTPS 且指向 .murge-backup 文件，不能包含账号、查询参数或片段".into(),
        );
    }
    if !target.password.is_empty() && target.username.is_empty() {
        return Err("请填写 WebDAV 用户名".into());
    }
    target.url = url.into();
    Ok(target)
}

fn status(code: u16, expected: &[u16]) -> Result<()> {
    if expected.contains(&code) {
        return Ok(());
    }
    let reason = match code {
        401 | 403 => "WebDAV 认证失败或没有权限",
        404 => "WebDAV 备份文件不存在",
        409 => "WebDAV 上级文件夹不存在且无法自动创建",
        300..=399 => "WebDAV 服务要求重定向，请填写最终 HTTPS 文件地址",
        _ => "WebDAV 请求失败",
    };
    Err(format!("{reason}（HTTP {code}）"))
}

const NETWORK_ERROR: &str = "WebDAV 网络连接失败或超时";

/// `None` is the direct route (no system/env proxy); `Some` goes through the
/// running core's mixed-port.
fn client(proxy: Option<&str>) -> Result<reqwest::Client> {
    let builder = match proxy {
        Some(url) => crate::outbound::proxied_builder(url).ok_or(NETWORK_ERROR)?,
        // Fail over to the proxy quickly when the server is unreachable.
        None => crate::outbound::direct_builder().connect_timeout(Duration::from_secs(10)),
    };
    builder
        .redirect(reqwest::redirect::Policy::none())
        .timeout(Duration::from_secs(30))
        .build()
        .map_err(|_| NETWORK_ERROR.into())
}

/// Direct first; only a transport failure (never an HTTP answer such as 401
/// or 404) retries the whole operation once through the running core.
async fn direct_then_proxy<T, F, Fut>(operation: F) -> Result<T>
where
    F: Fn(reqwest::Client) -> Fut,
    Fut: std::future::Future<Output = Result<T>>,
{
    direct_then_proxy_via(crate::outbound::live_proxy_url(), operation).await
}

async fn direct_then_proxy_via<T, F, Fut>(
    proxy_url: impl std::future::Future<Output = Option<String>>,
    operation: F,
) -> Result<T>
where
    F: Fn(reqwest::Client) -> Fut,
    Fut: std::future::Future<Output = Result<T>>,
{
    match operation(client(None)?).await {
        Err(error) if error == NETWORK_ERROR => match proxy_url.await {
            Some(proxy) => operation(client(Some(&proxy))?).await,
            None => Err(error),
        },
        result => result,
    }
}

async fn send(target: &Target, request: reqwest::RequestBuilder) -> Result<reqwest::Response> {
    let mut request = request.header("Cache-Control", "no-store");
    if !target.username.is_empty() {
        request = request.basic_auth(&target.username, Some(&target.password));
    }
    // Never stringify reqwest errors: they can contain the complete URL.
    request.send().await.map_err(|_| NETWORK_ERROR.into())
}

async fn request(
    client: &reqwest::Client,
    target: &Target,
    body: Option<Vec<u8>>,
) -> Result<reqwest::Response> {
    let request = if let Some(bytes) = body {
        if bytes.len() > MAX_ARCHIVE {
            return Err("备份文件超过上限".into());
        }
        client
            .put(&target.url)
            .header("Content-Type", "application/octet-stream")
            .body(bytes)
    } else {
        client.get(&target.url)
    };
    send(target, request).await
}

/// Parent collection URLs of the file, outermost first, each ending in `/`.
fn parent_collections(file_url: &str) -> Vec<String> {
    let Ok(url) = url::Url::parse(file_url) else {
        return Vec::new();
    };
    let segments: Vec<&str> = url.path().split('/').filter(|s| !s.is_empty()).collect();
    let mut out = Vec::new();
    let mut path = String::from("/");
    for segment in segments.iter().take(segments.len().saturating_sub(1)) {
        path.push_str(segment);
        path.push('/');
        let mut dir = url.clone();
        dir.set_path(&path);
        out.push(dir.to_string());
    }
    out
}

/// Creates missing parent folders. 405 means the collection already exists.
async fn create_parents(client: &reqwest::Client, target: &Target) -> Result<()> {
    let method = reqwest::Method::from_bytes(b"MKCOL").map_err(|_| "WebDAV 参数无效")?;
    for dir in parent_collections(&target.url) {
        let response = send(target, client.request(method.clone(), &dir)).await?;
        status(response.status().as_u16(), &[200, 201, 204, 405])?;
    }
    Ok(())
}

pub async fn upload(target: &Value, archive: Vec<u8>) -> Result<()> {
    let target = validate(target)?;
    direct_then_proxy(|client| upload_with(client, &target, &archive)).await
}

async fn upload_with(client: reqwest::Client, target: &Target, archive: &[u8]) -> Result<()> {
    let response = request(&client, target, Some(archive.to_vec())).await?;
    let code = response.status().as_u16();
    if code == 409 {
        // Many servers (Nextcloud, Jianguoyun, Synology) reject PUT into a missing folder.
        create_parents(&client, target).await?;
        let response = request(&client, target, Some(archive.to_vec())).await?;
        return status(response.status().as_u16(), &[200, 201, 204]);
    }
    status(code, &[200, 201, 204])
}

pub async fn download(target: &Value) -> Result<Vec<u8>> {
    let target = validate(target)?;
    direct_then_proxy(|client| download_with(client, &target)).await
}

async fn download_with(client: reqwest::Client, target: &Target) -> Result<Vec<u8>> {
    let mut response = request(&client, target, None).await?;
    status(response.status().as_u16(), &[200])?;
    if response
        .content_length()
        .is_some_and(|size| size > MAX_ARCHIVE as u64)
    {
        return Err("WebDAV 备份文件超过上限".into());
    }
    let mut bytes = Vec::new();
    while let Some(chunk) = response.chunk().await.map_err(|_| NETWORK_ERROR)? {
        if bytes.len() + chunk.len() > MAX_ARCHIVE {
            return Err("WebDAV 备份文件超过上限".into());
        }
        bytes.extend(chunk);
    }
    Ok(bytes)
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    #[test]
    fn target_validation_rejects_redirectable_or_credential_urls() {
        for url in [
            "http://example.com/a.murge-backup",
            "https://u:p@example.com/a.murge-backup",
            "https://example.com/a.murge-backup?token=secret",
            "https://example.com/a.murge-backup#x",
            "https://example.com/a.zip",
        ] {
            assert!(validate(&json!({"url":url,"username":"","password":""})).is_err());
        }
        assert!(validate(
            &json!({"url":"https://example.com/a.murge-backup","username":"","password":"secret"})
        )
        .is_err());
        assert!(validate(
            &json!({"url":"https://example.com/a.murge-backup","username":"u","password":"secret"})
        )
        .is_ok());
    }
    #[test]
    fn maps_auth_missing_redirect_and_http_errors() {
        assert!(status(204, &[200, 201, 204]).is_ok());
        assert!(status(401, &[200]).unwrap_err().contains("认证"));
        assert!(status(404, &[200]).unwrap_err().contains("不存在"));
        assert!(status(302, &[200]).unwrap_err().contains("重定向"));
        assert_eq!(
            status(500, &[200]).unwrap_err(),
            "WebDAV 请求失败（HTTP 500）"
        );
    }
    #[tokio::test]
    async fn only_transport_failures_retry_through_the_proxy() {
        use std::sync::atomic::{AtomicUsize, Ordering};
        let proxy = || async { Some("http://127.0.0.1:7890".to_string()) };
        // Unreachable directly → one more attempt through the proxy.
        let calls = AtomicUsize::new(0);
        let result = direct_then_proxy_via(proxy(), |_client| {
            let attempt = calls.fetch_add(1, Ordering::SeqCst);
            async move {
                if attempt == 0 {
                    Err(NETWORK_ERROR.to_string())
                } else {
                    Ok("via proxy")
                }
            }
        })
        .await;
        assert_eq!(result.unwrap(), "via proxy");
        assert_eq!(calls.load(Ordering::SeqCst), 2);
        // An HTTP answer (e.g. 401) is final: the server was reached.
        let calls = AtomicUsize::new(0);
        let result: Result<()> = direct_then_proxy_via(proxy(), |_client| {
            calls.fetch_add(1, Ordering::SeqCst);
            async { Err(status(401, &[200]).unwrap_err()) }
        })
        .await;
        assert!(result.unwrap_err().contains("认证"));
        assert_eq!(calls.load(Ordering::SeqCst), 1);
        // No core running → the direct failure stands.
        let calls = AtomicUsize::new(0);
        let result: Result<()> = direct_then_proxy_via(async { None }, |_client| {
            calls.fetch_add(1, Ordering::SeqCst);
            async { Err(NETWORK_ERROR.to_string()) }
        })
        .await;
        assert_eq!(result.unwrap_err(), NETWORK_ERROR);
        assert_eq!(calls.load(Ordering::SeqCst), 1);
    }

    #[test]
    fn lists_parent_collections_for_mkcol() {
        assert_eq!(
            parent_collections("https://dav.example.com/dav/Murge/murge.murge-backup"),
            vec![
                "https://dav.example.com/dav/".to_string(),
                "https://dav.example.com/dav/Murge/".to_string()
            ]
        );
        assert!(parent_collections("https://dav.example.com/a.murge-backup").is_empty());
    }
    #[tokio::test]
    async fn upload_and_preview_validate_in_rust_before_network_access() {
        assert!(upload(&Value::Null, vec![]).await.is_err());
        assert!(download(&Value::Null).await.is_err());
    }
}
