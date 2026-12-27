import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest'
import { createPinia, setActivePinia } from 'pinia'
import { useRulesStore } from '../src/renderer/src/stores/rules'
import { useLocalStore } from '../src/renderer/src/stores/local'
import { domainCoverage, localMoveTargets, resolveRuleSources } from '../src/renderer/src/lib/rule-sources'
import { EMPTY_LOCAL_STATE, type LocalState, type RuleSource } from '../src/shared/local'
import { ProtocolError, ProtocolErrorCode } from '../src/shared/protocol-errors'
import type { MihomoRulesResponse } from '../src/shared/mihomo-api'

const RULES: MihomoRulesResponse = {
  rules: [
    { index: 0, type: 'DOMAIN-SUFFIX', payload: 'google.com', proxy: '香港 01', size: -1, extra: { hitCount: 3 } },
    { index: 1, type: 'GEOIP', payload: 'CN', proxy: 'DIRECT', size: 80, extra: { hitCount: 12 } },
    { index: 2, type: 'MATCH', payload: '', proxy: '节点选择', size: -1, extra: { hitCount: 7 } },
    { index: 3, type: 'DOMAIN-SUFFIX', payload: 'youtube.com', proxy: '香港 01', size: 12, extra: { hitCount: 1 } }
  ]
}

// No rule reports a hit count: the summary must expose `totalHits === null`.
const RULES_NO_HITS: MihomoRulesResponse = {
  rules: [
    { index: 0, type: 'MATCH', payload: '', proxy: '节点选择', size: 5 }
  ]
}

