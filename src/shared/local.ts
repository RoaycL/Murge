/**
 * 本地节点与规则: the user's own nodes, rules and edits to subscription
 * rules, kept outside the subscription and re-applied on every config build
 * (src-tauri/src/local_edits.rs owns the semantics).
 */

/** A mihomo proxy map (`name`, `type`, ...), passed through verbatim. */
export type ProxyConfig = Record<string, unknown> & { name: string; type: string }

export interface LocalNode {
  id: string
  enabled: boolean
  config: ProxyConfig
  /** Existing policy groups this node is appended to. */
  groups: string[]
  /** Tailscale only: route `*.ts.net` and the tailnet ranges to this node. */
  tailnetRules: boolean
}

export interface LocalRule {
  id: string
  enabled: boolean
  /** A full rule line, e.g. `DOMAIN-SUFFIX,example.com,Proxy`. */
  rule: string
}

/** One final rule in the active profile, before runtime-only rules are prepended. */
export interface RuleSource {
  position: number
  kind: 'local' | 'override' | 'edited' | 'tailnet' | 'unconfirmed'
  id: string
  name: string
  rule: string
  editId: string
}

export type RuleEditAction = 'disable' | 'retarget' | 'replace'

/** A change to one of the subscription's own rules, matched by content. */
export interface RuleEdit {
  id: string
  /** Controller spelling (`DomainSuffix`) or config keyword. */
  ruleType: string
  payload: string
  target: string
  action: RuleEditAction
  newTarget?: string | null
  replacement?: string | null
}

/** An external policy list (proxy-provider URL) of a local group. */
export interface GroupProvider {
  url: string
  /** Seconds; 0 = only when updated by hand. */
  interval: number
}

/** `smart` needs the Smart kernel; the backend skips it on other kernels. */
export type LocalGroupType = 'select' | 'smart' | 'url-test' | 'fallback' | 'load-balance'

/** A policy group created in the app, appended after the subscription's. */
export interface LocalGroup {
  id: string
  enabled: boolean
  /** The mihomo proxy-group map (`name`, `type`, `proxies`, `include-all-proxies`, `filter`, ...). */
  config: Record<string, unknown> & { name: string; type: LocalGroupType }
  /** Also contain the members of these groups. */
  includeGroups: string[]
  providers: GroupProvider[]
}

export interface LocalSettings {
  nodes: LocalNode[]
  /** Policy groups created in the app. */
  groups: LocalGroup[]
  rules: LocalRule[]
  /** Subscription rule edits, by profile id. */
  profileEdits: Record<string, RuleEdit[]>
  /** Hand tailnet traffic to the official Tailscale client when it runs. */
  tailscaleCoexist: boolean
  /**
   * 机场: ids of subscriptions whose nodes every config build adds as an
   * inline provider named after the subscription (src-tauri/src/airports.rs).
   * Older settings files lack the field.
   */
  airports?: string[]
}

/** Provider names that stand for the active subscription (`use: [当前订阅]`). */
export const ACTIVE_SUBSCRIPTION_PROVIDERS = ['当前订阅', 'current-subscription'] as const

export interface LocalState {
  settings: LocalSettings
  profile: { id: string | null; name: string | null } | null
  /** Policies a rule may target in the active subscription. */
  targets: string[]
  /** Policy groups of the active subscription, then the local ones (`local`). */
  groups: Array<{ name: string; type: string; local?: boolean }>
  warnings: string[]
  staleEdits: string[]
  skippedNodes: string[]
  skippedRules: string[]
  /** Total includes untouched subscription rules, which have no source record. */
  ruleCount?: number
  runtimeRulePrefix?: number
  ruleSources?: RuleSource[]
  skippedGroups?: string[]
  /** Per local node id: groups it should join that the active config lacks. */
  missingGroups?: Record<string, string[]>
  tailscale: { detected: boolean; interface: string | null; active: boolean }
  /** Names of proxies the app injects itself. */
  managedProxies: string[]
  /** Set by a save that passed the core check but the running core did not apply yet. */
  reloadError?: string
}

export const EMPTY_LOCAL_SETTINGS: LocalSettings = {
  nodes: [],
  groups: [],
  rules: [],
  profileEdits: {},
  tailscaleCoexist: true,
  airports: []
}

export const EMPTY_LOCAL_STATE: LocalState = {
  settings: EMPTY_LOCAL_SETTINGS,
  profile: null,
  targets: ['DIRECT', 'REJECT'],
  groups: [],
  warnings: [],
  staleEdits: [],
  skippedNodes: [],
  skippedRules: [],
  tailscale: { detected: false, interface: null, active: false },
  managedProxies: []
}

