import assert from 'node:assert/strict'
import { spawnSync } from 'node:child_process'
import { describe, it } from 'node:test'
import { fileURLToPath } from 'node:url'
import { installerName, selectInstallers } from '../scripts/release-assets.mjs'

describe('native release assets', () => {
  it('uses the NSIS name expected by installed clients', () => {
    assert.equal(installerName('App', '1.2.3', 'x64'), 'App_1.2.3_x64-setup.exe')
    assert.equal(installerName('App', '1.2.3-beta.1', 'arm64'), 'App_1.2.3-beta.1_arm64-setup.exe')
  })

  it('requires one matching installer per architecture and no stale installer', () => {
    const both = ['App_1.2.3_x64-setup.exe', 'App_1.2.3_arm64-setup.exe', 'notes.md']
    assert.deepEqual(selectInstallers(both, 'App', '1.2.3'), { x64: both[0], arm64: both[1] })
    assert.throws(() => selectInstallers([both[0]], 'App', '1.2.3'), /missing installer App_1.2.3_arm64/)
    assert.throws(() => selectInstallers(both, 'App', '1.2.4'), /missing installer/)
    assert.throws(() => selectInstallers([...both, 'App_1.2.2_x64-setup.exe'], 'App', '1.2.3'), /unexpected installers/)
  })

  it('refuses user-supplied public-key overrides before signing or publishing', () => {
    for (const name of ['release-assets', 'updater-manifest']) {
      const script = fileURLToPath(new URL(`../scripts/${name}.mjs`, import.meta.url))
      const result = spawnSync(process.execPath, [script, '--pubkey', 'foreign'], { env: {}, encoding: 'utf8' })
      assert.equal(result.status, 1)
      assert.match(result.stderr, /Unknown option.*pubkey/)
    }
  })
})
