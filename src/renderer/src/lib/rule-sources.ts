import { normalizedRuleType, parseRuleLine, type LocalRule, type LocalState, type RuleEdit, type RuleSource } from '@shared/local'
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
}

export interface RuleSources {
  byRow: Map<MihomoRule, SourceRow>
  inline: InlineRule[]
  hasOverrides: boolean
  matchLine: number
  unconfirmed: (row: MihomoRule) => boolean
}

// Preserve case for process paths, regular expressions and rule-set names.
function key(type: string, payload: string, proxy: string): string {
  const kind = normalizedRuleType(type)
  let value = payload.trim()
  if (kind === 'MATCH') value = ''
  if (['DOMAIN', 'DOMAINSUFFIX', 'DOMAINKEYWORD', 'DOMAINWILDCARD'].includes(kind)) value = value.toLowerCase()
  if ((kind === 'IPCIDR' || kind === 'SRCIPCIDR') && value.includes(':')) {
    const slash = value.indexOf('/')
    if (slash > 0) {
      // The URL parser canonicalizes a valid IPv6 address, including compressed zeroes.
      try {
        const address = new URL(`http://[${value.slice(0, slash)}]/`).hostname
        value = address.slice(1, -1) + value.slice(slash)
      } catch { /* retain the literal value */ }
    }
  }
  return JSON.stringify([kind, value, proxy.trim()])
}

/** Match only the expected position in the original controller array. The table
 * can sort and filter those same rows without changing their source. */
export function resolveRuleSources(state: LocalState, runtime: readonly MihomoRule[]): RuleSources {
  const byRow = new Map<MihomoRule, SourceRow>()
  const localLines = new Map<string, number>()
  const overrides: SourceRow[] = []
  const unmatched = new Set<string>()
  const profile = state.profile?.id
  const edits = new Map((profile ? state.settings.profileEdits[profile] ?? [] : []).map(edit => [edit.id, edit]))
  const count = state.ruleCount ?? 0
  const offset = runtime.length - count
  const canVerify = !state.reloadError && Number.isSafeInteger(count) && count > 0 && offset >= 0
  const enabled = new Set(state.settings.rules.filter(rule => rule.enabled).map(rule => rule.id))
  for (const id of state.skippedRules) enabled.delete(id)

  for (const source of state.ruleSources ?? []) {
    if (source.kind === 'local' && !enabled.has(source.id)) continue
    const entry: SourceRow = { source, edit: edits.get(source.editId) }
    if (source.kind === 'override') overrides.push(entry)
    const parsed = parseRuleLine(source.rule)
    if (!parsed) continue
    const identity = key(parsed.type, parsed.payload, parsed.target)
    const line = offset + source.position
    const row = canVerify && Number.isSafeInteger(source.position) && source.position > 0 && source.position <= count
      ? runtime[line - 1] : undefined
    if (!row || identity !== key(row.type, row.payload, row.proxy)) {
      unmatched.add(identity)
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
  // Stable sort keeps disabled and skipped locals in their saved order. Move
  // actions always use their original index, including while filtering.
  inline.sort((a, b) => (a.line ?? Number.MAX_SAFE_INTEGER) - (b.line ?? Number.MAX_SAFE_INTEGER))
  const matchLine = runtime.findIndex(row => !row.extra?.disabled && normalizedRuleType(row.type) === 'MATCH') + 1
  const unconfirmed = (row: MihomoRule) => unmatched.size > 0 && !byRow.has(row) && unmatched.has(key(row.type, row.payload, row.proxy))
  return { byRow, inline, hasOverrides: overrides.length > 0, matchLine, unconfirmed }
}
