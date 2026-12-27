import { createHash } from 'node:crypto'
import { existsSync, readdirSync, readFileSync, statSync } from 'node:fs'
import { join, relative, resolve, sep } from 'node:path'
import { fileURLToPath } from 'node:url'

export const root = resolve(fileURLToPath(new URL('..', import.meta.url)))

export const RUST_TARGETS = {
  x64: 'x86_64-pc-windows-msvc',
  arm64: 'aarch64-pc-windows-msvc'
}

// Refuse a stale publish or a mixed-architecture installer even if every
// file exists and the service template matches the manifest.
export function checkMachine(bytes, arch, name) {
  const expected = { x64: 0x8664, arm64: 0xaa64 }[arch]
  const offset = bytes.length >= 64 ? bytes.readUInt32LE(0x3c) : 0
  if (!expected || offset < 64 || offset + 6 > bytes.length || bytes.readUInt16LE(0) !== 0x5a4d ||
      bytes.readUInt32LE(offset) !== 0x4550 || bytes.readUInt16LE(offset + 4) !== expected) {
    throw new Error('Expected a ' + arch + ' Windows PE file: ' + name)
  }
}

// Paths shared with the service installer and the NSIS hooks.
const GEODATA_PATTERN = /\.(dat|metadb|mmdb)$|^resolved-assets\.json$/

export function resolvedManifest(base = root) {
  const path = join(base, 'resources', 'mihomo-resolved.json')
  if (!existsSync(path)) throw new Error('resources/mihomo-resolved.json is missing: run npm run kernel:prepare first')
  return JSON.parse(readFileSync(path, 'utf8'))
}

function sha256File(path) {
  return createHash('sha256').update(readFileSync(path)).digest('hex')
}

function requireFile(path, hint) {
  if (!existsSync(path) || !statSync(path).isFile()) throw new Error(`Missing ${relative(root, path) || path}: ${hint}`)
  return path
}

function listFiles(directory) {
  const files = []
  for (const entry of readdirSync(directory, { withFileTypes: true })) {
    const path = join(directory, entry.name)
    if (entry.isDirectory()) files.push(...listFiles(path))
    else if (entry.isFile()) files.push(path)
  }
  return files.sort()
}

/**
 * The `bundle.resources` map for one arch: absolute source path -> path under
 * $INSTDIR. Verifies everything the installer hooks and the service installer
 * need, so a broken input fails the build instead of the user's install.
 */
export function bundleResources(arch, { base = root, manifest = resolvedManifest(base) } = {}) {
  if (!RUST_TARGETS[arch]) throw new Error(`Unsupported arch: ${arch}`)
  const resources = join(base, 'resources')
  const asset = manifest.assets.find((value) => value.platform === 'win32' && value.arch === arch)
  if (!asset) throw new Error(`No pinned Windows mihomo asset for ${arch}`)
  const map = {}
  const add = (source, target) => { map[source] = target }

  const archive = requireFile(join(resources, 'bin', arch, asset.filename), 'run npm run kernel:prepare')
  if (sha256File(archive) !== asset.sha256) throw new Error(`${asset.filename} does not match its pinned sha256`)
  add(archive, `resources/bin/${asset.filename}`)

  const serviceDir = join(resources, 'tun-service', arch)
  const serviceExe = requireFile(join(serviceDir, 'tun-service.exe'), 'run npm run tun-service:build')
  const templatePath = requireFile(join(serviceDir, 'service-template.json'), 'run npm run tun-service:build')
  const template = JSON.parse(readFileSync(templatePath, 'utf8'))
  if (template.archiveFilename !== asset.filename || template.archiveSha256 !== asset.sha256) {
    throw new Error(`resources/tun-service/${arch}/service-template.json is stale: rerun npm run tun-service:build`)
  }
  const brand = JSON.parse(readFileSync(join(base, 'brand.config.json'), 'utf8'))
  if (template.clientExecutableName !== brand.executableName) {
    throw new Error('service-template.json clientExecutableName must equal brand.executableName')
  }
  add(serviceExe, 'resources/tun-service/tun-service.exe')
  add(templatePath, 'resources/tun-service/service-template.json')

  add(requireFile(join(resources, 'startup', 'register-task.ps1'), 'checked-in file'), 'resources/startup/register-task.ps1')
  for (const file of listFiles(join(resources, 'defaults'))) {
    add(file, `resources/defaults/${relative(join(resources, 'defaults'), file).split(sep).join('/')}`)
  }

  const geodataDir = join(resources, 'geodata')
  const geodata = existsSync(geodataDir) ? readdirSync(geodataDir).filter((name) => GEODATA_PATTERN.test(name)).sort() : []
  for (const expected of manifest.geodata ?? []) {
    const name = expected.outputFilename ?? expected.filename
    if (!geodata.includes(name)) throw new Error(`Missing resources/geodata/${name}: run npm run kernel:prepare`)
  }
  for (const name of geodata) add(join(geodataDir, name), `resources/geodata/${name}`)

  add(requireFile(join(base, 'LICENSE'), 'checked-in file'), 'resources/LICENSE.txt')
  add(requireFile(join(resources, 'THIRD_PARTY_NOTICES.md'), 'checked-in file'), 'resources/THIRD_PARTY_NOTICES.md')
  add(requireFile(join(resources, 'SOURCE_CODE.resolved.md'), 'run npm run kernel:prepare'), 'resources/SOURCE_CODE.md')
  add(join(resources, 'mihomo-resolved.json'), 'resources/mihomo-resolved.json')
  for (const file of listFiles(join(resources, 'licenses'))) {
    add(file, `resources/licenses/${relative(join(resources, 'licenses'), file).split(sep).join('/')}`)
  }
  return map
}
