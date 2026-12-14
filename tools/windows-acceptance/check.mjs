// Offline. No subprocesses, registry, network or discovery of the user's profile.
import { createHash } from 'node:crypto'
import { existsSync, readFileSync, statSync } from 'node:fs'
import { join } from 'node:path'
import { isDeepStrictEqual } from 'node:util'
import { pathToFileURL } from 'node:url'
import { bundleResources, root } from '../../scripts/tauri-package.mjs'

const source = path => readFileSync(join(root, path), 'utf8')
const manifest = path => JSON.parse(source(path))
const sha256 = bytes => createHash('sha256').update(bytes).digest('hex')
const arches = ['x64', 'arm64']
const modes = ['off', 'proxy', 'tun', 'both']

function sourceChecks() {
  const pkg = manifest('package.json')
  const lock = manifest('package-lock.json').packages['']
  const brand = manifest('brand.config.json')
  const app = manifest('src-tauri/tauri.conf.json')
  const [major, minor] = process.versions.node.split('.').map(Number)
  const checks = {
    'node-version': (major === 20 && minor >= 19) || major > 22 || (major === 22 && minor >= 12),
    'npm-lock': lock.version === pkg.version && ['dependencies', 'devDependencies']
      .every(key => isDeepStrictEqual(pkg[key], lock[key])),
    'release-version': /^version = "([^"]+)"/m.exec(source('src-tauri/Cargo.toml'))?.[1] === pkg.version &&
      source('src-tauri/Cargo.lock').replaceAll('\r\n', '\n')
        .includes('\nname = "' + brand.executableName + '"\nversion = "' + pkg.version + '"\n'),
    'app-identity': brand.appId === app.identifier && brand.executableName === app.mainBinaryName,
    'per-machine': app.bundle.windows.nsis.installMode === 'perMachine',
    'bridge-test': pkg.scripts['tauri:bridge'] === 'vitest run tests/tauri-bridge-runtime.test.ts' &&
      existsSync(join(root, 'tests/tauri-bridge-runtime.test.ts')) &&
      existsSync(join(root, 'src/renderer/src/platform/desktop-api.ts')) &&
      !existsSync(join(root, 'src/renderer/src/platform/generated/desktop-api.ts'))
  }
  return Object.keys(checks).filter(key => !checks[key])
}

// Reuse the packager's file/ZIP/template checks. Also verify each geodata
// digest and the *service* PE machine; the GUI executable is checked in CI.
export function payload(arch, base = root) {
  const read = file => readFileSync(join(base, 'resources', file))
  const lock = JSON.parse(read('mihomo-resolved.json'))
  const kernel = lock.assets.filter(a => a.platform === 'win32' && a.arch === arch)
  const geo = JSON.parse(read('geodata/resolved-assets.json')).assets
  const baseline = JSON.parse(read('mihomo-assets.json'))
  const expected = baseline.geodata.map(a => a.outputFilename ?? a.filename).sort()
  if (!arches.includes(arch) || kernel.length !== 1 || !expected.length ||
      !isDeepStrictEqual(expected, lock.geodata.map(a => a.outputFilename ?? a.filename).sort()) ||
      !isDeepStrictEqual(expected, geo.map(a => a.outputFilename).sort()) ||
      [kernel[0].filename, ...expected].some(name => !/^[\w.-]+$/.test(name) || /^\.{1,2}$/.test(name))) {
    throw new Error('asset-list')
  }
  const map = bundleResources(arch, { base, manifest: lock })
  const service = JSON.parse(read('tun-service/' + arch + '/service-template.json'))
  if (service.archiveInnerName !== kernel[0].innerName) throw new Error('service-template')
  const bundled = Object.values(map).filter(x => x.startsWith('resources/geodata/') &&
    x !== 'resources/geodata/resolved-assets.json').map(x => x.slice('resources/geodata/'.length)).sort()
  if (!isDeepStrictEqual(expected, bundled)) throw new Error('stale-geodata')
  const hashes = expected.map(name => {
    const asset = geo.find(a => a.outputFilename === name)
    const bytes = read('geodata/' + name)
    if (!bytes.length || bytes.length !== asset.size || sha256(bytes) !== asset.sha256) throw new Error('geodata')
    return [name, asset.sha256]
  })
  const exe = read('tun-service/' + arch + '/tun-service.exe')
  const pe = exe.readUInt32LE(0x3c)
  if (exe.readUInt16LE(0) !== 0x5a4d || pe < 64 || exe.readUInt32LE(pe) !== 0x4550 ||
      exe.readUInt16LE(pe + 4) !== (arch === 'x64' ? 0x8664 : 0xaa64)) throw new Error('service-machine')
  return { kernel: kernel[0].sha256, geodata: sha256(JSON.stringify(hashes)), service: sha256(exe) }
}

