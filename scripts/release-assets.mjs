#!/usr/bin/env node
// Build tools/release-signer with cargo build --locked --release, then run
// node scripts/release-assets.mjs --version 1.2.3 --tag v1.2.3 --dir dist
//   [--notes-file notes.md] [--dry-run]
// Production requires MURGE_SIGNING_PRIVATE_KEY and, for a protected key,
// MURGE_SIGNING_PRIVATE_KEY_PASSWORD. Dry runs always use a disposable pair.
import { execFile } from 'node:child_process'
import { createHash } from 'node:crypto'
import { readFile, readdir, writeFile } from 'node:fs/promises'
import { dirname, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { parseArgs, promisify } from 'node:util'
import { PLATFORM_KEYS, buildManifest, pinnedPublicKey, validateVersion } from './updater-manifest.mjs'

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..')

export function installerName(productName, version, arch) {
  return `${productName}_${version}_${arch}-setup.exe`
}

/** Pick exactly one installer per architecture; anything else is an error. */
export function selectInstallers(fileNames, productName, version) {
  const installers = {}
  for (const arch of Object.keys(PLATFORM_KEYS)) {
    const expected = installerName(productName, version, arch)
    if (!fileNames.includes(expected)) throw new Error(`missing installer ${expected}`)
    installers[arch] = expected
  }
  const extra = fileNames.filter((name) => name.endsWith('-setup.exe') && !Object.values(installers).includes(name))
  if (extra.length > 0) throw new Error(`unexpected installers: ${extra.join(', ')}`)
  return installers
}

async function sign(paths, version, dryRun) {
  const target = process.env.CARGO_TARGET_DIR ?? join(root, 'tools/release-signer/target')
  const binary = process.platform === 'win32' ? 'release-signer.exe' : 'release-signer'
  const signer = process.env.MURGE_RELEASE_SIGNER ?? join(target, 'release', binary)
  const env = { ...process.env }
  if (dryRun) {
    delete env.MURGE_SIGNING_PRIVATE_KEY
    delete env.MURGE_SIGNING_PRIVATE_KEY_PASSWORD
  } else if (!env.MURGE_SIGNING_PRIVATE_KEY) {
    throw new Error('MURGE_SIGNING_PRIVATE_KEY is not set')
  }
  const pinned = await pinnedPublicKey()
  const mode = dryRun ? ['--dry-run'] : ['--public-key', pinned]
  const { stdout } = await promisify(execFile)(signer, ['--app-version', version, ...mode, ...paths], { env })
  return dryRun ? stdout.trim() : pinned
}

async function main(argv) {
  const text = { type: 'string' }
  const { values: options } = parseArgs({ args: argv, options: {
    version: text, tag: text, dir: text, 'notes-file': text, 'dry-run': { type: 'boolean' }
  } })
  const { version, tag, dir } = options
  if (!version || !tag || !dir) throw new Error('--version, --tag and --dir are required')
  validateVersion(version)
  if (tag !== `v${version}`) throw new Error('tag must match the signed version')
  const brand = JSON.parse(await readFile(resolve(root, 'brand.config.json'), 'utf8'))
  const names = selectInstallers(await readdir(dir), brand.productName, version)
  const dryRun = options['dry-run']
  const publicKey = await sign(Object.values(names).map((name) => resolve(dir, name)), version, dryRun)
  const installers = {}
  const checksums = []
  for (const [arch, fileName] of Object.entries(names)) {
    const path = join(dir, fileName)
    const data = await readFile(path)
    installers[arch] = { fileName, data, signature: await readFile(`${path}.sig`, 'utf8') }
    checksums.push(`${createHash('sha256').update(data).digest('hex')} *${fileName}`)
  }

  const notesFile = options['notes-file']
  const manifest = buildManifest({
    version,
    tag,
    notes: notesFile ? await readFile(notesFile, 'utf8') : '',
    pubDate: new Date().toISOString(),
    repositoryUrl: brand.repositoryUrl,
    productName: brand.productName,
    publicKey,
    installers
  })
  await writeFile(join(dir, 'latest.json'), `${JSON.stringify(manifest, null, 2)}\n`)
  await writeFile(join(dir, 'SHA256SUMS.txt'), `${checksums.join('\n')}\n`)
  process.stdout.write(`${dryRun ? 'DRY RUN only: ' : ''}signed ${Object.values(names).join(', ')}; wrote latest.json and SHA256SUMS.txt\n`)
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main(process.argv.slice(2)).catch((error) => {
    process.stderr.write(`release-assets: ${error instanceof Error ? error.message : String(error)}\n`)
    process.exitCode = 1
  })
}
