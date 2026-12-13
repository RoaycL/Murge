import assert from 'node:assert/strict'
import { spawnSync } from 'node:child_process'
import { createHash } from 'node:crypto'
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import test from 'node:test'
import { fileURLToPath } from 'node:url'
import { mismatch, payload } from './check.mjs'

const version = JSON.parse(readFileSync(new URL('../../package.json', import.meta.url))).version
const cli = fileURLToPath(new URL('./check.mjs', import.meta.url))
const run = (...args) => spawnSync(process.execPath, [cli, ...args], { encoding: 'utf8' })

function fixture(t) {
  const base = mkdtempSync(join(tmpdir(), 'acceptance-'))
  t.after(() => rmSync(base, { recursive: true, force: true }))
  return { base, put(file, value) {
    const path = join(base, file)
    mkdirSync(join(path, '..'), { recursive: true })
    writeFileSync(path, Buffer.isBuffer(value) ? value : JSON.stringify(value))
    return path
  } }
}

function pair(proxy = true, tun = false) {
  const port = proxy ? 7890 : null
  return [{
    schemaVersion: 1, app: { version, platform: 'win32', arch: 'x64' }, collectionWarnings: [],
    runtime: { kernel: { phase: 'running', pid: 42 },
      systemProxy: { desired: proxy, phase: proxy ? 'enabled' : 'disabled', port },
      tun: { desired: tun, phase: tun ? 'active' : 'configured' } },
    host: { coreService: 'running', tunAdapterPresent: tun,
      systemProxyRegistry: { enabled: proxy, target: proxy ? 'loopback' : 'none', port },
      ports: [{ label: 'mixed', port: 7890, ownedByKernel: true, ownerPids: [42] }] }
  }, { systemProxyDesired: proxy, tunDesired: tun }]
}

test('clean VM fixtures cover all four settled modes; no intent is inferred from the UI', () => {
  for (const [mode, proxy, tun] of [['off', false, false], ['proxy', true, false],
                                   ['tun', false, true], ['both', true, true]]) {
    assert.deepEqual(mismatch('x64', mode, ...pair(proxy, tun)), [])
  }
})

test('lost settings write and failed restore cannot appear consistent', () => {
  const [report, disk] = pair()
  disk.systemProxyDesired = false
  assert.deepEqual(mismatch('x64', 'proxy', report, disk), ['persisted'])
  report.runtime.systemProxy.desired = false
  report.runtime.systemProxy.phase = 'restore-failed'
  assert.deepEqual(mismatch('x64', 'off', report, disk), ['proxy-phase', 'registry'])
})

test('an unrelated listener, an unknown adapter or a stale desired flag blocks acceptance', () => {
  const [report, disk] = pair(true, true)
  report.host.ports[0].ownerPids = [7]
  report.host.tunAdapterPresent = null
  report.runtime.tun.desired = false
  assert.deepEqual(mismatch('x64', 'both', report, disk), ['desired', 'service-or-adapter', 'mixed-owner'])
})

test('CLI rejects incomplete evidence without printing secrets or paths', t => {
  const { put } = fixture(t)
  const [report, disk] = pair()
  const settings = put('private-settings', { ...disk, profileEditor: 'private-value' })
  const check = name => run('state', 'x64', 'proxy', name, settings)
  assert.equal(check(put('private-report', report)).status, 0)
  report.collectionWarnings = ['log-write-failed']
  const warning = check(put('private-report', report))
  const invalid = check(put('private-report', Buffer.from('private-value')))
  assert.equal(warning.status, 1)
  assert.equal(invalid.status, 2)
  for (const result of [warning, invalid]) assert.doesNotMatch(result.stdout + result.stderr, /private/)
})

test('real package mapping plus offline gate detects wrong service CPU and changed geodata', t => {
  const { base, put } = fixture(t)
  const byte = Buffer.from('x')
  const sha256 = createHash('sha256').update(byte).digest('hex')
  const kernel = { platform: 'win32', arch: 'x64', filename: 'test.zip', sha256, innerName: 'fake.exe' }
  const lock = { assets: [kernel], geodata: [{ filename: 'example.dat' }] }
  put('brand.config.json', { executableName: 'app' })
  put('LICENSE', byte)
  for (const name of ['bin/x64/test.zip', 'geodata/example.dat', 'startup/register-task.ps1',
      'defaults/config.yaml', 'THIRD_PARTY_NOTICES.md', 'SOURCE_CODE.resolved.md', 'licenses/test.txt']) {
    put('resources/' + name, byte)
  }
  for (const name of ['assets', 'resolved']) put('resources/mihomo-' + name + '.json', lock)
  put('resources/geodata/resolved-assets.json', { assets: [{ outputFilename: 'example.dat', size: 1, sha256 }] })
  put('resources/tun-service/x64/service-template.json', { clientExecutableName: 'app',
    archiveFilename: kernel.filename, archiveSha256: sha256, archiveInnerName: kernel.innerName })
  const header = Buffer.alloc(70)
  header.write('MZ')
  header.writeUInt32LE(64, 0x3c)
  header.write('PE', 64)
  const service = 'resources/tun-service/x64/tun-service.exe'
  header.writeUInt16LE(0xaa64, 68)
  put(service, header)
  assert.throws(() => payload('x64', base), /service-machine/)
  header.writeUInt16LE(0x8664, 68)
  put(service, header)
  assert.equal(payload('x64', base).kernel, sha256)
  put('resources/geodata/example.dat', Buffer.from('y'))
  assert.throws(() => payload('x64', base), /geodata/)
})
