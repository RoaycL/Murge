import { execFileSync } from 'node:child_process'
import { createHash } from 'node:crypto'
import { copyFileSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs'
import { dirname, join, sep } from 'node:path'
import process from 'node:process'
import { bundleResources, checkMachine, root, RUST_TARGETS } from '../scripts/windows-resources.mjs'

const arch = process.argv[2]
const release = process.argv[3] === '--release'
if (!Object.hasOwn(RUST_TARGETS, arch) || process.argv.length !== (release ? 4 : 3)) {
  throw new Error('Usage: node winui/package.mjs x64|arm64 [--release]')
}
if (release && process.platform !== 'win32') throw new Error('Release signing requires Windows and the Windows SDK')
if (release && (!process.env.MURGE_WINDOWS_PFX || !process.env.MURGE_WINDOWS_PASSWORD)) {
  throw new Error('Release signing requires MURGE_WINDOWS_PFX and MURGE_WINDOWS_PASSWORD')
}
const brand = JSON.parse(readFileSync(join(root, 'brand.config.json'), 'utf8'))
const { version } = JSON.parse(readFileSync(join(root, 'package.json'), 'utf8'))
const cargoVersion = readFileSync(join(root, 'desktop-core/Cargo.toml'), 'utf8').match(/^version = "([^"]+)"/m)?.[1]
if (version !== cargoVersion) throw new Error('Desktop and installer versions must match')
const exe = brand.executableName + '.exe'
const publish = join(root, 'out/winui', arch)
const output = join(root, 'out/winui-setup', arch)
// Give the unpackaged app the same side-by-side resources as an installation.
const payload = bundleResources(arch)
const tray = join(root, 'resources/tray')
const icons = readdirSync(tray).filter(name => name.endsWith('.png'))
if (!icons.length) throw new Error('Missing tray icons')
for (const name of icons) payload[join(tray, name)] = 'resources/tray/' + name
for (const [source, destination] of Object.entries(payload)) {
  const file = join(publish, destination)
  mkdirSync(dirname(file), { recursive: true })
  copyFileSync(source, file)
}

for (const name of [exe, 'desktop_core.dll', 'resources/tun-service/tun-service.exe']) {
  checkMachine(readFileSync(join(publish, name)), arch, name)
}

// Write the inverse file list for the uninstaller. Never recursively delete
// a directory that may contain user files from another installation.
function escapePath(value) {
  if (!value || /["\r\n]/.test(value)) throw new Error('Invalid NSIS literal: ' + value)
  return value.replaceAll('$', () => '$$')
}
const literal = value => '"' + escapePath(value) + '"'
const name = brand.productName + '_' + version + '_' + arch + '-setup.exe'
const file = join(output, name)
const header = []
for (const [key, value] of Object.entries({
  PRODUCTNAME: brand.productName, MAINBINARYNAME: brand.executableName, BUNDLEID: brand.appId,
  PUBLISHER: brand.companyName, APPVERSION: version, SETUP: file,
  ICONFILE: join(root, 'resources/icon.ico'), HOOKS: join(root, 'desktop-core/nsis/hooks.nsh')
})) header.push('!define ' + key + ' ' + literal(value))
const remove = []
const dirs = []
let lastDir
header.push('!macro InstallFiles')
for (const relative of readdirSync(publish, { recursive: true }).sort()) {
  const absolute = join(publish, relative)
  const path = relative.split(sep).join('\\')
  if (statSync(absolute).isDirectory()) {
    dirs.push(path)
    continue
  }
  if (/\.(pfx|p12|key)$/i.test(path)) throw new Error('Private key file in installer payload: ' + path)
  const dir = path.slice(0, path.lastIndexOf('\\') + 1)
  if (dir !== lastDir) {
    header.push('SetOutPath "$INSTDIR' + (dir ? '\\' + escapePath(dir.slice(0, -1)) : '') + '"')
    lastDir = dir
  }
  header.push('File ' + literal(absolute))
  remove.push('Delete "$INSTDIR\\' + escapePath(path) + '"')
}
header.push('!macroend', '!macro UninstallFiles', ...remove)
for (const path of dirs.reverse()) header.push('RMDir "$INSTDIR\\' + escapePath(path) + '"')
header.push('!macroend', '')
const staging = mkdtempSync(join(root, 'out/winui-nsis-'))
try {
  const manifest = join(staging, 'payload.nsh')
  writeFileSync(manifest, header.join('\n'))
  rmSync(output, { recursive: true, force: true })
  mkdirSync(output, { recursive: true })
  const compiler = process.env.MAKENSIS || (process.platform === 'win32'
    ? join(process.env['ProgramFiles(x86)'], 'NSIS/makensis.exe') : 'makensis')
  if (process.platform === 'win32') {
    execFileSync('pwsh', [
      '-NoProfile', '-NonInteractive', '-File', join(root, 'winui/sign-package.ps1'),
      '-Payload', publish, '-Compiler', compiler, '-Manifest', manifest, '-Setup', file,
      ...(release ? ['-Release'] : [])
    ], { stdio: 'inherit' })
  } else {
    execFileSync(compiler, ['-V2', '-DPAYLOAD=' + manifest, join(root, 'winui/installer.nsi')], { stdio: 'inherit' })
  }
  const digest = createHash('sha256').update(readFileSync(file)).digest('hex')
  writeFileSync(file + '.sha256', digest + '  ' + name + '\n')
  console.log('Built WinUI installer: ' + file + ' sha256=' + digest)
} catch (error) {
  rmSync(output, { recursive: true, force: true })
  throw error
} finally {
  rmSync(staging, { recursive: true, force: true })
}
