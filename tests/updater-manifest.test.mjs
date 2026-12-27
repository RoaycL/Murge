import { createHash, generateKeyPairSync, randomBytes, sign } from 'node:crypto'
import assert from 'node:assert/strict'
import { describe, it } from 'node:test'
import { buildManifest, checkFeed, parseSignature, pinnedPublicKey, verifyMinisign } from '../scripts/updater-manifest.mjs'

function makeKey() {
  const { publicKey, privateKey } = generateKeyPairSync('ed25519')
  const raw = Buffer.from(publicKey.export({ format: 'jwk' }).x, 'base64url')
  const keyId = randomBytes(8)
  const pub = `untrusted comment: minisign public key\n${Buffer.concat([Buffer.from('Ed'), keyId, raw]).toString('base64')}\n`
  return {
    publicKey: Buffer.from(pub).toString('base64'),
    signFile: (data, trustedComment, prehashed = true) => {
      const fileSignature = sign(null, prehashed ? createHash('blake2b512').update(data).digest() : data, privateKey)
      const globalSignature = sign(null, Buffer.concat([fileSignature, Buffer.from(trustedComment)]), privateKey)
      const text = [
        'untrusted comment: signature from test key',
        Buffer.concat([Buffer.from(prehashed ? 'ED' : 'Ed'), keyId, fileSignature]).toString('base64'),
        `trusted comment: ${trustedComment}`,
        globalSignature.toString('base64'),
        ''
      ].join('\n')
      return Buffer.from(text).toString('base64')
    }
  }
}

const data = Buffer.from('MZ installer bytes')
const fileName = 'App_1.0.0_x64-setup.exe'

function manifestFor(signature, publicKey, installerData = data) {
  return buildManifest({
    version: '1.0.0',
    notes: 'notes',
    pubDate: '2026-10-21T00:00:00.000Z',
    repositoryUrl: 'https://github.com/owner/repo',
    publicKey,
    installers: { x64: { fileName, data: installerData, signature } }
  })
}

describe('signed updater manifest', () => {
  it('writes the platform entry for a signature bound to the version and file', () => {
    const key = makeKey()
    const signature = key.signFile(data, `timestamp:1\tfile:${fileName}\tversion:1.0.0`)
    assert.deepEqual(manifestFor(signature, key.publicKey), {
      version: '1.0.0',
      notes: 'notes',
      pub_date: '2026-10-21T00:00:00.000Z',
      platforms: {
        'windows-x86_64': {
          signature,
          url: `https://github.com/owner/repo/releases/download/v1.0.0/${fileName}`
        }
      }
    })
  })

  it('rejects a signature without the signed version', () => {
    const key = makeKey()
    const signature = key.signFile(data, `timestamp:1\tfile:${fileName}`)
    assert.throws(() => manifestFor(signature, key.publicKey), /--app-version/)
  })

  it('rejects a signature bound to another version or file', () => {
    const key = makeKey()
    assert.throws(() => manifestFor(key.signFile(data, `timestamp:1\tfile:${fileName}\tversion:0.9.0`), key.publicKey), /0\.9\.0/)
    assert.throws(() => manifestFor(key.signFile(data, 'timestamp:1\tfile:Other.exe\tversion:1.0.0'), key.publicKey), /Other\.exe/)
  })

  it('rejects tampered data, a forged trusted comment and a foreign key', () => {
    const key = makeKey()
    const signature = key.signFile(data, `timestamp:1\tfile:${fileName}\tversion:1.0.0`)
    assert.throws(() => manifestFor(signature, key.publicKey, Buffer.from('tampered')), /does not verify/)
    const forged = Buffer.from(
      Buffer.from(signature, 'base64').toString('utf8').replace('version:1.0.0', 'version:1.0.1')
    ).toString('base64')
    assert.throws(() => verifyMinisign(data, forged, key.publicKey), /trusted comment/)
    assert.throws(() => manifestFor(signature, makeKey().publicKey), /different key/)
  })

  it('refuses to build without a pinned public key', () => {
    const key = makeKey()
    const signature = key.signFile(data, `timestamp:1\tfile:${fileName}\tversion:1.0.0`)
    assert.throws(() => manifestFor(signature, ''), /public key/)
    assert.equal(parseSignature(signature).prehashed, true)
  })
  it('accepts legacy signed bytes and rejects ambiguous metadata and unrelated release keys', async () => {
    const key = makeKey()
    const fields = `timestamp:1\tfile:${fileName}\tversion:1.0.0`
    const legacy = key.signFile(data, fields, false)
    assert.equal(manifestFor(legacy, key.publicKey).version, '1.0.0')
    for (const duplicate of ['version:0.9.0', 'version:1.0.0', 'file:other.exe']) {
      const malformed = key.signFile(data, `${fields}\t${duplicate}`)
      assert.throws(() => manifestFor(malformed, key.publicKey), /duplicate signature field/)
    }
    const pinned = await pinnedPublicKey()
    assert.throws(() => manifestFor(legacy, pinned), /different key/)
  })

  it('binds the platform and release tag to the signed installer', () => {
    const key = makeKey()
    const signature = key.signFile(data, `timestamp:1\tfile:${fileName}\tversion:1.0.0`)
    const options = {
      version: '1.0.0',
      publicKey: key.publicKey,
      repositoryUrl: 'https://github.com/owner/repo',
      installers: { arm64: { fileName, data, signature } }
    }
    assert.throws(() => buildManifest(options), /architecture/)
    assert.throws(() => buildManifest({ ...options, tag: 'v0.9.0' }), /tag must match/)
  })
})

describe('feed publication', () => {
  it('rejects replacing newer stable or beta manifests and allows same-version retries', () => {
    for (const [current, older] of [
      ['1.1.0', '1.0.9'],
      ['1.1.0', '1.1.0-beta.11'],
      ['1.1.0-beta.10', '1.1.0-beta.2'],
      ['1.1.0-beta.1', '1.0.9']
    ]) {
      assert.throws(() => checkFeed({ version: current }, older), /refusing to downgrade/)
      checkFeed({ version: current }, current)
      checkFeed({ version: older }, current)
    }
  })

  it('fails closed if a feed cannot be compared reliably', () => {
    for (const invalid of [undefined, '', 'bad', '1.0', '1.2.3+build', '1.02.3', '1.2.3-beta.01']) {
      assert.throws(() => checkFeed({ version: invalid }, '1.2.3'), /invalid version/)
      assert.throws(() => checkFeed({ version: '1.2.3' }, invalid), /invalid version/)
    }
  })
})