describe('rules store', () => {
  let getRules: ReturnType<typeof vi.fn>

  beforeEach(() => {
    setActivePinia(createPinia())
    getRules = vi.fn()
    ;(globalThis as unknown as { window: unknown }).window = { desktop: { mihomo: { getRules } } }
  })

  afterEach(() => {
    vi.useRealTimers()
    ;(globalThis as unknown as { window?: unknown }).window = undefined
  })

  it('loads rules and computes hits from extra.hitCount (independent of size)', async () => {
    getRules.mockResolvedValue(RULES)
    const store = useRulesStore()
    await store.load()
    expect(store.status).toBe('ready')
    expect(store.summary.total).toBe(4)
    expect(store.summary.totalHits).toBe(3 + 12 + 7 + 1)
    // Rule-set rules (size -1) contribute 0 to the size total.
    expect(store.summary.totalSize).toBe(80 + 12)
    expect(store.summary.totalSize).not.toBe(store.summary.totalHits)
  })

  it('reports totalHits as null when no rule carries a hit count', async () => {
    getRules.mockResolvedValue(RULES_NO_HITS)
    const store = useRulesStore()
    await store.load()
    expect(store.summary.totalHits).toBeNull()
    expect(store.summary.totalSize).toBe(5)
  })

  it('filters rows by a case-insensitive search', async () => {
    getRules.mockResolvedValue(RULES)
    const store = useRulesStore()
    await store.load()
    store.setSearch('GEoIP')
    expect(store.visibleRows).toHaveLength(1)
    expect(store.visibleRows[0].type).toBe('GEOIP')
    store.setSearch('香港 01')
    expect(store.visibleRows).toHaveLength(2)
  })

  it('numbers by original position independent of controller IDs, search spelling and sort order', async () => {
    getRules.mockResolvedValue({ rules: [
      { ...RULES.rules[0], type: 'DomainSuffix', index: 8 },
      RULES.rules[1],
      { ...RULES.rules[3], index: 0 }
    ] })
    const store = useRulesStore()
    await store.load()
    expect(store.visibleRows.map(row => row.index)).toEqual([8, 1, 0])
    store.setSearch('domain-suffix')
    store.sortBy('hits')
    expect(store.visibleRows.map(row => store.lines.get(row))).toEqual([3, 1])
    store.setSearch('DomainSuffix')
    expect(store.visibleRows.map(row => store.lines.get(row))).toEqual([3, 1])
  })

  it('sorts by the hits column and toggles direction', async () => {
    getRules.mockResolvedValue(RULES)
    const store = useRulesStore()
    await store.load()
    store.sortBy('hits')
    expect(store.sortKey).toBe('hits')
    expect(store.visibleRows[0].extra?.hitCount).toBe(1)
    store.sortBy('hits')
    expect(store.sortDirection).toBe('desc')
    expect(store.visibleRows[0].extra?.hitCount).toBe(12)
  })

  it('sorts alphabetically by payload', async () => {
    getRules.mockResolvedValue(RULES)
    const store = useRulesStore()
    await store.load()
    store.sortBy('payload')
    const payloads = store.visibleRows.map((row) => row.payload)
    expect(payloads).toEqual(['', 'CN', 'google.com', 'youtube.com'])
  })

  it('ignores a stale controller response after a local edit starts a new load', async () => {
    let finish!: (response: MihomoRulesResponse) => void
    getRules.mockReturnValueOnce(new Promise<MihomoRulesResponse>(resolve => { finish = resolve })).mockResolvedValueOnce(RULES)
    const store = useRulesStore()
    const pending = store.load()
    await store.load()
    finish(RULES_NO_HITS)
    await pending
    expect(store.rows).toEqual(RULES.rules)
  })

  it('keeps identical local, override and subscription rows separate after runtime prepends, filtering and sorting', async () => {
    const row = { type: 'Domain', payload: 'example.test', proxy: 'DIRECT', size: -1 }
    getRules.mockResolvedValue({ rules: [
      { ...row, index: 0, payload: 'managed.test' },
      { ...row, index: 1, extra: { hitCount: 3 } },
      { ...row, index: 2, extra: { hitCount: 1 } },
      { ...row, index: 3, extra: { hitCount: 2 } }
    ] })
    const store = useRulesStore()
    await store.load()
    const sources = resolveRuleSources(localState(), store.rows)
    store.setSearch('example')
    store.sortBy('hits')
    expect(store.visibleRows.map(row => sources.byRow.get(row)?.source.kind)).toEqual(['override', undefined, 'local'])
    expect(sources.inline[0]).toMatchObject({ line: 2, rule: { id: 'local' } })
    expect(sources.inline[1]).toMatchObject({ line: 3, edit: { id: 'active-edit', target: 'Proxy' } })
  })

  it('marks the store as error and clears rows when loading fails', async () => {
    getRules.mockRejectedValue(new ProtocolError(ProtocolErrorCode.UPSTREAM_UNREACHABLE, 'down'))
    const store = useRulesStore()
    await store.load()
    expect(store.status).toBe('error')
    expect(store.lastError).toBe('down')
    expect(store.rows).toHaveLength(0)
  })
})

function localState(): LocalState {
  const rule = 'DOMAIN,example.test,DIRECT'
  const source: RuleSource = { kind: 'local', id: 'local', position: 1, name: '', rule, editId: '' }
  return {
    ...EMPTY_LOCAL_STATE,
    profile: { id: 'active', name: 'Active' },
    settings: {
      ...EMPTY_LOCAL_STATE.settings,
      rules: [{ id: 'local', enabled: true, rule }],
      profileEdits: { active: [{
        id: 'active-edit', ruleType: 'Domain', payload: 'example.test', target: 'Proxy', action: 'retarget', newTarget: 'DIRECT'
      }] }
    },
    ruleCount: 3,
    ruleSources: [source, { ...source, kind: 'override', position: 2, id: 'override', name: 'Example', editId: 'active-edit' }]
  }
}

