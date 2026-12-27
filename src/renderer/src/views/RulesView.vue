<script setup lang="ts">
import { locale, t } from '@shared/i18n'
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { useRulesStore, type RulesSortKey } from '../stores/rules'
import { useProvidersStore } from '../stores/providers'
import { useKernelStore } from '../stores/kernel'
import { useProfilesStore } from '../stores/profiles'
import AppIcon from '../components/AppIcon.vue'
import RefreshAllButton from '../components/RefreshAllButton.vue'
import RefreshIndicator from '../components/RefreshIndicator.vue'
import LocalRulesSection from '../components/LocalRulesSection.vue'
import { useLocalStore } from '../stores/local'
import { resolveRuleSources } from '../lib/rule-sources'
import { RULE_TYPE_KEYWORDS, isManagedProxy, ruleIdentity } from '@shared/local'
import { toProtocolError } from '@shared/protocol-errors'
import type { MihomoRule } from '@shared/mihomo-api'

const rules = useRulesStore()
const providers = useProvidersStore()
const kernel = useKernelStore()
const profiles = useProfilesStore()
const local = useLocalStore()
const localSection = ref<InstanceType<typeof LocalRulesSection> | null>(null)
const initializing = ref(true)
const sourceReadFailed = ref(false)
const statusError = ref('')
let request = 0
const runtimeReady = computed(() => !initializing.value && !statusError.value && kernel.status.phase === 'running' && rules.status === 'ready')
const snapshotReady = computed(() => runtimeReady.value && !sourceReadFailed.value)
const sources = computed(() => resolveRuleSources(local.state,
  snapshotReady.value ? rules.rows : []
))

/** Where a runtime rule came from, for the 来源 column and its action. */
function ruleOrigin(row: MihomoRule): 'local' | 'override' | 'edited' | 'managed' | 'subscription' | 'fixed' | 'unconfirmed' {
  if (!snapshotReady.value || local.state.reloadError) return 'fixed'
  const match = sources.value.byRow.get(row)
  if (match) {
    if (match.source.kind === 'unconfirmed') return 'unconfirmed'
    if (match.source.kind === 'override') return 'override'
    if (match.source.kind === 'edited') return match.edit ? 'edited' : 'fixed'
    return 'local'
  }
  if (isManagedProxy(local.state, row.proxy)) return 'managed'
  if (sources.value.unconfirmed(row)) return 'unconfirmed'
  // Keep compatibility with older desktop services without position metadata.
  if (!local.state.ruleSources && local.state.ruleCount === undefined) {
    const identity = ruleIdentity(row.type, row.payload, row.proxy)
    if (local.localRuleIdentities.has(identity)) return 'local'
    if (local.editedIdentities.has(identity)) return 'edited'
  }
  return RULE_TYPE_KEYWORDS[row.type] ? 'subscription' : 'fixed'
}

const tableRows = computed(() => rules.filterRows((row, term) => {
  const source = sources.value.byRow.get(row)?.source
  if (!source) return false
  const name = source.kind === 'override' ? t('localRules.override') : source.kind === 'local' ? t('common.local') : ''
  return [source.rule, source.name, name].some(value => value.toLowerCase().includes(term))
}).map(row => ({ row, line: rules.lines.get(row), origin: ruleOrigin(row) })))

function editRow(row: MihomoRule): void {
  const origin = ruleOrigin(row)
  if (local.busy || !rules.lines.has(row) || (origin !== 'edited' && origin !== 'subscription')) return
  const edit = origin === 'edited'
    ? sources.value.byRow.get(row)?.edit ?? local.editedIdentities.get(ruleIdentity(row.type, row.payload, row.proxy))
    : undefined
  localSection.value?.editSubscriptionRule(row, edit)
}

/** A local change hot-reloads the core; re-read the runtime rule list. */
function onLocalChanged(): void {
  sourceReadFailed.value = false
  if (kernel.status.phase === 'running') void rules.load()
}

const COLUMNS: Array<{ key: RulesSortKey | null; label: string; className?: string }> = [
  { key: null, label: 'ID' },
  { key: 'type', label: t('common.type') },
  { key: 'payload', label: t('localRule.value') },
  { key: 'proxy', label: t('common.policy') },
  { key: 'hits', label: t('rules.hitCount') },
  { key: null, label: '', className: 'rule-action-head' }
]

/** Format a rule's real hit count; mihomo reports rule-set sizes separately. */
function formatHits(row: { extra?: { hitCount?: number } }): string {
  const hits = row.extra?.hitCount
  return typeof hits === 'number' ? String(hits) : '—'
}

function formatUpdatedAt(value?: string): string {
  if (!value) return '—'
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return '—'
  return date.toLocaleDateString(locale.value, { month: 'short', day: 'numeric' })
}

