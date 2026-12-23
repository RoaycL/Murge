<script setup lang="ts">
import { t } from '@shared/i18n'
import { computed, onMounted } from 'vue'
import AppIcon from './AppIcon.vue'
import { useCoreFailureStore } from '../stores/core-failure'
import { useToast } from '../composables/use-toast'

const failure = useCoreFailureStore()
const toast = useToast()

const title = computed(() => failure.kind === 'install' ? t('coreFailure.updateIncomplete') : t('coreFailure.startFailed'))
const body = computed(() => failure.kind === 'install'
  ? `${t('coreFailure.updateHint')}\n${t('coreFailure.details', [failure.installFailure ?? ''])}`
  : failure.reason ?? '')

async function repair(): Promise<void> {
  const error = await failure.repair()
  if (error === null) toast.success(t('coreFailure.repaired'))
  else toast.error(t('coreFailure.repairFailed'), error)
}

onMounted(() => { void failure.checkInstall() })
</script>

<template>
  <div v-if="failure.kind" class="core-failure" role="alert">
    <div class="core-failure-text">
      <strong>{{ title }}</strong>
      <p v-if="body">{{ body }}</p>
    </div>
    <div class="core-failure-actions">
      <button v-if="failure.canRepair" type="button" class="secondary-button" :disabled="failure.busy !== null" @click="repair">{{ failure.busy === 'repair' ? t('coreFailure.repairing') : t('coreFailure.repair') }}</button>
      <button v-if="failure.kind === 'start'" type="button" class="primary-button" :disabled="failure.busy !== null" @click="failure.retry()">{{ failure.busy === 'retry' ? t('coreFailure.retrying') : t('common.retry') }}</button>
      <button type="button" class="icon-control" :aria-label="t('common.close')" :disabled="failure.busy !== null" @click="failure.dismiss()"><AppIcon name="close" /></button>
    </div>
  </div>
</template>

<style scoped>
.core-failure {
  position: sticky;
  top: 12px;
  z-index: 30;
  display: flex;
  align-items: center;
  gap: var(--space-7);
  max-width: calc(var(--content-max-width) - 2 * var(--page-gutter));
  margin: 45px var(--page-gutter) -20px;
  padding: 12px 12px 12px 16px;
  border: 1px solid var(--app-danger);
  border-radius: var(--radius-control);
  background: var(--app-surface-solid);
  box-shadow: var(--app-shadow);
}
.core-failure-text { flex: 1 1 auto; min-width: 0; }
.core-failure-text strong { font-size: var(--font-size-md); }
.core-failure-text p { max-height: 84px; margin: 4px 0 0; overflow-y: auto; color: var(--app-muted); font-size: var(--font-size-sm); line-height: 1.5; white-space: pre-line; overflow-wrap: anywhere; user-select: text; -webkit-user-select: text; }
.core-failure-actions { display: flex; flex: 0 0 auto; align-items: center; gap: var(--space-5); }
.core-failure-actions button { white-space: nowrap; }
.core-failure-actions button:disabled { opacity: 0.55; cursor: default; }
</style>
