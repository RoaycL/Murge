import { ref } from 'vue'
import { defineStore } from 'pinia'
import type { TunStatus } from '@shared/tun'
import { toProtocolError } from '@shared/protocol-errors'

/**
 * Live TUN lifecycle status. The main-process `TunCoordinator` is the single
 * source of truth; this store mirrors it over `tun:status-event` and the pull
 * handler. Updates are never optimistically applied — the UI reflects what the
 * coordinator reports after it has completed (or rejected) the native
 * transition, so an action can only move the lifecycle when the backend allows
 * it. Enabling TUN is a mode switch on the single kernel (the IPC handler
 * stops/restarts the ordinary host over the same unified ports, so the system
 * proxy can stay pointed at the fixed mixed-port), and on unsupported platforms
 * the phase stays `unsupported` with the enable/disable controls disabled.
 */
export const useTunStore = defineStore('tun', () => {
  const status = ref<TunStatus>({ supported: false, phase: 'unsupported', errorMessage: null, conflictDetail: null, updatedAt: null })
  const busy = ref(false)
  const actionError = ref('')
  let unsub: (() => void) | null = null

  // A host exit resets updatedAt to null. Order requests by local revisions,
  // not wall time: events invalidate pending pulls, and a settled event also
  // supersedes the response to a command still on its way back from IPC.
  let pull = 0
  let settled = 0

  async function refresh(): Promise<void> {
    const request = ++pull
    try {
      const next = await window.desktop.tun.getStatus()
      if (request !== pull) return
      status.value = next
      actionError.value = ''
    } catch (error) {
      if (request === pull) actionError.value = toProtocolError(error).message
    }
  }

  async function transition(action: 'enable' | 'disable'): Promise<void> {
    if (busy.value) return
    busy.value = true
    actionError.value = ''
    ++pull
    const before = settled
    try {
      const next = await window.desktop.tun[action]()
      if (before === settled) status.value = next
    } catch (error) {
      actionError.value = toProtocolError(error).message
    } finally {
      ++pull
      busy.value = false
    }
  }

  const enable = () => transition('enable')
  const disable = () => transition('disable')

  function connect(): void {
    if (unsub) return
    unsub = window.desktop.tun.onStatus((next) => {
      ++pull
      if (next.phase !== 'starting' && next.phase !== 'restoring') ++settled
      status.value = next
      actionError.value = ''
    })
    void refresh()
  }

  function disconnect(): void {
    ++pull
    ++settled
    unsub?.()
    unsub = null
  }

  return { status, busy, actionError, refresh, enable, disable, connect, disconnect }
})
