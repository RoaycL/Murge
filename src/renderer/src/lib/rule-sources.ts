import { normalizedRuleType, parseRuleLine, ruleIdentity, type LocalRule, type LocalState, type RuleEdit, type RuleSource } from '@shared/local'
import type { MihomoRule } from '@shared/mihomo-api'

interface SourceRow {
  source: RuleSource
  line?: number
  edit?: RuleEdit
}

interface InlineRule {
  rule: LocalRule | RuleSource
  index: number
  line?: number
  edit?: RuleEdit
  coveredBy?: CoveringRule
}

export interface RuleSources {
  byRow: Map<MihomoRule, SourceRow>
  inline: InlineRule[]
  hasOverrides: boolean
  matchLine: number
  unconfirmed: (row: MihomoRule) => boolean
}

interface CoveringRule { line: number; proxy: string }

/** Match neighbours in the visible order, never by an offset in the saved array. */
export function localMoveTargets(visible: readonly InlineRule[], skipped: ReadonlySet<string>) {
  const moves = new Map<string, { up?: string; down?: string }>()
  const last = new Map<string, string>()
  for (const { rule, line } of visible) {
    if (!('enabled' in rule)) continue
    const group = !rule.enabled ? 'disabled' : skipped.has(rule.id) ? 'skipped' : line ? 'confirmed' : 'pending'
    const up = last.get(group)
    if (up) moves.get(up)!.down = rule.id
    moves.set(rule.id, { up })
    last.set(group, rule.id)
  }
  return moves
}

/** Only unconditional domain rules can prove full coverage. Keep the earliest
 * row at each name and compare whole labels, never a substring of the host. */
export function domainCoverage(runtime: readonly MihomoRule[], lines: ReadonlySet<number>): Map<number, CoveringRule> {
  const covered = new Map<number, CoveringRule>()
  const exact = new Map<string, CoveringRule>()
  const suffix = new Map<string, CoveringRule>()
  let remaining = lines.size
  for (let i = 0; i < runtime.length && remaining; i++) {
    const row = runtime[i]
    const line = i + 1
    const wanted = lines.has(line)
    if (wanted) remaining--
    if (row.extra?.disabled) continue
    const type = normalizedRuleType(row.type)
    if (type !== 'DOMAIN' && type !== 'DOMAINSUFFIX') continue
    const host = row.payload.trim().toLowerCase().replace(/\.$/, '')
    if (!host || host.length > 253 || host.startsWith('.') || host.includes('..') || /[?*\s]/.test(host)) continue
    if (wanted) {
      let first = type === 'DOMAIN' ? exact.get(host) : undefined
      for (let name = host; name; ) {
        const candidate = suffix.get(name)
        if (candidate && (!first || candidate.line < first.line)) first = candidate
        const dot = name.indexOf('.')
        if (dot < 0) break
        name = name.slice(dot + 1)
      }
      if (first) covered.set(line, first)
    }
    const index = type === 'DOMAIN' ? exact : suffix
    if (!index.has(host)) index.set(host, { line, proxy: row.proxy })
  }
  return covered
}

/** Match only the expected position in the original controller array. The table
 * can sort and filter those same rows without changing their source. */
export function resolveRuleSources(state: LocalState, runtime: readonly MihomoRule[]): RuleSources {
  const byRow = new Map<MihomoRule, SourceRow>()
  const localLines = new Map<string, number>()
  const overrides: SourceRow[] = []
  const profile = state.profile?.id
  const edits = new Map((profile ? state.settings.profileEdits[profile] ?? [] : []).map(edit => [edit.id, edit]))
  const count = state.ruleCount ?? 0
  const offset = runtime.length - count
  const canVerify = !state.reloadError && Number.isSafeInteger(count) && count > 0 && offset >= 0
    && (state.runtimeRulePrefix === undefined || offset === state.runtimeRulePrefix)
  const hasMetadata = state.ruleCount !== undefined || state.ruleSources !== undefined || state.runtimeRulePrefix !== undefined
  const prefix = new Set(canVerify ? runtime.slice(0, offset) : [])
  let mismatch = hasMetadata && (!canVerify || !state.ruleSources)
  const enabled = new Set(state.settings.rules.filter(rule => rule.enabled).map(rule => rule.id))
  for (const id of state.skippedRules) enabled.delete(id)

  for (const source of state.ruleSources ?? []) {
    if (source.kind === 'local' && !enabled.has(source.id)) continue
    const entry: SourceRow = { source, edit: edits.get(source.editId) }
    if (source.kind === 'override') overrides.push(entry)
    const parsed = parseRuleLine(source.rule)
    if (!parsed) { mismatch = true; continue }
    const identity = ruleIdentity(parsed.type, parsed.payload, parsed.target)
    const line = offset + source.position
    const row = canVerify && Number.isSafeInteger(source.position) && source.position > 0 && source.position <= count
      ? runtime[line - 1] : undefined
    if (!row || identity !== ruleIdentity(row.type, row.payload, row.proxy)) {
      mismatch = true
      continue
    }
    byRow.set(row, entry)
    if (!row.extra?.disabled) {
      entry.line = line
      if (source.kind === 'local') localLines.set(source.id, line)
    }
  }
  const inline: InlineRule[] = state.settings.rules.map((rule, index) => ({ rule, index, line: localLines.get(rule.id) }))
  for (const { source, line, edit } of overrides) inline.push({ rule: source, line, edit, index: -1 })
  // Stable sort keeps disabled and skipped locals in their saved order.
  inline.sort((a, b) => (a.line ?? Number.MAX_SAFE_INTEGER) - (b.line ?? Number.MAX_SAFE_INTEGER))
  const lines = new Set<number>()
  for (const item of inline) if (item.line) lines.add(item.line)
  const covered = domainCoverage(runtime, lines)
  for (const item of inline) if (item.line) item.coveredBy = covered.get(item.line)
  const matchLine = runtime.findIndex(row => !row.extra?.disabled && normalizedRuleType(row.type) === 'MATCH') + 1
  // A failed reload may leave the previous local policy in the runtime. Never
  // treat a different target at a shifted slot as an editable subscription.
  const unconfirmed = (row: MihomoRule) => byRow.has(row)
    ? byRow.get(row)?.source.kind === 'unconfirmed' : mismatch || prefix.has(row)
  return { byRow, inline, hasOverrides: overrides.length > 0, matchLine, unconfirmed }
}