describe('runtime rule verification', () => {
  const row = { index: 0, type: 'Domain', payload: 'example.test', proxy: 'DIRECT', size: -1 }
  const rows = [row, { ...row, index: 1 }, { ...row, index: 2 }]

  it.each([{ type: 'DomainSuffix' }, { payload: 'other.test' }, { proxy: 'REJECT' }])(
    'does not borrow an identical row at a different position when %o differs', change => {
      const wrong = { ...rows[1], ...change }
      const result = resolveRuleSources(localState(), [row, wrong, rows[2]])
      expect(result.byRow.size).toBe(1)
      expect(result.inline[1].line).toBeUndefined()
      expect(result.unconfirmed(row)).toBe(false)
      expect(result.unconfirmed(rows[2])).toBe(true)
    }
  )

  it('normalizes IPv6 CIDRs but keeps case-sensitive payloads distinct', () => {
    const state = localState()
    state.ruleSources![0].rule = 'IP-CIDR6,fd00:0:0::/8,DIRECT,no-resolve'
    state.ruleSources![1].rule = 'RULE-SET,Home,DIRECT'
    const result = resolveRuleSources(state, [
      { ...row, type: 'IPCIDR', payload: 'fd00::/8' },
      { ...rows[1], type: 'RuleSet', payload: 'home' },
      rows[2]
    ])
    expect(result.inline[0].line).toBe(1)
    expect(result.inline[1].line).toBeUndefined()
  })

  it('keeps the old local target read-only when a reload did not apply', () => {
    const state = localState()
    state.ruleSources![0].rule = 'DOMAIN,example.test,REJECT'
    const sources = resolveRuleSources(state, rows)
    expect(sources.unconfirmed(row)).toBe(true)
    expect(sources.byRow.has(row)).toBe(false)
    expect(sources.inline.find(item => item.rule.id === 'local')?.line).toBeUndefined()
  })

  it('requires the declared prefix length even when every row looks identical and protects ambiguous JS rows', () => {
    const state = { ...localState(), runtimeRulePrefix: 1 }
    expect(resolveRuleSources(state, rows).byRow.size).toBe(0)
    const prefix = { ...row, index: 10 }
    state.ruleSources![1].kind = 'unconfirmed'
    const resolved = resolveRuleSources(state, [prefix, ...rows])
    expect(resolved.unconfirmed(prefix)).toBe(true)
    expect(resolved.unconfirmed(rows[1])).toBe(true)
    expect(resolved.unconfirmed(rows[2])).toBe(false)
    expect(resolved.inline[0].line).toBe(2)
    state.runtimeRulePrefix = 0
    expect(resolveRuleSources(state, [prefix, ...rows]).byRow.size).toBe(0)
  })

  it('orders confirmed rules before disabled ones and locates the first enabled MATCH in core order', () => {
    const state = localState()
    state.settings.rules.unshift({ id: 'off', enabled: false, rule: 'MATCH,DIRECT' })
    state.ruleSources![1].position = 3
    const result = resolveRuleSources(state, [
      { ...row, type: 'Match', extra: { disabled: true } },
      row,
      { ...rows[1], type: 'Match', payload: '' },
      rows[2]
    ])
    expect(result.inline.map(item => [item.rule.id, item.line, item.index])).toEqual([
      ['local', 2, 1], ['override', 4, -1], ['off', undefined, 0]
    ])
    expect(result.matchLine).toBe(3)
  })

  it('does not claim a configured row is running after a failed reload, missing metadata or a short snapshot', () => {
    const state = localState()
    for (const result of [
      resolveRuleSources({ ...state, reloadError: 'reload failed' }, rows),
      resolveRuleSources({ ...state, ruleCount: undefined }, rows),
      resolveRuleSources(state, rows.slice(0, 2))
    ]) {
      expect(result.byRow.size).toBe(0)
      expect(result.inline.every(item => !item.line)).toBe(true)
    }
  })

  it('keeps skipped or disabled local rules unconfirmed and only uses edits for the current profile', () => {
    const state = localState()
    state.profile = { id: 'other', name: 'Other' }
    const result = resolveRuleSources({ ...state, skippedRules: ['local'] }, rows)
    expect(result.inline[1].line).toBeUndefined()
    expect(result.inline[0].edit).toBeUndefined()
    state.settings.rules[0].enabled = false
    expect(resolveRuleSources(state, rows).inline[1].line).toBeUndefined()
  })
})

