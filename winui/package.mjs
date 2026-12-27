// Bundle the published .NET app as the main NSIS executable. No renderer build
// or Rust GUI executable is involved, and the regular Tauri target stays intact.
import { execFileSync } from 'node:child_process'
import { createHash } from 'node:crypto'
import { copyFileSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs'
import { dirname, join, sep } from 'node:path'
import process from 'node:process'
import { bundleResources, root, RUST_TARGETS } from '../scripts/tauri-package.mjs'

const arch = process.argv[2]
if (!Object.hasOwn(RUST_TARGETS, arch)) throw new Error('Usage: node winui/package.mjs x64|arm64')
const target = RUST_TARGETS[arch]
const brand = JSON.parse(readFileSync(join(root, 'brand.config.json'), 'utf8'))
const config = JSON.parse(readFileSync(join(root, 'src-tauri/tauri.conf.json'), 'utf8'))
if (config.mainBinaryName !== brand.executableName || config.productName !== brand.productName) {
  throw new Error('The installer identity differs from brand.config.json')
}
const exe = brand.executableName + '.exe'
const publish = join(root, 'out/winui', arch)
const output = join(root, 'out/winui-setup', arch)
for (const name of [exe, 'desktop_core.dll']) {
  const info = statSync(join(publish, name))
  if (!info.isFile() || !info.size) throw new Error('Missing WinUI binary: ' + name)
}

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

// The config uses JSON merge patch. Remove the base tray glob since these
// icons are already in the publish tree. Keep all NSIS hooks and install mode.
const resources = { '../resources/tray/*.png': null }
for (const relative of readdirSync(publish, { recursive: true }).sort()) {
  const absolute = join(publish, relative)
  if (relative.toLowerCase() !== exe.toLowerCase() && statSync(absolute).isFile()) {
    resources[absolute] = relative.split(sep).join('/')
  }
}
const staging = mkdtempSync(join(root, 'out/winui-nsis-'))
try {
  const release = join(staging, target, 'release')
  mkdirSync(release, { recursive: true })
  copyFileSync(join(publish, exe), join(release, exe))
  const overlay = join(staging, 'bundle.json')
  writeFileSync(overlay, JSON.stringify({
    bundle: { resources, windows: { webviewInstallMode: { type: 'skip', silent: null } } }
  }))
  execFileSync(process.execPath, [
    join(root, 'node_modules/@tauri-apps/cli/tauri.js'), 'bundle', '--no-binary-patching',
    '--bundles', 'nsis', '--target', target, '--config', overlay, '--ci'
  ], { cwd: root, env: { ...process.env, CARGO_TARGET_DIR: staging }, stdio: 'inherit' })

  const directory = join(release, 'bundle/nsis')
  const installers = readdirSync(directory).filter(name => name.endsWith('-setup.exe'))
  if (installers.length !== 1) throw new Error('Expected one NSIS installer in ' + directory)
  const [name] = installers
  mkdirSync(output, { recursive: true })
  const file = join(output, name)
  copyFileSync(join(directory, name), file)
  const digest = createHash('sha256').update(readFileSync(file)).digest('hex')
  writeFileSync(file + '.sha256', digest + '  ' + name + '\n')
  console.log('Built WinUI installer: ' + file + ' sha256=' + digest)
} finally {
  rmSync(staging, { recursive: true, force: true })
}
