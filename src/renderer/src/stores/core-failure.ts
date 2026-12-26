import { computed, ref, watch } from 'vue'
import { defineStore } from 'pinia'
import { t } from '@shared/i18n'
import type { CoreRecoveryResult } from '@shared/ipc'
import { toProtocolError } from '@shared/protocol-errors'
import { useToast } from '../composables/use-toast'
import { useKernelStore } from './kernel'

const serviceTitles = {
  previousRunning: () => t('coreFailure.previousRunning'),
  failed: () => t('coreFailure.repairFailed'),
  busy: () => t('coreFailure.busy'),
  cancelled: () => t('coreFailure.cancelled'),
  unconfirmed: () => t('coreFailure.installUnconfirmed')
}

/**
 * The notice for a core that does not start (or a service installation that
 * did not finish) and its two ways out: retry, and repair the service.
 *
 * Background recovery flips the phase between `failed` and `starting`, so the
 * notice stays until the core runs or is stopped on purpose.
 */
export const useCoreFailureStore = defineStore('core-failure', () => {
  const kernel = useKernelStore()
  const toast = useToast()
  const reason = ref<string | null>(null)
  const repairable = ref(false)
  const installFailure = ref<string | null>(null)
  const busy = ref<'retry' | 'repair' | null>(null)
  const dismissed = ref<string | null>(null)
  let installRequest = 0
  let settled = 0

  // A repair stops the core before reinstalling. Only a settled status
  // supersedes a command response still on its way back from IPC.
  watch(() => kernel.status, (status) => {
    if (status.phase === 'failed') {
      ++settled
      reason.value = status.lastError ?? ''
      repairable.value = status.repairable === true
    } else if (status.phase === 'running' || (status.phase === 'stopped' && busy.value !== 'repair')) {
      ++settled
      reason.value = null
      repairable.value = false
      dismissed.value = null
    }
  }, { immediate: true, flush: 'sync' })

  const kind = computed<'start' | 'install' | null>(() => {
    if (reason.value !== null) return busy.value || dismissed.value !== reason.value ? 'start' : null
    return installFailure.value === null ? null : 'install'
  })
  const canRepair = computed(() => repairable.value || installFailure.value !== null)

  async function checkInstall(): Promise<void> {
    if (busy.value === 'repair') return
    const request = ++installRequest
    try {
      const failure = await window.desktop.coreRecovery.getInstallFailure()
      if (request === installRequest) installFailure.value = failure
    } catch (error) {
      if (request === installRequest) toast.error(t('coreFailure.readFailed'), toProtocolError(error).message)
    }
  }

  function applyResult(result: CoreRecoveryResult, before: number): void {
    if (before === settled) kernel.status = result.kernel
    const { service } = result
    const startError = reason.value
    if (service.state === 'installed') {
      installFailure.value = null
      if (startError !== null) toast.error(t('coreFailure.repairedStartFailed'), startError)
      else toast.success(t('coreFailure.repaired'))
      return
    }
    if (service.state !== 'skipped') {
      // Cancellation, contention or an uncertain outcome cannot clear or replace a known issue.
      if (service.state === 'previousRunning' || service.state === 'failed') installFailure.value = service.message
      const notify = service.state === 'busy' || service.state === 'cancelled' ? toast.info : toast.error
      notify(serviceTitles[service.state](), service.message)
    }
    if (startError !== null) toast.error(t('coreFailure.startFailed'), startError)
  }

  async function run(action: 'retry' | 'repair'): Promise<void> {
    if (busy.value) return
    busy.value = action
    if (action === 'repair') ++installRequest
    kernel.cancelPendingRefresh()
    const before = settled
    try {
      applyResult(await window.desktop.coreRecovery[action](), before)
    } catch (error) {
      toast.error(t('coreFailure.recoveryUnconfirmed'), toProtocolError(error).message)
    } finally {
      busy.value = null
    }
  }

  function dismiss(): void {
    if (reason.value !== null) dismissed.value = reason.value
    else {
      ++installRequest
      installFailure.value = null
    }
  }

  return {
    reason, installFailure, busy, kind, canRepair, checkInstall, dismiss,
    retry: () => run('retry'),
    repair: () => run('repair')
  }
})