/**
 * Proxies the app injects itself (HTTPS 解密, Tailscale 共存); never offered
 * as a user target. The Rust service reports the names in `managedProxies`.
 */
export function isManagedProxy(state: Pick<LocalState, 'managedProxies'>, name: string): boolean {
  return state.managedProxies.includes(name)
}

/**
 * Controller rule type (`/rules` → `type`) to config keyword. Logic and
 * sub rules are absent: their controller payload is not the config syntax,
 * so they cannot be edited by content.
 */
export const RULE_TYPE_KEYWORDS: Record<string, string> = {
  Domain: 'DOMAIN',
  DomainSuffix: 'DOMAIN-SUFFIX',
  DomainKeyword: 'DOMAIN-KEYWORD',
  DomainRegex: 'DOMAIN-REGEX',
  DomainWildcard: 'DOMAIN-WILDCARD',
  GeoSite: 'GEOSITE',
  GeoIP: 'GEOIP',
  SrcGeoIP: 'SRC-GEOIP',
  IPASN: 'IP-ASN',
  SrcIPASN: 'SRC-IP-ASN',
  IPCIDR: 'IP-CIDR',
  SrcIPCIDR: 'SRC-IP-CIDR',
  IPSuffix: 'IP-SUFFIX',
  SrcIPSuffix: 'SRC-IP-SUFFIX',
  SrcPort: 'SRC-PORT',
  DstPort: 'DST-PORT',
  InPort: 'IN-PORT',
  InUser: 'IN-USER',
  InName: 'IN-NAME',
  InType: 'IN-TYPE',
  ProcessName: 'PROCESS-NAME',
  ProcessPath: 'PROCESS-PATH',
  ProcessNameRegex: 'PROCESS-NAME-REGEX',
  ProcessPathRegex: 'PROCESS-PATH-REGEX',
  ProcessNameWildcard: 'PROCESS-NAME-WILDCARD',
  ProcessPathWildcard: 'PROCESS-PATH-WILDCARD',
  Match: 'MATCH',
  RuleSet: 'RULE-SET',
  Network: 'NETWORK',
  DSCP: 'DSCP',
  Uid: 'UID'
}

/** The common rule types offered when writing a local rule. */
export const LOCAL_RULE_TYPES = [
  'DOMAIN-SUFFIX',
  'DOMAIN',
  'DOMAIN-KEYWORD',
  'DOMAIN-WILDCARD',
  'DOMAIN-REGEX',
  'GEOSITE',
  'IP-CIDR',
  'IP-CIDR6',
  'GEOIP',
  'IP-ASN',
  'SRC-IP-CIDR',
  'DST-PORT',
  'PROCESS-NAME',
  'PROCESS-PATH',
  'RULE-SET',
  'NETWORK',
  'MATCH'
] as const

/** Types whose `no-resolve` flag matters. */
export const IP_RULE_TYPES = new Set(['IP-CIDR', 'IP-CIDR6', 'GEOIP', 'IP-ASN', 'IP-SUFFIX'])

/** Split a rule line on top-level commas (logic payloads keep theirs). */
export function splitRuleLine(line: string): string[] {
  const fields: string[] = []
  let depth = 0
  let current = ''
  for (const ch of line) {
    if (ch === '(') depth++
    if (ch === ')') depth--
    if (ch === ',' && depth <= 0) {
      fields.push(current.trim())
      current = ''
    } else {
      current += ch
    }
  }
  fields.push(current.trim())
  return fields
}

export interface ParsedRule {
  type: string
  payload: string
  target: string
  noResolve: boolean
}

export function parseRuleLine(line: string): ParsedRule | null {
  const fields = splitRuleLine(line.trim())
  const type = (fields[0] ?? '').toUpperCase()
  if (!type) return null
  if (type === 'MATCH' || type === 'FINAL') {
    return fields[1] ? { type: 'MATCH', payload: '', target: fields[1], noResolve: false } : null
  }
  if (fields.length < 3 || !fields[1] || !fields[2]) return null
  return { type, payload: fields[1], target: fields[2], noResolve: fields.slice(3).some((f) => f.toLowerCase() === 'no-resolve') }
}

export function formatRuleLine(rule: ParsedRule): string {
  if (rule.type === 'MATCH') return `MATCH,${rule.target}`
  const parts = [rule.type, rule.payload.trim(), rule.target]
  if (rule.noResolve && IP_RULE_TYPES.has(rule.type)) parts.push('no-resolve')
  return parts.join(',')
}

