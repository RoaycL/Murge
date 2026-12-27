#!/usr/bin/env node
// Independently verify signed installers and produce the static latest.json
// consumed by installed clients. Production always uses the pinned release key.
// node scripts/updater-manifest.mjs --version 1.2.3 --x64 x64.exe --arm64 arm64.exe --out latest.json
// node scripts/updater-manifest.mjs --check-feed previous.json --version 1.2.3
import { createHash, createPublicKey, verify } from 'node:crypto'
import { readFile, writeFile } from 'node:fs/promises'
import { basename, dirname, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { parseArgs } from 'node:util'
import { compareVersions } from './release-feeds.mjs'

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..')
export const PLATFORM_KEYS = { x64: 'windows-x86_64', arm64: 'windows-aarch64' }

export async function pinnedPublicKey() {
  const config = JSON.parse(await readFile(resolve(root, 'desktop-core/updater.json'), 'utf8'))
  if (config.requireSignedVersion !== true) throw new Error('release policy requires signed versions')
  if (!config.pubkey?.trim()) throw new Error('no updater public key is pinned')
  return config.pubkey.trim()
}

export function validateVersion(version) {
  if (typeof version !== 'string' || !/^\d+\.\d+\.\d+(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$/.test(version) ||
      version.split(/[.-]/).some((part) => /^\d+$/.test(part) && (/^0\d/.test(part) || !Number.isSafeInteger(Number(part))))) {
    throw new Error(`invalid version: ${version}`)
  }
}

/** Allow an idempotent retry, never replace a newer feed with an older one. */
export function checkFeed(previous, version) {
  validateVersion(version)
  validateVersion(previous?.version)
  if (compareVersions(version, previous.version) < 0) {
    throw new Error(`refusing to downgrade update feed from ${previous.version} to ${version}`)
  }
}

function decode(text, what) {
  const value = Buffer.from(text, 'base64')
  if (!text || value.toString('base64') !== text) throw new Error(`invalid ${what} encoding`)
  return value
}

function unwrap(base64Text, what) {
  const text = new TextDecoder('utf-8', { fatal: true }).decode(decode(base64Text.trim(), what))
  const lines = text.split(/\r?\n/)
  if (!lines[0].startsWith('untrusted comment:')) throw new Error(`invalid minisign ${what}`)
  return lines
}

export function parsePublicKey(base64Text) {
  const raw = decode(unwrap(base64Text, 'public key')[1] ?? '', 'public key')
  if (raw.length !== 42 || raw.subarray(0, 2).toString('latin1') !== 'Ed') {
    throw new Error('public key is not an Ed25519 minisign key')
  }
  return { keyId: raw.subarray(2, 10), key: raw.subarray(10) }
}

export function parseSignature(base64Text) {
  const lines = unwrap(base64Text, 'signature')
  const raw = decode(lines[1] ?? '', 'signature')
  const algorithm = raw.subarray(0, 2).toString('latin1')
  if (raw.length !== 74 || (algorithm !== 'Ed' && algorithm !== 'ED')) {
    throw new Error('signature is not an Ed25519 minisign signature')
  }
  const trustedLine = lines[2] ?? ''
  if (!trustedLine.startsWith('trusted comment: ')) throw new Error('signature has no trusted comment')
  const globalSignature = decode(lines[3] ?? '', 'global signature')
  if (globalSignature.length !== 64) throw new Error('signature has no global signature')
  return {
    prehashed: algorithm === 'ED',
    keyId: raw.subarray(2, 10),
    signature: raw.subarray(10),
    trustedComment: trustedLine.slice('trusted comment: '.length),
    globalSignature
  }
}

/** Verify the file and the global signature covering its trusted comment. */
export function verifyMinisign(data, signatureBase64, publicKeyBase64) {
  const publicKey = parsePublicKey(publicKeyBase64)
  const signature = parseSignature(signatureBase64)
  if (!signature.keyId.equals(publicKey.keyId)) {
    throw new Error('signature was made with a different key than the pinned public key')
  }
  const key = createPublicKey({ key: { kty: 'OKP', crv: 'Ed25519', x: publicKey.key.toString('base64url') }, format: 'jwk' })
  const message = signature.prehashed ? createHash('blake2b512').update(data).digest() : data
  if (!verify(null, message, key, signature.signature)) throw new Error('file signature does not verify')
  const signedComment = Buffer.concat([signature.signature, Buffer.from(signature.trustedComment, 'utf8')])
  if (!verify(null, signedComment, key, signature.globalSignature)) throw new Error('trusted comment signature does not verify')
  const fields = Object.create(null)
  for (const field of signature.trustedComment.split('\t')) {
    const index = field.indexOf(':')
    if (index === -1) continue
    const name = field.slice(0, index)
    if (Object.hasOwn(fields, name)) throw new Error(`duplicate signature field: ${name}`)
    fields[name] = field.slice(index + 1)
  }
  return fields
}

export function repositoryBase(repositoryUrl) {
  const url = new URL(repositoryUrl)
  const path = url.pathname.replace(/\/$/, '').replace(/\.git$/, '')
  if (url.origin !== 'https://github.com' || !/^\/[\w.-]+\/[\w.-]+$/.test(path)) {
    throw new Error(`repositoryUrl is not a GitHub repository: ${repositoryUrl}`)
  }
  return `${url.origin}${path}`
}

export function buildManifest({ version, tag, notes, pubDate, repositoryUrl, productName, publicKey, installers }) {
  validateVersion(version)
  if (!publicKey?.trim()) throw new Error('no updater public key is pinned')
  const releaseTag = tag ?? `v${version}`
  if (releaseTag !== `v${version}`) throw new Error('tag must match the signed version')
  const base = repositoryBase(repositoryUrl)
  const platforms = {}
  for (const [arch, installer] of Object.entries(installers)) {
    if (!Object.hasOwn(PLATFORM_KEYS, arch)) throw new Error(`unknown architecture: ${arch}`)
    const fields = verifyMinisign(installer.data, installer.signature, publicKey)
    if (fields.version !== version) {
      throw new Error(`${installer.fileName}: signature is bound to version ${fields.version ?? '(none)'}, expected ${version}; sign with --app-version`)
    }
    if (fields.file !== installer.fileName) {
      throw new Error(`${installer.fileName}: signature names file ${fields.file ?? '(none)'}`)
    }
    const suffix = `_${version}_${arch}-setup.exe`
    if (!installer.fileName.endsWith(suffix) || (productName && installer.fileName !== `${productName}${suffix}`)) {
      throw new Error(`installer does not match product, version and architecture: ${installer.fileName}`)
    }
    platforms[PLATFORM_KEYS[arch]] = {
      signature: installer.signature.trim(),
      url: `${base}/releases/download/${encodeURIComponent(releaseTag)}/${encodeURIComponent(installer.fileName)}`
    }
  }
  if (Object.keys(platforms).length === 0) throw new Error('no installers given')
  return { version, notes: notes ?? '', pub_date: pubDate, platforms }
}

async function main(argv) {
  const text = { type: 'string' }
  const { values: options } = parseArgs({ args: argv, options: {
    version: text, tag: text, x64: text, arm64: text, 'notes-file': text, out: text, 'check-feed': text
  } })
  const { version, out } = options
  if (options['check-feed']) {
    checkFeed(JSON.parse(await readFile(options['check-feed'], 'utf8')), version)
    return
  }
  if (!version || !out) throw new Error('--version and --out are required')
  const brand = JSON.parse(await readFile(resolve(root, 'brand.config.json'), 'utf8'))
  const publicKey = await pinnedPublicKey()
  const installers = {}
  for (const arch of Object.keys(PLATFORM_KEYS)) {
    const path = options[arch]
    if (!path) continue
    installers[arch] = {
      fileName: basename(path),
      data: await readFile(path),
      signature: await readFile(`${path}.sig`, 'utf8')
    }
  }
  const manifest = buildManifest({
    version,
    tag: options.tag,
    notes: options['notes-file'] ? await readFile(options['notes-file'], 'utf8') : '',
    pubDate: new Date().toISOString(),
    repositoryUrl: brand.repositoryUrl,
    productName: brand.productName,
    publicKey,
    installers
  })
  await writeFile(out, `${JSON.stringify(manifest, null, 2)}\n`)
  process.stdout.write(`wrote ${out} for ${Object.keys(manifest.platforms).join(', ')}\n`)
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main(process.argv.slice(2)).catch((error) => {
    process.stderr.write(`updater-manifest: ${error instanceof Error ? error.message : String(error)}\n`)
    process.exitCode = 1
  })
}
