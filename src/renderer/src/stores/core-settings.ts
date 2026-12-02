import { ref } from 'vue'
import { defineStore } from 'pinia'
import type { CoreSettings } from '@shared/core-settings'
import { coerceCoreSettings, EMPTY_CORE_SETTINGS } from '@shared/core-settings'
import { toProtocolError } from '@shared/protocol-errors'

/**
 * Renderer-side source of truth for the controlled mihomo core settings. The
 * model is loaded through IPC on mount, edited locally, and saved through IPC;
 * the main process validates every field before persisting, so an invalid model
 * is never applied. The main kernel reflects an `enabled` model via read-back,
 * so the runtime config always shows exactly these core keys.
 */
export const useCoreSettingsStore = defineStore('core-settings', () => {
  const settings = ref<CoreSettings>({ ...EMPTY_CORE_SETTINGS })
  const busy = ref(false)
  const lastError = ref<string | null>(null)
  /** True once the persisted model was read; quick switches wait for it so a
   * toggle never saves the defaults over the user's settings. */
  const hydrated = ref(false)
  /** The main process may rewrite the model itself (a kernel start moves
   * ports Windows reserves). Re-read it whenever a start settles so a later
   * save never writes the stale ports back. */
  let followsKernel = false
  function followKernel(): void {
    if (followsKernel) return
    followsKernel = true
    window.desktop.kernel?.onStatus?.((next) => {
      if (hydrated.value && (next.phase === 'running' || next.phase === 'failed')) void syncPorts()
    })
  }

  /** Take over only ports the main process moved; every other field (and an
   * unchanged model) is left alone. */
  async function syncPorts(): Promise<void> {
    let persisted: CoreSettings
    try {
      persisted = coerceCoreSettings(await window.desktop.core.get())
    } catch {
      return
    }
    const keys = ['mixedPort', 'socksPort', 'httpPort', 'controllerPort'] as const
    const moved = keys.filter((key) => persisted[key] !== settings.value[key])
    if (moved.length === 0) return
    const next = { ...settings.value }
    for (const key of moved) next[key] = persisted[key]
    settings.value = next
  }

  async function refresh(): Promise<void> {
    followKernel()
    try {
      settings.value = coerceCoreSettings(await window.desktop.core.get())
      hydrated.value = true
      lastError.value = null
    } catch (error) {
      lastError.value = toProtocolError(error).message
    }
  }

  async function save(input: CoreSettings): Promise<boolean> {
    if (busy.value) return false
    busy.value = true
    try {
      settings.value = coerceCoreSettings(await window.desktop.core.set(input))
      hydrated.value = true
      lastError.value = null
      return true
    } catch (error) {
      lastError.value = toProtocolError(error).message
      return false
    } finally {
      busy.value = false
    }
  }

  async function preview(input: CoreSettings): Promise<string> {
    if (busy.value) return ''
    busy.value = true
    try {
      lastError.value = null
      return await window.desktop.core.preview(input)
    } catch (error) {
      lastError.value = toProtocolError(error).message
      return ''
    } finally {
      busy.value = false
    }
  }

  return { settings, busy, lastError, hydrated, refresh, save, preview }
})
