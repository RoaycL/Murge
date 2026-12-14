import { readFile } from 'node:fs/promises'
import { IPC } from '@shared/ipc'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { detectShell } from '../src/renderer/src/platform/desktop-contract'
import { createDesktopApi } from '../src/renderer/src/platform/desktop-api'

const { invoke, listen } = vi.hoisted(() => ({
  invoke: vi.fn().mockResolvedValue(null),
  listen: vi.fn().mockResolvedValue(() => {})
}))
vi.mock('@tauri-apps/api/core', () => ({ invoke }))
vi.mock('@tauri-apps/api/event', () => ({ listen }))

describe('Tauri bridge runtime behavior', () => {
  beforeEach(() => vi.clearAllMocks())

  it('recognizes the first Tauri launch before the desktop bridge is installed', () => {
    expect(detectShell({ __TAURI_INTERNALS__: {} })).toEqual({ kind: 'tauri', hasDesktopBridge: false })
    expect(detectShell({ __TAURI_INTERNALS__: {}, desktop: {} })).toEqual({ kind: 'tauri', hasDesktopBridge: true })
    expect(detectShell({ desktop: {} })).toEqual({ kind: 'electron', hasDesktopBridge: true })
    expect(detectShell({})).toEqual({ kind: 'browser', hasDesktopBridge: false })
    expect(detectShell({ desktop: null })).toEqual({ kind: 'browser', hasDesktopBridge: false })
  })

  it('sends the user-selected backup password, WebDAV credentials and restore token unchanged', async () => {
    const api = createDesktopApi()
    const password = 'chosen-backup-password-秘密'
    const target = { url: 'https://example.com/archive.murge-backup', username: 'alice', password: 'webdav-secret' }
    await api.backup.create(password)
    await api.backup.webdavUpload(target, password)
    await api.backup.webdavPreview(target, password)
    await api.backup.restore('preview-token-123')
    expect(invoke.mock.calls).toEqual([
      ['desktop_ipc', { channel: 'backup:create', payload: [password] }],
      ['desktop_ipc', { channel: 'backup:webdav-upload', payload: [target, password] }],
      ['desktop_ipc', { channel: 'backup:webdav-preview', payload: [target, password] }],
      ['desktop_ipc', { channel: 'backup:restore', payload: ['preview-token-123'] }]
    ])
  })

  it('saves the WebDAV form with separate secrets and uses null for saved credentials', async () => {
    const api = createDesktopApi()
    const form = { address: 'https://dav.example.com/dav', filePath: 'App/app.murge-backup', url: 'https://dav.example.com/dav/App/app.murge-backup', username: 'alice', autoEnabled: true, intervalHours: 24 }
    const secrets = { password: 'webdav-secret', passphrase: null }
    const target = { url: form.url, username: 'alice', password: null }
    await api.backup.webdavSettings()
    await api.backup.webdavSave(form, secrets)
    await api.backup.webdavUpload(target, null)
    await api.backup.webdavForget()
    expect(invoke.mock.calls).toEqual([
      ['desktop_ipc', { channel: 'backup:webdav-settings', payload: [] }],
      ['desktop_ipc', { channel: 'backup:webdav-save', payload: [form, secrets] }],
      ['desktop_ipc', { channel: 'backup:webdav-upload', payload: [target, null] }],
      ['desktop_ipc', { channel: 'backup:webdav-forget', payload: [] }]
    ])
  })

  it('dispatches every channel once with positional arguments or an event listener', async () => {
    for (const [namespace, methods] of Object.entries(createDesktopApi())) {
      for (const [name, method] of Object.entries(methods)) {
        if (name.startsWith('on')) {
          const stop = (method as (listener: () => void) => () => void)(vi.fn())
          stop()
          continue
        }
        const callable = method as (...args: unknown[]) => Promise<unknown>
        const args = Array.from({ length: callable.length }, (_, index) => ({ namespace, name, index }))
        await callable(...args)
        expect(invoke.mock.lastCall?.[0]).toBe('desktop_ipc')
        expect(invoke.mock.lastCall?.[1].payload, `${namespace}.${name}`).toEqual(args)
      }
    }
    const channels = Object.values(IPC)
    expect(new Set(channels).size).toBe(173)
    expect(invoke).toHaveBeenCalledTimes(162)
    expect(listen).toHaveBeenCalledTimes(11)
    expect(invoke.mock.calls.map(([, { channel }]) => channel).sort())
      .toEqual(channels.filter((c) => !c.endsWith('-event')).sort())
    expect(listen.mock.calls.map(([channel]) => channel).sort())
      .toEqual(channels.filter((c) => c.endsWith('-event')).sort())
  })

  it('preserves explicit nulls, native error codes and unknown failures', async () => {
    const api = createDesktopApi()
    await api.mitm.setHostnames(['example.com'])
    expect(invoke).toHaveBeenCalledWith('desktop_ipc', {
      channel: 'mitm:set-hostnames', payload: [['example.com'], null]
    })
    invoke.mockRejectedValueOnce('PROTOCOL_ERROR:INVALID_ARGUMENT::bad port')
    await expect(api.app.getInfo()).rejects.toMatchObject({ code: 'INVALID_ARGUMENT', message: 'bad port' })
    const failure = new Error('unavailable')
    invoke.mockRejectedValueOnce(failure)
    await expect(api.app.getInfo()).rejects.toBe(failure)
  })

  it.each([true, false])('disposes a listener exactly once (early: %s) and ignores late events', async (early) => {
    const stop = vi.fn()
    const callback = vi.fn()
    listen.mockResolvedValueOnce(stop)
    const dispose = createDesktopApi().app.onNavigate(callback)
    const receive = listen.mock.lastCall![1]
    if (!early) {
      await Promise.resolve()
      receive({ payload: '/home' })
      expect(callback).toHaveBeenCalledWith('/home')
    }
    dispose()
    dispose()
    receive({ payload: '/stale' })
    await new Promise<void>((resolve) => setImmediate(resolve))
    expect(callback).not.toHaveBeenCalledWith('/stale')
    expect(stop).toHaveBeenCalledTimes(1)
  })

  it('reports asynchronous registration and teardown failures without exposing payloads', async () => {
    const log = vi.spyOn(console, 'error').mockImplementation(() => {})
    try {
      const failure = new Error('private data')
      listen.mockRejectedValueOnce(failure).mockResolvedValueOnce(vi.fn().mockRejectedValue(failure))
      const api = createDesktopApi()
      api.app.onNavigate(vi.fn())()
      api.app.onNavigate(vi.fn())()
      await new Promise<void>((resolve) => setImmediate(resolve))
      expect(log.mock.calls).toEqual([
        ['[desktop] failed to subscribe to app:navigate-event'],
        ['[desktop] failed to unsubscribe from app:navigate-event']
      ])
    } finally {
      log.mockRestore()
    }
  })

  it('installs the bridge before Vue mounts in the Tauri shell', async () => {
    const main = await readFile(new URL('../src/renderer/src/main.ts', import.meta.url), 'utf8')
    expect(main).toContain('detectShell()')
    expect(main).toMatch(
      /if \(shell\.kind === 'tauri'\)[\s\S]*window\.desktop = createDesktopApi\(\)[\s\S]*mount\('#app'\)/
    )
  })
})
