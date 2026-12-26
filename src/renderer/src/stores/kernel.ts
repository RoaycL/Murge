import { ref } from 'vue'
import { defineStore } from 'pinia'
import type { KernelStatus } from '@shared/runtime'

/**
 * Live kernel status. The main process is the single source of truth; this store
 * mirrors it over the `kernel:status-event` channel and the pull handlers so the
 * UI can render lifecycle state without polling.
 */
export const useKernelStore = defineStore('kernel', () => {
  const status = ref<KernelStatus>({ phase: 'stopped', pid: null, version: null, controllerUrl: null, startedAt: null, lastError: null })
  let unsub: (() => void) | null = null
  let pull = 0

  function cancelPendingRefresh(): void {
    ++pull
  }

  async function refresh(): Promise<void> {
    const request = ++pull
    const before = status.value
    const next = await window.desktop.kernel.getStatus()
    if (request === pull && status.value === before) status.value = next
  }

  async function start(): Promise<void> {
    status.value = await window.desktop.kernel.start()
  }

  async function stop(): Promise<void> {
    status.value = await window.desktop.kernel.stop()
  }

  function connect(): void {
    if (unsub) return
    unsub = window.desktop.kernel.onStatus((next) => {
      status.value = next
    })
    void refresh()
  }

  function disconnect(): void {
    cancelPendingRefresh()
    unsub?.()
    unsub = null
  }

  return { status, refresh, cancelPendingRefresh, start, stop, connect, disconnect }
})
