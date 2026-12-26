import { nextTick } from 'vue'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { CoreRecoveryResult } from '@shared/ipc'
import type { KernelStatus } from '@shared/runtime'
import { t } from '@shared/i18n'
import { useToast } from '../src/renderer/src/composables/use-toast'
import { useKernelStore } from '../src/renderer/src/stores/kernel'
import { useCoreFailureStore } from '../src/renderer/src/stores/core-failure'
import { deferred } from './helpers/deferred'

const status = (patch: Partial<KernelStatus>): KernelStatus => ({
  phase: 'stopped', pid: null, version: null, controllerUrl: null, startedAt: null, lastError: null, ...patch
})

const result = (service: CoreRecoveryResult['service'], error?: string): CoreRecoveryResult => ({
  service, kernel: status(error ? { phase: 'failed', lastError: error } : { phase: 'running' })
})

describe('core failure notice', () => {
  const coreRecovery = { getInstallFailure: vi.fn(), retry: vi.fn(), repair: vi.fn() }
  const toast = useToast()

  beforeEach(() => {
    setActivePinia(createPinia())
    vi.resetAllMocks()
    coreRecovery.getInstallFailure.mockResolvedValue(null)
    vi.stubGlobal('window', { desktop: { coreRecovery } })
  })

  afterEach(() => {
    for (const item of toast.messages.value) toast.dismiss(item.id)
    vi.unstubAllGlobals()
  })

  async function push(patch: Partial<KernelStatus>): Promise<void> {
    useKernelStore().status = status(patch)
    await nextTick()
  }

  it('stays through background retries and goes away once the core runs', async () => {
    const failure = useCoreFailureStore()
    expect(failure.kind).toBeNull()
    await push({ phase: 'failed', lastError: '核心服务没有运行', repairable: true })
    expect(failure.kind).toBe('start')
    expect(failure.canRepair).toBe(true)
    await push({ phase: 'starting' })
    expect(failure.reason).toBe('核心服务没有运行')
    await push({ phase: 'running' })
    expect(failure.kind).toBeNull()
    expect(failure.canRepair).toBe(false)
  })

  it('offers no repair for a failure that is not the service\'s', async () => {
    const failure = useCoreFailureStore()
    await push({ phase: 'failed', lastError: '端口 7890 已被其他程序占用' })
    expect(failure.kind).toBe('start')
    expect(failure.canRepair).toBe(false)
  })

  it('stays dismissed for the same reason and returns for a new one', async () => {
    const failure = useCoreFailureStore()
    await push({ phase: 'failed', lastError: 'a' })
    failure.dismiss()
    expect(failure.kind).toBeNull()
    await push({ phase: 'starting' })
    await push({ phase: 'failed', lastError: 'a' })
    expect(failure.kind).toBeNull()
    await push({ phase: 'failed', lastError: 'b' })
    expect(failure.kind).toBe('start')
  })

  it('reports an unfinished service update while the core runs and clears it after a repair', async () => {
    coreRecovery.getInstallFailure.mockResolvedValueOnce('start service: access denied')
    coreRecovery.repair.mockResolvedValue(result({ state: 'installed' }))
    const failure = useCoreFailureStore()
    await push({ phase: 'running' })
    await failure.checkInstall()
    expect(failure.kind).toBe('install')
    expect(failure.canRepair).toBe(true)
    await failure.repair()
    expect(failure.kind).toBeNull()
    expect(coreRecovery.getInstallFailure).toHaveBeenCalledTimes(1)
    expect(toast.messages.value).toMatchObject([{ tone: 'success', title: t('coreFailure.repaired') }])
  })

  it('keeps the notice while a repair stops the core and reports both failures independently', async () => {
    const failure = useCoreFailureStore()
    await push({ phase: 'failed', lastError: '核心服务没有运行', repairable: true })
    coreRecovery.repair.mockImplementation(async () => {
      await push({ phase: 'stopped' })
      expect(failure.kind).toBe('start')
      expect(failure.busy).toBe('repair')
      return result({ state: 'failed', message: 'installation error' }, 'start error')
    })
    await failure.repair()
    expect(toast.messages.value).toMatchObject([
      { tone: 'error', title: t('coreFailure.repairFailed'), detail: 'installation error' },
      { tone: 'error', title: t('coreFailure.startFailed'), detail: 'start error' }
    ])
    expect(failure.installFailure).toBe('installation error')
    expect(failure.reason).toBe('start error')
    expect(failure.busy).toBeNull()
    expect(failure.kind).toBe('start')
  })

  it('clears the install warning but keeps the new failure when the repaired core cannot start', async () => {
    const failure = useCoreFailureStore()
    coreRecovery.getInstallFailure.mockResolvedValueOnce('old install error')
    await failure.checkInstall()
    const reply = deferred<CoreRecoveryResult>()
    coreRecovery.repair.mockReturnValueOnce(reply.promise)
    const pending = failure.repair()
    await push({ phase: 'stopped' })
    await push({ phase: 'starting' })
    const message = '端口 7890 已被其他程序占用'
    reply.resolve(result({ state: 'installed' }, message))
    await pending
    expect(failure.installFailure).toBeNull()
    expect(failure.kind).toBe('start')
    expect(failure.reason).toBe(message)
    expect(failure.canRepair).toBe(false)
    expect(toast.messages.value).toMatchObject([{ tone: 'error', title: t('coreFailure.repairedStartFailed'), detail: message }])
  })

  it('ignores duplicate actions and stale install checks without reporting success early', async () => {
    const failure = useCoreFailureStore()
    const read = deferred<string | null>()
    const reply = deferred<CoreRecoveryResult>()
    coreRecovery.getInstallFailure.mockReturnValueOnce(read.promise)
    coreRecovery.repair.mockReturnValueOnce(reply.promise)
    const check = failure.checkInstall()
    await push({ phase: 'failed', lastError: 'offline', repairable: true })
    const pending = failure.repair()
    await Promise.all([failure.repair(), failure.retry()])
    expect(coreRecovery.repair).toHaveBeenCalledTimes(1)
    expect(coreRecovery.retry).not.toHaveBeenCalled()
    expect(toast.messages.value).toHaveLength(0)
    expect(failure.busy).toBe('repair')
    reply.resolve(result({ state: 'installed' }))
    await pending
    read.resolve('obsolete')
    await check
    expect(failure.kind).toBeNull()
    expect(failure.canRepair).toBe(false)
    expect(toast.messages.value).toHaveLength(1)
  })

  it('uses the latest install check and retains a confirmed problem if a read fails', async () => {
    const failure = useCoreFailureStore()
    const read = deferred<string | null>()
    coreRecovery.getInstallFailure.mockReturnValueOnce(read.promise).mockResolvedValueOnce('latest')
    const older = failure.checkInstall()
    await failure.checkInstall()
    read.resolve(null)
    await older
    coreRecovery.getInstallFailure.mockRejectedValueOnce(new Error('offline'))
    await failure.checkInstall()
    expect(failure.installFailure).toBe('latest')
    expect(toast.messages.value).toMatchObject([{ title: t('coreFailure.readFailed'), detail: 'offline' }])
  })

  describe.each([
    ['previousRunning', 'coreFailure.previousRunning', 'error', 'current'],
    ['failed', 'coreFailure.repairFailed', 'error', 'current'],
    ['busy', 'coreFailure.busy', 'info', 'previous'],
    ['cancelled', 'coreFailure.cancelled', 'info', 'previous'],
    ['unconfirmed', 'coreFailure.installUnconfirmed', 'error', 'previous']
  ] as const)('service state %s', (state, title, tone, expected) => {
    it.each(['running', 'failed'])('reports the service issue with a %s kernel', async (phase) => {
      const failure = useCoreFailureStore()
      coreRecovery.getInstallFailure.mockResolvedValueOnce('previous')
      await failure.checkInstall()
      const error = phase === 'failed' ? 'start error' : undefined
      coreRecovery.repair.mockResolvedValueOnce(result({ state, message: 'current' }, error))
      await failure.repair()
      expect(failure.installFailure).toBe(expected)
      expect(failure.kind).toBe(error ? 'start' : 'install')
      expect(failure.reason).toBe(error ?? null)
      expect(coreRecovery.getInstallFailure).toHaveBeenCalledTimes(1)
      expect(toast.messages.value).toMatchObject([
        { tone, title: t(title), detail: 'current' },
        ...(error ? [{ tone: 'error', title: t('coreFailure.startFailed'), detail: error }] : [])
      ])
    })
  })

  it.each(['retry', 'repair'] as const)('does not infer installation or startup failure from a rejected %s IPC', async (action) => {
    const failure = useCoreFailureStore()
    coreRecovery.getInstallFailure.mockResolvedValueOnce('previous')
    await failure.checkInstall()
    coreRecovery[action].mockRejectedValueOnce(new Error('PROTOCOL_ERROR:INTERNAL::disconnected'))
    await failure[action]()
    expect(toast.messages.value).toMatchObject([{ tone: 'error', title: t('coreFailure.recoveryUnconfirmed'), detail: 'disconnected' }])
    expect(failure.installFailure).toBe('previous')
    expect(failure.reason).toBeNull()
    expect(failure.busy).toBeNull()
    expect(coreRecovery.getInstallFailure).toHaveBeenCalledTimes(1)
  })

  it('reports retry errors without a kernel event and keeps install issues through a successful retry', async () => {
    const failure = useCoreFailureStore()
    coreRecovery.getInstallFailure.mockResolvedValueOnce('previous')
    await failure.checkInstall()
    await push({ phase: 'failed', lastError: 'offline' })
    coreRecovery.retry.mockResolvedValueOnce(result({ state: 'skipped' }, 'retry unavailable'))
    await failure.retry()
    expect(toast.messages.value).toMatchObject([{ tone: 'error', title: t('coreFailure.startFailed'), detail: 'retry unavailable' }])
    expect(failure.busy).toBeNull()
    coreRecovery.retry.mockResolvedValueOnce(result({ state: 'skipped' }))
    await failure.retry()
    expect(failure.reason).toBeNull()
    expect(failure.installFailure).toBe('previous')
    expect(failure.kind).toBe('install')
  })

  it('preserves a newer failure through background retries and a delayed success reply', async () => {
    const failure = useCoreFailureStore()
    await push({ phase: 'failed', lastError: 'old' })
    const reply = deferred<CoreRecoveryResult>()
    coreRecovery.retry.mockReturnValueOnce(reply.promise)
    const pending = failure.retry()
    await push({ phase: 'starting' })
    await push({ phase: 'failed', lastError: 'new' })
    await push({ phase: 'starting' })
    reply.resolve(result({ state: 'skipped' }))
    await pending
    expect(useKernelStore().status.phase).toBe('starting')
    expect(failure.reason).toBe('new')
    expect(failure.kind).toBe('start')
  })

  it('does not resurrect a failure after a newer running event', async () => {
    const failure = useCoreFailureStore()
    await push({ phase: 'failed', lastError: 'old', repairable: true })
    const reply = deferred<CoreRecoveryResult>()
    coreRecovery.repair.mockReturnValueOnce(reply.promise)
    const pending = failure.repair()
    await push({ phase: 'running', pid: 42 })
    reply.resolve(result({ state: 'installed' }, 'obsolete'))
    await pending
    expect(useKernelStore().status.pid).toBe(42)
    expect(failure.kind).toBeNull()
    expect(toast.messages.value).toMatchObject([{ tone: 'success', title: t('coreFailure.repaired') }])
  })

  it('does not let an initial status read erase a newer kernel event', async () => {
    const failure = useCoreFailureStore()
    const read = deferred<KernelStatus>()
    vi.stubGlobal('window', { desktop: { kernel: { getStatus: () => read.promise } } })
    const pending = useKernelStore().refresh()
    await push({ phase: 'failed', lastError: 'new' })
    read.resolve(status({ phase: 'running' }))
    await pending
    expect(failure.reason).toBe('new')
  })

  it('invalidates a status read even if it arrives before the recovery reply', async () => {
    const failure = useCoreFailureStore()
    const read = deferred<KernelStatus>()
    const reply = deferred<CoreRecoveryResult>()
    vi.stubGlobal('window', { desktop: { coreRecovery, kernel: { getStatus: () => read.promise } } })
    coreRecovery.retry.mockReturnValueOnce(reply.promise)
    const refresh = useKernelStore().refresh()
    const retry = failure.retry()
    read.resolve(status({ phase: 'failed', lastError: 'old' }))
    await refresh
    reply.resolve(result({ state: 'skipped' }))
    await retry
    expect(useKernelStore().status.phase).toBe('running')
    expect(failure.kind).toBeNull()
  })
})