async function init(): Promise<void> {
  const current = ++request
  initializing.value = true
  try {
    const [status] = await Promise.allSettled([kernel.refresh(), local.refresh()])
    if (current !== request) return
    sourceReadFailed.value = !local.loaded || Boolean(local.lastError)
    statusError.value = status.status === 'rejected' ? toProtocolError(status.reason).message : ''
    if (statusError.value || kernel.status.phase !== 'running') return
    initializing.value = false
    await rules.load()
    if (current === request) void providers.loadRuleProviders()
  } finally {
    if (current === request) initializing.value = false
  }
}

// Tray activations do not emit a profile event. Check only metadata on focus
// so switching away and back does not discard an open editor unnecessarily.
function checkProfile(): void { void profiles.load() }
onMounted(async () => {
  const current = request
  if (profiles.status === 'idle') await profiles.load()
  if (current !== request) return
  window.addEventListener('focus', checkProfile)
  void init()
})
onUnmounted(() => {
  ++request
  window.removeEventListener('focus', checkProfile)
})

// Activation and external editor saves can complete while this page is open.
watch([() => profiles.currentId, () => profiles.active?.updatedAt], () => {
  if (request && profiles.status === 'ready') void init()
})

watch(() => kernel.status.phase, (phase, previous) => {
  if (!initializing.value && phase === 'running' && previous !== 'running') void init()
})
</script>

<template>
  <div class="page-shell rules-view">
    <header class="rules-header">
      <div>
        <h1>{{ t('nav.rules') }}</h1>
      </div>
      <input :value="rules.search" :aria-label="t('rules.search')" :placeholder="t('rules.search')" @input="rules.setSearch(($event.target as HTMLInputElement).value)">
    </header>

    <div v-if="!initializing && sourceReadFailed" class="empty-state">
      <p>{{ t('localRules.loadFailed') }}</p>
      <span>{{ local.lastError }}</span>
      <button type="button" @click="init">{{ t('common.retry') }}</button>
    </div>
    <LocalRulesSection v-else-if="!initializing" ref="localSection" :key="local.profileId ?? ''" :sources="sources"
      :search="rules.search" :refreshing="rules.status === 'loading'" @changed="onLocalChanged" />

    <div v-if="runtimeReady" class="rules-counters">
      <span>{{ t('rules.total', [rules.summary.total]) }}<span v-if="rules.summary.totalHits !== null"> {{ t('rules.hits', [rules.summary.totalHits]) }}</span></span>
      <span class="rules-hint">{{ t('rules.orderNote') }}</span>
    </div>

    <div v-if="!initializing && (statusError || (kernel.status.phase === 'running' && rules.status === 'error'))" class="empty-state">
      <p>{{ t('rules.loadFailed') }}</p>
      <span>{{ statusError || rules.lastError }}</span>
      <button type="button" @click="init">{{ t('common.retry') }}</button>
    </div>

    <div v-else-if="!initializing && kernel.status.phase !== 'running'" class="empty-state">
      <p>{{ t('common.coreNotStarted') }}</p>
      <span>{{ t('rules.startHint') }}</span>
    </div>

    <div v-else-if="runtimeReady && tableRows.length === 0" class="empty-state">
      <p>{{ rules.search ? t('rules.noMatch') : t('rules.empty') }}</p>
      <span v-if="rules.search">{{ t('rules.adjustSearch') }}</span>
    </div>

    <div v-else-if="runtimeReady" class="table-frame">
      <table>
        <thead>
          <tr>
            <th v-for="column in COLUMNS" :key="column.label" :class="column.className" @click="column.key && rules.sortBy(column.key)">
              {{ column.label }}<AppIcon v-if="column.key && rules.sortKey === column.key" :name="rules.sortDirection === 'asc' ? 'move-up' : 'move-down'" :size="12" />
            </th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="{ row, line, origin } in tableRows" :key="line">
            <td :title="t('rules.controllerId', [row.index])">{{ line }}</td>
            <td>{{ row.type }}</td>
            <td :title="row.payload">{{ row.payload }}</td>
            <td :title="row.proxy">{{ row.proxy }}</td>
            <td>{{ formatHits(row) }}</td>
            <td class="rule-action-cell">
              <span v-if="origin === 'local'" class="rule-origin">{{ t('common.local') }}</span>
              <RouterLink v-else-if="origin === 'override'" class="rule-origin" to="/overrides" :title="sources.byRow.get(row)?.source.name">{{ t('localRules.override') }}</RouterLink>
              <span v-else-if="origin === 'managed'" class="rule-origin managed" :title="t('rules.autoTitle')">{{ t('rules.auto') }}</span>
              <span v-else-if="origin === 'unconfirmed'" class="rule-origin managed" :title="t('localRules.unconfirmed')">—</span>
              <button v-else-if="origin === 'edited'" type="button" class="rule-edit-button edited" :disabled="local.busy" @click="editRow(row)">{{ t('localRules.modified') }}</button>
              <button v-else-if="origin === 'subscription'" type="button" class="rule-edit-button" :disabled="local.busy" @click="editRow(row)">{{ t('rules.modify') }}</button>
            </td>
          </tr>
        </tbody>
      </table>
    </div>

    <section v-if="providers.orderedRuleProviders.length" class="provider-section">
      <header class="section-caption rules-provider-caption">
        <span>{{ t('rules.ruleSet') }}</span>
        <RefreshAllButton :run="providers.refreshAllRuleProviders" :disabled="providers.batchRefreshing || !providers.remoteRuleProviders.length || kernel.status.phase !== 'running'" />
      </header>
      <div class="provider-list surface-card">
        <div v-for="provider in providers.orderedRuleProviders" :key="provider.name" class="provider-row">
          <div class="provider-info">
            <strong>{{ provider.name }}</strong>
            <small>{{ t('rules.ruleSetMeta', [provider.behavior || 'rule', provider.ruleCount ?? 0, formatUpdatedAt(provider.updatedAt)]) }}</small>
          </div>
          <div v-if="providers.opOf(provider.name, 'rule').error" class="provider-error">
            {{ providers.opOf(provider.name, 'rule').error }}
          </div>
          <div class="provider-actions">
            <button
              type="button"
              class="icon-control refresh-control"
              :disabled="providers.opOf(provider.name, 'rule').refreshing"
              :aria-label="providers.opOf(provider.name, 'rule').refreshing ? t('geodata.updating') : t('rules.updateRuleSet')"
              :title="t('common.update')"
              @click="providers.refreshRuleProvider(provider.name)"
            ><RefreshIndicator :busy="providers.opOf(provider.name, 'rule').refreshing" :failed="Boolean(providers.opOf(provider.name, 'rule').error)" :size="16" /></button>
          </div>
        </div>
      </div>
    </section>
  </div>