export function normalizedRuleType(type: string): string {
  let flat = type.trim().replace(/[-_]/g, '').toUpperCase()
  if (flat === 'IPCIDR6') flat = 'IPCIDR'
  if (flat === 'SRCIPCIDR6') flat = 'SRCIPCIDR'
  if (flat === 'FINAL') flat = 'MATCH'
  if (flat === 'SUBRULE') flat = 'SUBRULES'
  return flat
}

/** Normalized identity of a rule, comparable with a `/rules` row. */
export function ruleIdentity(type: string, payload: string, target: string): string {
  const kind = normalizedRuleType(type)
  let value = payload.trim()
  if (kind === 'MATCH') value = ''
  // Process paths, regular expressions and rule-set names can differ by case.
  if (['DOMAIN', 'DOMAINSUFFIX', 'DOMAINKEYWORD', 'DOMAINWILDCARD'].includes(kind)) value = value.toLowerCase()
  if ((kind === 'IPCIDR' || kind === 'SRCIPCIDR') && value.includes(':')) {
    const slash = value.indexOf('/')
    if (slash > 0) {
      // Canonicalize IPv6 without resolving the address.
      try {
        const address = new URL(`http://[${value.slice(0, slash)}]/`).hostname
        value = address.slice(1, -1) + '/' + value.slice(slash + 1).trim()
      } catch { /* retain the literal value */ }
    }
  }
  return JSON.stringify([kind, value, target.trim()])
}

/** Tailscale's tailnet rules for a node (local_edits.rs `tailnet_rules_for`). */
export function tailnetRulesFor(name: string): string[] {
  return [
    `DOMAIN-SUFFIX,ts.net,${name}`,
    `IP-CIDR,100.64.0.0/10,${name},no-resolve`,
    `IP-CIDR6,fd7a:115c:a1e0::/48,${name},no-resolve`
  ]
}

/** `ts://<name>` must parse as a URL host. */
export function isTailscaleDnsSafeName(name: string): boolean {
  return name.length > 0 && !/[\s/?#@:%[\]]/.test(name)
}

export function newLocalId(): string {
  const random = globalThis.crypto?.randomUUID?.()
  return random ?? `local-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 10)}`
}

/** Deep copy of JSON data; works on Vue reactive proxies (structuredClone does not). */
export function plainClone<T>(value: T): T {
  return JSON.parse(JSON.stringify(value)) as T
}

/** Field index of a rule line's policy (`MATCH,<policy>` or `TYPE,payload,<policy>`). */
function ruleTargetIndex(fields: string[]): number {
  const type = (fields[0] ?? '').toUpperCase()
  return type === 'MATCH' || type === 'FINAL' ? 1 : 2
}

/** The rule line with its policy `from` swapped for `to`; other lines unchanged. */
export function retargetRuleLine(line: string, from: string, to: string): string {
  const fields = splitRuleLine(line.trim())
  const index = ruleTargetIndex(fields)
  if (fields[index] !== from) return line
  fields[index] = to
  return fields.join(',')
}

/**
 * Rename a local policy group and/or change its icon. Everything in the local
 * layer that names the group follows the new name: other local groups'
 * members, nodes that join it or dial through it (`dialer-proxy`), local rules and subscription rule edits of
 * every profile. Returns a new settings object; the input is left untouched.
 */
export function renameLocalGroup(settings: LocalSettings, id: string, name: string, icon: string): LocalSettings {
  const next = plainClone(settings)
  const group = (next.groups ?? []).find((item) => item.id === id)
  if (!group) return next
  const from = group.config.name
  const to = name.trim()
  const url = icon.trim()
  if (url) group.config.icon = url
  else delete group.config.icon
  if (!to || to === from) return next
  group.config.name = to
  const swap = (value: string): string => (value === from ? to : value)
  for (const other of next.groups) {
    if (Array.isArray(other.config.proxies)) other.config.proxies = (other.config.proxies as unknown[]).map((member) => (typeof member === 'string' ? swap(member) : member))
    other.includeGroups = (other.includeGroups ?? []).map(swap)
  }
  for (const node of next.nodes) {
    node.groups = node.groups.map(swap)
    // A node may dial through a policy group (底层代理).
    if (node.config['dialer-proxy'] === from) node.config['dialer-proxy'] = to
  }
  for (const rule of next.rules) rule.rule = retargetRuleLine(rule.rule, from, to)
  for (const edits of Object.values(next.profileEdits)) {
    for (const edit of edits) {
      if (edit.newTarget === from) edit.newTarget = to
      if (edit.replacement) edit.replacement = retargetRuleLine(edit.replacement, from, to)
    }
  }
  return next
}
