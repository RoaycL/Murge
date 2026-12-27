import { t } from '@shared/i18n'
import { computed, ref } from 'vue'
import { defineStore } from 'pinia'
import {
  EMPTY_LOCAL_STATE,
  newLocalId,
  plainClone,
  renameLocalGroup,
  ruleIdentity,
  parseRuleLine,
  tailnetRulesFor,
  type LocalGroup,
  type LocalNode,
  type LocalRule,
  type LocalSettings,
  type LocalState,
  type RuleEdit
} from '@shared/local'
import { toProtocolError } from '@shared/protocol-errors'
import { useToast } from '../composables/use-toast'
import { classifyDelayError, type DelayNodeState } from './policies'

/**
 * 本地节点与规则. The Rust service owns the semantics; every change sends the
 * whole settings object and re-reads the authoritative snapshot (which also
 * says which edits no longer match the subscription).
 */
export const useLocalStore = defineStore('local', () => {
  const state = ref<LocalState>(plainClone(EMPTY_LOCAL_STATE))
  const loaded = ref(false)
  const busy = ref(false)
  const lastError = ref<string | null>(null)
  let readRequest = 0
  let saving: Promise<LocalState> | undefined

  const settings = computed(() => state.value.settings)
  const profileId = computed(() => state.value.profile?.id ?? null)
  const profileEdits = computed<RuleEdit[]>(() => (profileId.value ? settings.value.profileEdits[profileId.value] ?? [] : []))

  /** Identities of rules this layer injects, to tag `/rules` rows. */
  const localRuleIdentities = computed(() => {
    const set = new Set<string>()
    const add = (line: string) => {
      const parsed = parseRuleLine(line)
      if (parsed) set.add(ruleIdentity(parsed.type, parsed.payload, parsed.target))
    }
    for (const rule of settings.value.rules) if (rule.enabled) add(rule.rule)
    for (const node of settings.value.nodes) {
      if (node.enabled && node.tailnetRules && String(node.config.type).toLowerCase() === 'tailscale') {
        for (const line of tailnetRulesFor(node.config.name)) add(line)
      }
    }
    return set
  })

  /** `/rules` identity of an edited subscription rule (after the edit) → the edit. */
  const editedIdentities = computed(() => {
    const map = new Map<string, RuleEdit>()
    for (const edit of profileEdits.value) {
      if (edit.action === 'retarget' && edit.newTarget) map.set(ruleIdentity(edit.ruleType, edit.payload, edit.newTarget), edit)
      if (edit.action === 'replace' && edit.replacement) {
        const parsed = parseRuleLine(edit.replacement)
        if (parsed) map.set(ruleIdentity(parsed.type, parsed.payload, parsed.target), edit)
      }
    }
    return map
  })

  async function refresh(): Promise<void> {
    const request = ++readRequest
    if (saving) await saving.catch(() => undefined)
    if (request !== readRequest) return
    try {
      const next = await window.desktop.local.getState()
      if (request !== readRequest) return
      state.value = next
      loaded.value = true
      lastError.value = null
    } catch (error) {
      if (request !== readRequest) return
      lastError.value = toProtocolError(error).message
    }
  }

  /** Save the next settings; returns the error message (null on success). */
  async function save(next: LocalSettings): Promise<string | null> {
    if (busy.value) return t('common.busyPrevious')
    ++readRequest
    busy.value = true
    try {
      saving = window.desktop.local.save(plainClone(next))
      state.value = await saving
      loaded.value = true
      lastError.value = null
      // Saved and accepted by the core check, but the running core has not
      // switched to it yet: say so instead of a silent success.
      if (state.value.reloadError) useToast().info(t('localStore.notApplied'), state.value.reloadError)
      return null
    } catch (error) {
      const message = toProtocolError(error).message
      lastError.value = message
      return message
    } finally {
      saving = undefined
      busy.value = false
    }
  }

  const clone = (): LocalSettings => plainClone(settings.value)

  function upsertNode(node: LocalNode): Promise<string | null> {
    const next = clone()
    const draft = { ...node, id: node.id || newLocalId() }
    const index = next.nodes.findIndex((item) => item.id === draft.id)
    if (index >= 0) next.nodes[index] = draft
    else next.nodes.push(draft)
    return save(next)
  }

  function upsertGroup(group: LocalGroup): Promise<string | null> {
    let next = clone()
    next.groups ??= []
    // A rename from the wizard carries the local references along, like 编辑名称与图标.
    const prior = group.id ? next.groups.find((item) => item.id === group.id) : undefined
    if (prior && prior.config.name !== group.config.name) next = renameLocalGroup(next, group.id, group.config.name, String(prior.config.icon ?? ''))
    const draft = { ...group, id: group.id || newLocalId() }
    const index = next.groups.findIndex((item) => item.id === draft.id)
    if (index >= 0) next.groups[index] = draft
    else next.groups.push(draft)
    return save(next)
  }

  /** 编辑名称与图标: rename a local group (and every local reference) and set its icon. */
  function renameGroup(id: string, name: string, icon: string): Promise<string | null> {
    return save(renameLocalGroup(clone(), id, name, icon))
  }

  function removeGroup(id: string): Promise<string | null> {
    const next = clone()
    next.groups = (next.groups ?? []).filter((group) => group.id !== id)
    return save(next)
  }

  function addNodes(nodes: LocalNode[]): Promise<string | null> {
    const next = clone()
    next.nodes.push(...nodes.map((node) => ({ ...node, id: node.id || newLocalId() })))
    return save(next)
  }

  function removeNode(id: string): Promise<string | null> {
    const next = clone()
    next.nodes = next.nodes.filter((node) => node.id !== id)
    return save(next)
  }

  function setNodeEnabled(id: string, enabled: boolean): Promise<string | null> {
    const next = clone()
    const node = next.nodes.find((item) => item.id === id)
    if (node) node.enabled = enabled
    return save(next)
  }

  function upsertRule(rule: LocalRule): Promise<string | null> {
    const next = clone()
    const draft = { ...rule, id: rule.id || newLocalId() }
    const index = next.rules.findIndex((item) => item.id === draft.id)
    if (index >= 0) next.rules[index] = draft
    else next.rules.unshift(draft)
    return save(next)
  }

  function removeRule(id: string): Promise<string | null> {
    const next = clone()
    next.rules = next.rules.filter((rule) => rule.id !== id)
    return save(next)
  }

  function setRuleEnabled(id: string, enabled: boolean): Promise<string | null> {
    const next = clone()
    const rule = next.rules.find((item) => item.id === id)
    if (rule) rule.enabled = enabled
    return save(next)
  }

  function swapRules(id: string, neighbour: string): Promise<string | null> {
    const next = clone()
    const index = next.rules.findIndex((rule) => rule.id === id)
    const target = next.rules.findIndex((rule) => rule.id === neighbour)
    if (index < 0 || target < 0 || target === index) return Promise.resolve(null)
    ;[next.rules[index], next.rules[target]] = [next.rules[target], next.rules[index]]
    return save(next)
  }

  /** Add or replace the edit for one subscription rule of the active profile. */
  function setEdit(edit: Omit<RuleEdit, 'id'> & { id?: string }): Promise<string | null> {
    const id = profileId.value
    if (!id) return Promise.resolve(t('common.noActiveSubscription'))
    const next = clone()
    const list = (next.profileEdits[id] ?? []).filter(
      (item) => item.id !== edit.id && ruleIdentity(item.ruleType, item.payload, item.target) !== ruleIdentity(edit.ruleType, edit.payload, edit.target)
    )
    list.push({ ...edit, id: edit.id || newLocalId() })
    next.profileEdits[id] = list
    return save(next)
  }

  function removeEdit(editId: string): Promise<string | null> {
    const id = profileId.value
    if (!id) return Promise.resolve(null)
    const next = clone()
    next.profileEdits[id] = (next.profileEdits[id] ?? []).filter((item) => item.id !== editId)
    if (!next.profileEdits[id].length) delete next.profileEdits[id]
    return save(next)
  }

  /** Latency of local nodes, by proxy name (not tied to a policy group). */
  const delays = ref<Record<string, DelayNodeState>>({})
  const delayGeneration = new Map<string, number>()

  function delayOf(name: string): DelayNodeState {
    return delays.value[name] ?? { status: 'idle', delay: null }
  }

  /** A Tailscale node without an exit node is measured at its control server. */
  function measuresControl(name: string): boolean {
    const node = settings.value.nodes.find((item) => item.config.name === name)
    return !!node && String(node.config.type).toLowerCase() === 'tailscale' && !String(node.config['exit-node'] ?? '').trim()
  }

  async function testNode(name: string): Promise<void> {
    const generation = (delayGeneration.get(name) ?? 0) + 1
    delayGeneration.set(name, generation)
    const set = (value: DelayNodeState): void => {
      if (delayGeneration.get(name) === generation) delays.value = { ...delays.value, [name]: value }
    }
    set({ status: 'testing', delay: null })
    try {
      const result = await window.desktop.local.nodeDelay(name)
      set(Number.isFinite(result.delay) && result.delay > 0 ? { status: 'ok', delay: result.delay, url: result.url, kind: result.kind, via: result.via } : { status: 'unavailable', delay: null, kind: result.kind, via: result.via })
    } catch (error) {
      set({ status: classifyDelayError(error), delay: null, error: toProtocolError(error).message, kind: measuresControl(name) ? 'control' : 'proxy' })
    }
  }

  async function testAll(): Promise<void> {
    const names = settings.value.nodes.filter((node) => node.enabled && !state.value.skippedNodes.includes(node.id)).map((node) => node.config.name)
    await Promise.all(names.map((name) => testNode(name)))
  }

  /** A copy of a node under the first free "<name> 副本" name. */
  function duplicateNode(id: string): Promise<string | null> {
    const source = settings.value.nodes.find((node) => node.id === id)
    if (!source) return Promise.resolve(null)
    const taken = new Set(settings.value.nodes.map((node) => node.config.name))
    let name = t('localStore.copyName', [source.config.name])
    for (let i = 2; taken.has(name); i++) name = t('localStore.copyNameN', [source.config.name, i])
    const copy = plainClone(source)
    const next = clone()
    const index = next.nodes.findIndex((node) => node.id === id)
    next.nodes.splice(index + 1, 0, { ...copy, id: newLocalId(), config: { ...copy.config, name } })
    return save(next)
  }

  function setTailscaleCoexist(enabled: boolean): Promise<string | null> {
    const next = clone()
    next.tailscaleCoexist = enabled
    return save(next)
  }

  /** The subscriptions used as 机场 (providers named after them). */
  const airports = computed<string[]>(() => settings.value.airports ?? [])

  async function setAirport(profileId: string, enabled: boolean): Promise<string | null> {
    // save() replaces every local setting: never build on the empty defaults.
    if (!loaded.value) await refresh()
    if (!loaded.value) return lastError.value ?? t('common.saveFailed')
    const next = clone()
    const list = (next.airports ?? []).filter((id) => id !== profileId)
    if (enabled) list.push(profileId)
    next.airports = list
    return save(next)
  }

  return {
    state,
    loaded,
    busy,
    lastError,
    settings,
    profileId,
    profileEdits,
    localRuleIdentities,
    editedIdentities,
    refresh,
    save,
    upsertNode,
    upsertGroup,
    renameGroup,
    removeGroup,
    duplicateNode,
    delays,
    delayOf,
    testNode,
    testAll,
    addNodes,
    removeNode,
    setNodeEnabled,
    upsertRule,
    removeRule,
    setRuleEnabled,
    swapRules,
    setEdit,
    removeEdit,
    setTailscaleCoexist,
    airports,
    setAirport
  }
})
