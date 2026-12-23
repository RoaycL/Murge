import { computed, ref, watch } from 'vue'
import { defineStore } from 'pinia'
import { toProtocolError } from '@shared/protocol-errors'
import { useKernelStore } from './kernel'

/**
 * The notice for a core that does not start (or a service installation that
 * did not finish) and its two ways out: retry, and repair the service.
 *
 * Background recovery flips the phase between `failed` and `starting`, so the
 * notice stays until the core runs or is stopped on purpose.
 */
export const useCoreFailureStore = defineStore('core-failure', () => {
  const kernel = useKernelStore()
  const reason = ref<string | null>(null)
  const repairable = ref(false)
  const installFailure = ref<string | null>(null)
  const busy = ref<'retry' | 'repair' | null>(null)
  const dismissed = ref<string | null>(null)

  watch(() => kernel.status, (status) => {
    if (status.phase === 'failed') {
      reason.value = status.lastError ?? ''
      repairable.value = status.repairable === true
    } else if (status.phase === 'running' || (status.phase === 'stopped' && !busy.value)) {
      reason.value = null
      repairable.value = false
      dismissed.value = null
    }
  }, { immediate: true })

  const kind = computed<'start' | 'install' | null>(() => {
    if (reason.value !== null) return busy.value || dismissed.value !== reason.value ? 'start' : null
    return installFailure.value === null ? null : 'install'
  })
  const canRepair = computed(() => repairable.value || installFailure.value !== null)

  async function checkInstall(): Promise<void> {
    try {
      installFailure.value = (await window.desktop.coreRecovery.getInstallFailure()) ?? null
    } catch {
      installFailure.value = null
    }
  }

  /** Resolves to the error message, or null on success. The kernel status carries the start failure itself. */
  async function run(action: 'retry' | 'repair'): Promise<string | null> {
    if (busy.value) return null
    busy.value = action
    try {
      kernel.status = await window.desktop.coreRecovery[action]()
      return null
    } catch (error) {
      return toProtocolError(error).message
    } finally {
      busy.value = null
      if (action === 'repair') await checkInstall()
    }
  }

  function dismiss(): void {
    if (reason.value !== null) dismissed.value = reason.value
    else installFailure.value = null
  }

  return {
    reason, installFailure, busy, kind, canRepair, checkInstall, dismiss,
    retry: () => run('retry'),
    repair: () => run('repair')
  }
})