// Only for settled, running sessions on a clean VM: no pre-existing proxy
// or adapter. These are consistency checks, never proof of packet delivery.
export function mismatch(arch, mode, report, disk) {
  const problems = []
  const check = (ok, label) => { if (!ok) problems.push(label) }
  const proxy = mode === 'proxy' || mode === 'both'
  const tun = mode === 'tun' || mode === 'both'
  const { kernel, systemProxy, tun: tunnel } = report.runtime
  const { systemProxyRegistry: registry, coreService, tunAdapterPresent, ports } = report.host
  check(report.schemaVersion === 1 && report.app.platform === 'win32' && report.app.arch === arch &&
    report.app.version === manifest('package.json').version, 'build')
  check(Array.isArray(report.collectionWarnings) && !report.collectionWarnings.length &&
    report.logWriteFailure == null, 'incomplete-diagnostics')
  check(systemProxy.desired === proxy && tunnel.desired === tun, 'desired')
  check(disk.systemProxyDesired === proxy && disk.tunDesired === tun, 'persisted')
  check(kernel.phase === 'running' && Number.isInteger(kernel.pid) && kernel.pid > 0, 'kernel')
  check(systemProxy.phase === (proxy ? 'enabled' : 'disabled'), 'proxy-phase')
  check(tunnel.phase === (tun ? 'active' : 'configured'), 'tun-phase')
  check(coreService === 'running' && tunAdapterPresent === tun, 'service-or-adapter')
  check(registry.enabled === proxy && registry.target === (proxy ? 'loopback' : 'none') &&
    registry.port === systemProxy.port && (proxy || registry.port === null), 'registry')
  if (proxy) {
    const mixed = ports.filter(p => p.label === 'mixed')
    check(mixed.length === 1 && Number.isInteger(systemProxy.port) &&
      systemProxy.port > 0 && systemProxy.port <= 65535 && mixed[0].port === systemProxy.port &&
      mixed[0].ownedByKernel === true && isDeepStrictEqual(mixed[0].ownerPids, [kernel.pid]), 'mixed-owner')
  }
  return problems
}

function snapshot(path) {
  const stat = statSync(path)
  if (!stat.isFile() || stat.size > 1024 * 1024) throw new Error('invalid snapshot')
  return JSON.parse(readFileSync(path, 'utf8').replace(/^\uFEFF/, ''))
}

function main(args) {
  const [command, arch, mode, report, disk] = args
  let stage = 'usage: source | payload <x64|arm64> | state <x64|arm64> <off|proxy|tun|both> <report.json> <app-settings.json>'
  try {
    if (command === 'source' && args.length === 1) {
      stage = 'missing or invalid repository metadata'
      return { scope: 'source', issues: sourceChecks() }
    }
    if (command === 'payload' && args.length === 2 && arches.includes(arch)) {
      const missing = ['mihomo-resolved.json', 'SOURCE_CODE.resolved.md', 'geodata/resolved-assets.json',
        'tun-service/' + arch + '/tun-service.exe'].filter(path => !existsSync(join(root, 'resources', path)))
      if (missing.length) return { blocked: 'missing resources', missing }
      stage = 'inconsistent or incomplete resources; verify kernel, geodata and service architecture'
      return { scope: 'payload', arch, ...payload(arch), issues: [] }
    }
    if (command === 'state' && args.length === 5 && arches.includes(arch) && modes.includes(mode)) {
      stage = 'readable diagnostic JSON required'
      const diagnostic = snapshot(report)
      stage = 'readable settings JSON required'
      const settings = snapshot(disk)
      stage = 'invalid snapshot structure'
      return { scope: 'state', issues: mismatch(arch, mode, diagnostic, settings) }
    }
  } catch {
    // Never echo a profile path, parser exception or untrusted JSON.
  }
  return { blocked: stage }
}

if (process.argv[1] && pathToFileURL(process.argv[1]).href === import.meta.url) {
  const result = main(process.argv.slice(2))
  console.log(JSON.stringify(result))
  process.exitCode = result.blocked ? 2 : result.issues.length ? 1 : 0
}
