import { readFileSync } from 'node:fs'
import { describe, expect, it, vi } from 'vitest'
import { classifyChanges, isDocsPath, onlyVersionChanged, release, releaseState } from '../scripts/ci-gate.mjs'

const read = (path: string) => readFileSync(new URL(`../${path}`, import.meta.url), 'utf8')

const bumpJson = (text: string, from: string, to: string) => text.split(`"version": "${from}"`).join(`"version": "${to}"`)

describe('CI gate: version-only changes', () => {
  const pkg = JSON.stringify({ name: 'app', version: '1.0.0', dependencies: { vue: '^3.5.0' } }, null, 2)
  const lock = JSON.stringify(
    {
      name: 'app',
      version: '1.0.0',
      lockfileVersion: 3,
      packages: { '': { name: 'app', version: '1.0.0' }, 'node_modules/vue': { version: '3.5.0' } }
    },
    null,
    2
  )
  const toml = '[package]\nname = "murge"\nversion = "1.0.0"\n\n[dependencies]\nserde = { version = "1" }\n'
  const cargoLock =
    'version = 4\n\n[[package]]\nname = "murge"\nversion = "1.0.0"\ndependencies = [\n "serde",\n]\n\n' +
    '[[package]]\nname = "serde"\nversion = "1.0.1"\nchecksum = "aa"\n'

  it('accepts a bump of the app version in every version file', () => {
    expect(onlyVersionChanged('package.json', pkg, bumpJson(pkg, '1.0.0', '1.0.1-beta.1'))).toBe(true)
    expect(onlyVersionChanged('package-lock.json', lock, bumpJson(lock, '1.0.0', '1.0.1-beta.1'))).toBe(true)
    expect(onlyVersionChanged('desktop-core/Cargo.toml', toml, toml.replace('version = "1.0.0"', 'version = "1.0.1"'))).toBe(true)
    expect(
      onlyVersionChanged('desktop-core/Cargo.lock', cargoLock, cargoLock.replace('version = "1.0.0"', 'version = "1.0.1"'), 'murge')
    ).toBe(true)
  })

  it('rejects dependency changes hidden next to the bump', () => {
    expect(onlyVersionChanged('package.json', pkg, pkg.replace('^3.5.0', '^3.6.0'))).toBe(false)
    expect(onlyVersionChanged('package-lock.json', lock, lock.replace('"3.5.0"', '"3.6.0"'))).toBe(false)
    expect(onlyVersionChanged('desktop-core/Cargo.toml', toml, toml.replace('{ version = "1" }', '{ version = "2" }'))).toBe(false)
    expect(onlyVersionChanged('desktop-core/Cargo.lock', cargoLock, cargoLock.replace('1.0.1', '1.0.2'), 'murge')).toBe(false)
    expect(onlyVersionChanged('desktop-core/Cargo.lock', cargoLock, cargoLock.replace('1.0.0', '1.0.1'), null)).toBe(false)
    expect(onlyVersionChanged('package.json', pkg, '{ broken')).toBe(false)
  })

  it('treats docs as untested and everything else as code', () => {
    expect(isDocsPath('docs/release-notes-template.md')).toBe(true)
    expect(isDocsPath('docs/screenshots/a.png')).toBe(true)
    expect(isDocsPath('README.md')).toBe(true)
    expect(isDocsPath('docs/schemas/brand.schema.json')).toBe(false)
    expect(isDocsPath('resources/THIRD_PARTY_NOTICES.md')).toBe(false)
    expect(isDocsPath('winui/Desktop/App.xaml')).toBe(false)
  })

  it('classifies a release bump as version-only and a code change as code', () => {
    const bump = [
      { path: 'package.json', status: 'M', before: pkg, after: bumpJson(pkg, '1.0.0', '1.0.1') },
      { path: 'docs/release-notes-template.md', status: 'M' }
    ]
    expect(classifyChanges(bump, 'murge').versionOnly).toBe(true)
    expect(classifyChanges([...bump, { path: 'src/main/index.ts', status: 'M' }], 'murge')).toEqual({
      versionOnly: false,
      reason: 'src/main/index.ts changed'
    })
    expect(classifyChanges([{ path: 'package.json', status: 'A', after: pkg }], 'murge').versionOnly).toBe(false)
  })

  it('accepts the real repository version files as bumpable', () => {
    for (const path of ['package.json', 'package-lock.json']) {
      const text = read(path)
      // Bump only the app's own version fields: a dependency can share the
      // app version (package-lock has packages at 1.0.0 since the 1.0.0 bump).
      const json = JSON.parse(text)
      json.version = '99.0.0'
      if (json.packages?.['']) json.packages[''].version = '99.0.0'
      expect(onlyVersionChanged(path, text, JSON.stringify(json, null, 2) + '\n')).toBe(true)
    }
    const cargo = read('desktop-core/Cargo.toml')
    const version = /^version = "([^"]+)"/m.exec(cargo)![1]
    expect(onlyVersionChanged('desktop-core/Cargo.toml', cargo, cargo.replace(`version = "${version}"`, 'version = "99.0.0"'))).toBe(true)
    const cargoLockText = read('desktop-core/Cargo.lock')
    const bumped = cargoLockText.replace(`name = "murge"\nversion = "${version}"`, 'name = "murge"\nversion = "99.0.0"')
    expect(bumped).not.toBe(cargoLockText)
    expect(onlyVersionChanged('desktop-core/Cargo.lock', cargoLockText, bumped, 'murge')).toBe(true)
  })
})

describe('CI gate: release reuse', () => {
  const run = (status: string, conclusion: string | null) => ({ status, conclusion })
  it('blocks a tag on missing or stalled CI but permits a manual dry run', async () => {
    const sha = '1'.repeat(40)
    vi.stubEnv('GITHUB_SHA', sha)
    vi.stubEnv('GITHUB_EVENT_NAME', 'push')
    vi.useFakeTimers()
    vi.stubGlobal('fetch', async (url: string) => {
      expect(url).toContain(`head_sha=${sha}`)
      return Response.json({ workflow_runs: url.includes('winui-build') ? [] : [run('in_progress', null)] })
    })
    try {
      const refused = expect(release()).rejects.toThrow(/ci.yml=pending, winui-build.yml=missing/)
      await vi.advanceTimersByTimeAsync(600_000)
      await refused
      vi.stubEnv('GITHUB_EVENT_NAME', 'workflow_dispatch')
      expect(await release()).toBe(false)
    } finally {
      vi.unstubAllEnvs()
      vi.unstubAllGlobals()
      vi.useRealTimers()
    }
  })
  it('reuses a pass, refuses a failure and otherwise waits or tests again', () => {
    expect(releaseState([run('completed', 'failure'), run('completed', 'success')])).toBe('passed')
    expect(releaseState([run('completed', 'failure')])).toBe('failed')
    expect(releaseState([run('completed', 'failure'), run('in_progress', null)])).toBe('pending')
    expect(releaseState([run('completed', 'cancelled')])).toBe('missing')
    expect(releaseState([])).toBe('missing')
  })
})