describe('domain coverage in match order', () => {
  const exact = (payload: string, proxy = 'DIRECT') => ({ index: 0, type: 'Domain', payload, proxy, size: -1 })
  const suffix = (payload: string, proxy = 'DIRECT') => ({ ...exact(payload, proxy), type: 'DOMAIN-SUFFIX' })

  it('uses the earliest enabled rule, even with a different target, case and a more specific later suffix', () => {
    const result = domainCoverage([
      { ...suffix('test', 'Disabled'), extra: { disabled: true } },
      suffix('Example.Test'),
      suffix('sub.example.test', 'Proxy'),
      exact('a.sub.EXAMPLE.test', 'Proxy'),
      exact('a.sub.example.test.', 'DIRECT'),
      suffix('example.test', 'DIRECT')
    ], new Set([3, 4, 5, 6]))
    expect([...result.keys()]).toEqual([3, 4, 5, 6])
    for (const entry of result.values()) expect(entry).toEqual({ line: 2, proxy: 'DIRECT' })
  })

  it('respects domain boundaries and never lets an exact match cover a suffix or child', () => {
    const result = domainCoverage([
      exact('example.test', 'First'), exact('EXAMPLE.test'), exact('api.example.test'), suffix('example.test'),
      suffix('otherexample.test'), exact('notexample.test'), suffix('test'), exact('example.test')
    ], new Set([1, 2, 3, 4, 5, 6, 7, 8]))
    expect([...result.entries()]).toEqual([[2, { line: 1, proxy: 'First' }], [8, { line: 1, proxy: 'First' }]])
  })
})

describe('local rule changes', () => {
  const getState = vi.fn()
  const save = vi.fn()
  beforeEach(() => {
    setActivePinia(createPinia())
    vi.stubGlobal('window', { desktop: { local: { getState, save } } })
  })
  afterEach(() => { vi.unstubAllGlobals(); vi.resetAllMocks() })

  it('does not let a late local snapshot replace a newer profile or a successful save', async () => {
    let finish!: (state: LocalState) => void
    const delayed = () => new Promise<LocalState>(resolve => { finish = resolve })
    const current = localState()
    const store = useLocalStore()
    getState.mockImplementationOnce(delayed).mockResolvedValueOnce(current)
    const old = store.refresh()
    await store.refresh()
    finish(EMPTY_LOCAL_STATE)
    await old
    expect(store.profileId).toBe('active')
    getState.mockImplementationOnce(delayed)
    const previous = store.refresh()
    save.mockResolvedValueOnce({ ...current, settings: { ...current.settings, rules: [] } })
    await store.removeRule('local')
    finish(current)
    await previous
    expect(store.settings.rules).toEqual([])
  })

  it('swaps visible peers by ID without disturbing filtered-out, disabled or skipped entries', async () => {
    const state = localState()
    state.settings.rules = ['A', 'B', 'hidden', 'skipped', 'C'].map(id => ({ id, enabled: id !== 'B', rule: 'MATCH,DIRECT' }))
    const visible = state.settings.rules.map((rule, index) => ({
      rule, index, line: ['A', 'hidden', 'C'].includes(rule.id) ? index + 1 : undefined
    })).filter(item => item.rule.id !== 'hidden')
    const moves = localMoveTargets(visible, new Set(['skipped']))
    expect(moves.get('A')?.down).toBe('C')
    expect(moves.get('C')?.up).toBe('A')
    expect(moves.get('B')?.down).toBeUndefined()
    expect(moves.get('skipped')?.up).toBeUndefined()
    const store = useLocalStore()
    store.state = state
    save.mockImplementationOnce(async settings => ({ ...state, settings }))
    await store.swapRules('A', moves.get('A')!.down!)
    expect(store.settings.rules.map(rule => rule.id)).toEqual(['C', 'B', 'hidden', 'skipped', 'A'])
  })

  it('preserves a separate case-sensitive rule-set edit when modifying its lowercase counterpart', async () => {
    const state = localState()
    const upper = { id: 'upper', ruleType: 'RuleSet', payload: 'Ads', target: 'DIRECT', action: 'disable' as const }
    state.settings.profileEdits.active = [upper]
    const store = useLocalStore()
    store.state = state
    save.mockImplementationOnce(async settings => ({ ...state, settings }))
    await store.setEdit({ ...upper, id: 'lower', payload: 'ads' })
    expect(store.profileEdits.map(edit => edit.payload)).toEqual(['Ads', 'ads'])
  })
})