</template>

<style scoped>
.rules-counters { display: flex; align-items: baseline; justify-content: space-between; gap: var(--space-5); margin-bottom: 10px; color: var(--app-muted); font-size: var(--font-size-xs); }
.rules-hint { text-align: right; }
.rule-action-cell { text-align: right; white-space: nowrap; }
.rules-view th.rule-action-head:lang(en) { width: 88px; }
.rule-origin { padding: 1px 6px; border-radius: var(--radius-sm); background: color-mix(in srgb, var(--app-blue) 14%, transparent); color: var(--app-blue); font-size: var(--font-size-2xs); }
.rule-origin.managed { background: var(--app-fill); color: var(--app-muted); }
a.rule-origin { text-decoration: none; }
a.rule-origin:hover { text-decoration: underline; }
.rule-edit-button { padding: 0 6px; border: 0; border-radius: var(--radius-sm); background: transparent; color: var(--app-muted); font-size: var(--font-size-xs); cursor: pointer; opacity: 0; }
.rule-edit-button.edited { color: var(--app-warning); opacity: 1; }
tr:hover .rule-edit-button, .rule-edit-button:focus-visible { opacity: 1; }
.rule-edit-button:hover:not(:disabled) { color: var(--app-blue); }
.rules-provider-caption { display: flex; align-items: center; justify-content: space-between; }
.sort-arrow { margin-left: 3px; font-size: var(--font-size-2xs); }
.empty-state { padding: 26px; border: 1px dashed var(--app-divider); border-radius: var(--radius-md); }
.empty-state p { margin: 0 0 8px; }
.empty-state span { color: var(--app-muted); font-size: var(--font-size-sm); }
.empty-state button { margin-top: 12px; height: 28px; padding: 0 12px; border: 0; border-radius: var(--radius-sm); background: var(--app-fill); }
.provider-section { margin-top: 42px; }
.provider-list { width: 100%; }
.provider-row { display: grid; grid-template-columns: 1fr auto; column-gap: 14px; align-items: center; padding: 13px 16px; border-top: 1px solid var(--app-divider); }
.provider-row:first-child { border-top: 0; }
.provider-info strong { display: block; font-size: var(--font-size-body); }
.provider-info small { display: block; margin-top: 3px; color: var(--app-muted); font-size: var(--font-size-xs); }
.provider-actions { display: flex; grid-column: 2; grid-row: 1 / span 2; gap: var(--space-3); }
/* 逐项更新改为图标按钮后移除旧的文本按钮底色规则。 */
.provider-error { grid-column: 1; color: var(--app-danger); font-size: var(--font-size-xs); }
</style>
