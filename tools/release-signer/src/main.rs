//! Sign NSIS installers for scripts/release-assets.mjs. Private keys are
//! accepted only through the environment. Dry runs never read or save one.
use base64::{engine::general_purpose::STANDARD, Engine};
use minisign::{KeyPair, PublicKey, PublicKeyBox, SecretKey, SecretKeyBox};
use std::env;
use std::fs::File;
use std::io::{Read, Seek, Write};
use std::path::Path;
use std::time::{SystemTime, UNIX_EPOCH};

type Result<T> = std::result::Result<T, Box<dyn std::error::Error>>;
const USAGE: &str =
    "release-signer --app-version VERSION (--public-key BASE64 | --dry-run) INSTALLER...";

fn unpack(encoded: &str) -> Result<String> {
    Ok(String::from_utf8(STANDARD.decode(encoded.trim())?)?)
}

fn release_pair(public: &str, secret: &str, password: String) -> Result<KeyPair> {
    let pk = PublicKey::from_box(PublicKeyBox::from_string(&unpack(public)?)?)?;
    let sk_box = SecretKeyBox::from_string(&unpack(secret)?)?;
    // Some legacy keys are encrypted with an empty password. Never prompt
    // in CI, and never treat a bad password as an unencrypted secret.
    let sk = SecretKey::from_box(sk_box, Some(password))?;
    if PublicKey::from_secret_key(&sk)? != pk || sk.keynum() != pk.keynum() {
        return Err("signing key does not match the pinned release key".into());
    }
    Ok(KeyPair { pk, sk })
}

fn sign_installer(pair: &KeyPair, path: &Path, version: &str) -> Result<String> {
    let name = path.file_name().and_then(|s| s.to_str()).ok_or(USAGE)?;
    if name.chars().any(char::is_control)
        || !["x64", "arm64"]
            .iter()
            .any(|arch| name.ends_with(&format!("_{version}_{arch}-setup.exe")))
        || !path.symlink_metadata()?.is_file()
    {
        return Err("expected an NSIS installer for this version".into());
    }
    let mut input = File::open(path)?;
    let mut header = [0; 2];
    input.read_exact(&mut header)?;
    if &header != b"MZ" {
        return Err("expected a Windows executable".into());
    }
    input.rewind()?;
    sign(pair, input, name, version)
}

fn sign(pair: &KeyPair, input: impl Read, name: &str, version: &str) -> Result<String> {
    let now = SystemTime::now().duration_since(UNIX_EPOCH)?.as_secs();
    let comment = format!("timestamp:{now}\tfile:{name}\tversion:{version}");
    let signature = minisign::sign(Some(&pair.pk), &pair.sk, input, Some(&comment), None)?;
    Ok(STANDARD.encode(signature.into_string()))
}

fn run() -> Result<()> {
    let mut args = env::args().skip(1);
    if args.next().as_deref() != Some("--app-version") {
        return Err(USAGE.into());
    }
    let version = args.next().ok_or(USAGE)?;
    if !semver::Version::parse(&version)?.build.is_empty() {
        return Err("build metadata is not supported in release versions".into());
    }
    let pair = match args.next().as_deref() {
        Some("--dry-run") => KeyPair::generate_unencrypted_keypair()?,
        Some("--public-key") => {
            let public = args.next().ok_or(USAGE)?;
            let secret = env::var("MURGE_SIGNING_PRIVATE_KEY")
                .map_err(|_| "MURGE_SIGNING_PRIVATE_KEY is not set")?;
            let password = env::var("MURGE_SIGNING_PRIVATE_KEY_PASSWORD").unwrap_or_default();
            release_pair(&public, &secret, password)
                .map_err(|_| "invalid signing key, password, or mismatched pinned public key")?
        }
        _ => return Err(USAGE.into()),
    };
    let paths: Vec<_> = args.collect();
    if paths.is_empty() {
        return Err(USAGE.into());
    }
    for name in paths {
        let path = Path::new(&name);
        let signature = sign_installer(&pair, path, &version)?;
        let mut out = File::create_new(path.with_extension("exe.sig"))?;
        out.write_all(signature.as_bytes())?;
    }
    // The caller independently verifies every signature with the configured
    // public key. Only a dry run trusts this output as its verification key.
    println!("{}", STANDARD.encode(pair.pk.to_box()?.to_string()));
    Ok(())
}

fn main() {
    if let Err(err) = run() {
        eprintln!("release-signer: {err}");
        std::process::exit(1);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use minisign_verify::{PublicKey as ClientKey, Signature};

    #[test]
    fn protected_release_key_produces_client_compatible_signatures() -> Result<()> {
        let password = "temporary test password";
        let original = KeyPair::generate_encrypted_keypair(Some(password.into()))?;
        let public = STANDARD.encode(original.pk.to_box()?.to_string());
        let secret = STANDARD.encode(original.sk.to_box(None)?.to_string());
        let pair = release_pair(&public, &secret, password.into())?;
        let data = b"MZ installer fixture";
        let encoded = sign(
            &pair,
            &data[..],
            "Murge_2.0.0-beta.1_x64-setup.exe",
            "2.0.0-beta.1",
        )?;
        let client_key = ClientKey::decode(&unpack(&public)?)?;
        let signature = Signature::decode(&unpack(&encoded)?)?;
        client_key.verify(data, &signature, false)?;
        assert!(signature
            .trusted_comment()
            .ends_with("\tfile:Murge_2.0.0-beta.1_x64-setup.exe\tversion:2.0.0-beta.1"));
        assert!(client_key.verify(b"MZ changed", &signature, false).is_err());
        let other = KeyPair::generate_unencrypted_keypair()?;
        let wrong = STANDARD.encode(other.pk.to_box()?.to_string());
        assert!(release_pair(&wrong, &secret, password.into()).is_err());
        assert!(release_pair(&public, &secret, String::new()).is_err());
        Ok(())
    }
}
