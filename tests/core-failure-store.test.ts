import { nextTick } from 'vue'
import { createPinia, setActivePinia } from 'pinia'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import type { KernelStatus } from '@shared/runtime'
import { useKernelStore } from '../src/renderer/src/stores/kernel'
import { useCoreFailureStore } from '../src/renderer/src/stores/core-failure'

const status = (patch: Partial<KernelStatus>): KernelStatus => ({
  phase: 'stopped', pid: null, version: null, controllerUrl: null, startedAt: null, lastError: null, ...patch
})

describe('core failure notice', () => {
  const coreRecovery = { getInstallFailure: vi.fn(), retry: vi.fn(), repair: vi.fn() }

  beforeEach(() => {
    setActivePinia(createPinia())
    vi.resetAllMocks()
    coreRecovery.getInstallFailure.mockResolvedValue(null)
    vi.stubGlobal('window', { desktop: { coreRecovery } })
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
    coreRecovery.repair.mockResolvedValue(status({ phase: 'running' }))
    const failure = useCoreFailureStore()
    await push({ phase: 'running' })
    await failure.checkInstall()
    expect(failure.kind).toBe('install')
    expect(failure.canRepair).toBe(true)
    expect(await failure.repair()).toBeNull()
    expect(failure.kind).toBeNull()
  })

  it('keeps the notice while a repair stops the core, and returns why it failed', async () => {
    const failure = useCoreFailureStore()
    await push({ phase: 'failed', lastError: '核心服务没有运行', repairable: true })
    coreRecovery.repair.mockImplementation(async () => {
      await push({ phase: 'stopped' })
      expect(failure.kind).toBe('start')
      expect(failure.busy).toBe('repair')
      throw new Error('未获得管理员授权')
    })
    expect(await failure.repair()).toContain('未获得管理员授权')
    expect(failure.busy).toBeNull()
    expect(failure.kind).toBe('start')
  })
})
