import type { BrandConfig } from './brand'
import type {
  MihomoConfigSnapshot,
  MihomoConnectionsSnapshot,
  MihomoDelayMap,
  MihomoDelayResult,
  MihomoDnsQueryResult,
  MihomoDnsQueryType,
  MihomoLogMessage,
  MihomoLogsSnapshot,
  MihomoProxiesResponse,
  MihomoProxyProvidersResponse,
  MihomoRuleProvidersResponse,
  MihomoRulesResponse,
  MihomoStreamError
} from './mihomo-api'
import type { ActiveProfileConfigInspection, ConfigEdit, ImportRequest, Profile, ProfileMeta, ProfileProviderCatalog, ProfileProviderContent, ValidationResult } from './profiles'
import type { ServiceUnlockResult } from './unlock'
import type { SubStoreState } from './substore'
import type { KernelManagerState } from './kernel-manager'
import type {
  OverrideInput,
  OverridesSnapshot,
  OverridePreview,
  OverrideValidation,
  OverrideLastKnownGood
} from './overrides'
import type { DnsEnhancement, DnsSnapshot } from './dns'
import type { MitmRequestEntry, MitmState } from './mitm'
import type { LocalSettings, LocalState } from './local'
import type { UiStyle } from './ui-style'
import type { SnifferEnhancement, SnifferSnapshot } from './sniffer'
import type { KernelStatus, OutboundMode, RuntimeSummary, TrafficSample } from './runtime'
import type { SystemProxyStatus } from './system-proxy'
import type { ProxyBypassPolicy } from './proxy-bypass'
import type { StartupStatus } from './startup'
import type { TunStatus } from './tun'
import type { TunConfigModel, TunConfigSnapshot } from './tun-config'
import type { CoreSettings } from './core-settings'
import type { GeodataSettings } from './geodata'
import type { UsageWindow, UsageRanking, UsageHistorySnapshot, UsageRankingEntry, UsageCapacity, UsageBucket } from './usage'
import type { ProcessUsageSnapshot } from './process-usage'
import type { NetworkMetadataProvider, NetworkMetadataSnapshot, NetworkMetadataState } from './network-metadata'
import type { AppInfo } from './app-info'
import type { LanGatewayState, LocalAddress } from './lan'
import type { AppSettings } from './app-settings'
import type { UpdateState } from './updates'
import type { AppLogSnapshot, DiagnosticReport, LogBundleResult } from './diagnostics'
import type { ConfigBackupPreview, ConfigBackupResult } from './config-backup'
import type { WebDavBackupForm, WebDavBackupSecrets, WebDavBackupSettings, WebDavBackupTarget } from './webdav-backup'

/** Folders 更多 › 通用 and the tray's 打开目录 submenu can open. */
export const APP_DIRECTORIES = ['application', 'working', 'kernel', 'logs'] as const
export type AppDirectory = typeof APP_DIRECTORIES[number]

export const IPC = {
  appGetBrand: 'app:get-brand',
  appGetInfo: 'app:get-info',
  appGetProcessIcon: 'app:get-process-icon',
  appGetCachedIcon: 'app:get-cached-icon',
  appListNetworkInterfaces: 'app:list-network-interfaces',
  appListLocalAddresses: 'app:list-local-addresses',
  appOpenDirectory: 'app:open-directory',
  appGetLanGateway: 'lan-gateway:get-state',
  appSetLanGateway: 'lan-gateway:set-enabled',
  diagnosticsCollect: 'diagnostics:collect',
  logsReadApp: 'logs:read-app',
  logsOpenFolder: 'logs:open-folder',
  logsExportBundle: 'logs:export-bundle',
  logsSaveText: 'logs:save-text',
  backupCreate: 'backup:create',
  backupPreview: 'backup:preview',
  backupRestore: 'backup:restore',
  backupWebDavUpload: 'backup:webdav-upload',
  backupWebDavPreview: 'backup:webdav-preview',
  backupWebDavSettings: 'backup:webdav-settings',
  backupWebDavSave: 'backup:webdav-save',
  backupWebDavForget: 'backup:webdav-forget',
  appNavigateEvent: 'app:navigate-event',
  kernelGetStatus: 'kernel:get-status',
  kernelStart: 'kernel:start',
  kernelStop: 'kernel:stop',
  coreRecoveryGetInstallFailure: 'core-recovery:get-install-failure',
  coreRecoveryRetry: 'core-recovery:retry',
  coreRecoveryRepair: 'core-recovery:repair',
  kernelManagerGetState: 'kernel-manager:get-state',
  kernelManagerSetEnabled: 'kernel-manager:set-enabled',
  kernelManagerSetChannel: 'kernel-manager:set-channel',
  kernelManagerListVersions: 'kernel-manager:list-versions',
  kernelManagerInstall: 'kernel-manager:install',
  kernelManagerStateEvent: 'kernel-manager:state-event',
  runtimeGetSummary: 'runtime:get-summary',
  runtimeGetExternalIp: 'runtime:get-external-ip',
  mihomoGetConfig: 'mihomo:get-config',
  mihomoPatchConfig: 'mihomo:patch-config',
  mihomoGetProxies: 'mihomo:get-proxies',
  mihomoInternetLatency: 'mihomo:internet-latency',
  unlockTestAll: 'network:unlock-test-all',
  unlockTestOne: 'network:unlock-test-one',
  bandwidthTest: 'network:bandwidth-test',
  mihomoSelectProxy: 'mihomo:select-proxy',
  mihomoGetRules: 'mihomo:get-rules',
  mihomoGetProxyProviders: 'mihomo:get-proxy-providers',
  mihomoRefreshProxyProvider: 'mihomo:refresh-proxy-provider',
  mihomoHealthCheckProxyProvider: 'mihomo:health-check-proxy-provider',
  mihomoGetRuleProviders: 'mihomo:get-rule-providers',
  mihomoRefreshRuleProvider: 'mihomo:refresh-rule-provider',
  mihomoUpgradeGeo: 'mihomo:upgrade-geo',
  mihomoDelayTest: 'mihomo:delay-test',
  mihomoGroupMemberDelayTest: 'mihomo:group-member-delay-test',
  mihomoGroupDelayTest: 'mihomo:group-delay-test',
  mihomoGetConnections: 'mihomo:get-connections',
  mihomoCloseConnection: 'mihomo:close-connection',
  mihomoDnsQuery: 'mihomo:dns-query',
  mihomoFlushDnsCache: 'mihomo:flush-dns-cache',
  mihomoFlushFakeIpCache: 'mihomo:flush-fakeip-cache',
  mihomoLogsSnapshot: 'mihomo:logs-snapshot',
  mihomoClearLogs: 'mihomo:clear-logs',
  mihomoTrafficEvent: 'mihomo:traffic-event',
  mihomoConnectionsEvent: 'mihomo:connections-event',
  mihomoLogEvent: 'mihomo:log-event',
  mihomoStreamErrorEvent: 'mihomo:stream-error-event',
  mihomoModeChangedEvent: 'mihomo:mode-changed-event',
  profilesList: 'profiles:list',
  profilesGetActiveGroupOrder: 'profiles:get-active-group-order',
  profilesGetActiveProviderCatalog: 'profiles:get-active-provider-catalog',
  profilesGetProviderContent: 'profiles:get-provider-content',
  profilesInspectActiveConfig: 'profiles:inspect-active-config',
  profilesGet: 'profiles:get',
  profilesOpenFile: 'profiles:open-file',
  profilesPickEditor: 'profiles:pick-editor',
  profilesReadExternal: 'profiles:read-external',
  profilesImport: 'profiles:import',
  profilesImportFromUrl: 'profiles:import-from-url',
  profilesUpdateFromSource: 'profiles:update-from-source',
  profilesActivate: 'profiles:activate',
  profilesDelete: 'profiles:delete',
  profilesRename: 'profiles:rename',
  profilesEditDocument: 'profiles:edit-document',
  profilesReplaceDocument: 'profiles:replace-document',
  profilesGetSourceUrl: 'profiles:get-source-url',
  profilesSetSourceUrl: 'profiles:set-source-url',
  profilesValidate: 'profiles:validate',
  kernelStatusEvent: 'kernel:status-event',
  systemProxyGetStatus: 'system-proxy:get-status',
  systemProxyEnable: 'system-proxy:enable',
  systemProxyDisable: 'system-proxy:disable',
  systemProxyStatusEvent: 'system-proxy:status-event',
  systemProxyGetProxyBypass: 'system-proxy:get-proxy-bypass',
  systemProxySetProxyBypass: 'system-proxy:set-proxy-bypass',
  systemProxyPreviewProxyBypass: 'system-proxy:preview-proxy-bypass',
  startupGetStatus: 'startup:get-status',
  startupSetEnabled: 'startup:set-enabled',
  appSettingsGet: 'app-settings:get',
  appSettingsSet: 'app-settings:set',
  uiStyleGet: 'ui-style:get',
  uiStyleSet: 'ui-style:set',
  subStoreGetState: 'substore:get-state',
  subStoreEnsureRunning: 'substore:ensure-running',
  subStoreStop: 'substore:stop',
  subStoreCheckUpdate: 'substore:check-update',
  subStoreOpenExternal: 'substore:open-external',
  overridesList: 'overrides:list',
  overridesCreate: 'overrides:create',
  overridesUpdate: 'overrides:update',
  overridesRemove: 'overrides:remove',
  overridesSetEnabled: 'overrides:set-enabled',
  overridesMove: 'overrides:move',
  overridesPreview: 'overrides:preview',
  overridesValidate: 'overrides:validate',
  overridesLastKnownGood: 'overrides:last-known-good',
  overridesResetToLastGood: 'overrides:reset-to-last-good',
  localGetState: 'local:get-state',
  localSave: 'local:save',
  localNodeDelay: 'local:node-delay',
  mitmGetState: 'mitm:get-state',
  mitmSetEnabled: 'mitm:set-enabled',
  mitmSetRewriteEnabled: 'mitm:set-rewrite-enabled',
  mitmSetSkipVerify: 'mitm:set-skip-verify',
  mitmSetHttp2: 'mitm:set-http2',
  mitmSetBlockQuic: 'mitm:set-block-quic',
  mitmSetHostnames: 'mitm:set-hostnames',
  mitmSetLocalModule: 'mitm:set-local-module',
  mitmGenerateCa: 'mitm:generate-ca',
  mitmInstallCa: 'mitm:install-ca',
  mitmUninstallCa: 'mitm:uninstall-ca',
  mitmDeleteCa: 'mitm:delete-ca',
  mitmExportCa: 'mitm:export-ca',
  mitmAddModule: 'mitm:add-module',
  mitmUpdateModule: 'mitm:update-module',
  mitmUpdateScript: 'mitm:update-script',
  mitmRemoveModule: 'mitm:remove-module',
  mitmSetModuleEnabled: 'mitm:set-module-enabled',
  mitmSetModuleArguments: 'mitm:set-module-arguments',
  mitmClearScriptStore: 'mitm:clear-script-store',
  mitmRecentRequests: 'mitm:recent-requests',
  mitmClearRequests: 'mitm:clear-requests',
  dnsGet: 'dns:get',
  dnsSet: 'dns:set',
  dnsPreview: 'dns:preview',
  snifferGet: 'sniffer:get',
  snifferSet: 'sniffer:set',
  snifferPreview: 'sniffer:preview',
  updatesGetState: 'updates:get-state',
  updatesCheck: 'updates:check',
  updatesDownload: 'updates:download',
  updatesInstall: 'updates:install',
  updatesStateEvent: 'updates:state-event',
  tunGetStatus: 'tun:get-status',
  tunEnable: 'tun:enable',
  tunDisable: 'tun:disable',
  tunStatusEvent: 'tun:status-event',
  tunConfigGet: 'tun-config:get',
  tunConfigSet: 'tun-config:set',
  tunConfigPreview: 'tun-config:preview',
  coreSettingsGet: 'core-settings:get',
  coreSettingsSet: 'core-settings:set',
  coreSettingsPreview: 'core-settings:preview',
  geodataSettingsGet: 'geodata-settings:get',
  geodataSettingsSet: 'geodata-settings:set',
  geodataSettingsPreview: 'geodata-settings:preview',
  usageHistoryGetWindow: 'usage-history:get-window',
  usageHistoryRank: 'usage-history:rank',
  usageHistoryProcessRanking: 'usage-history:process-ranking',
  usageHistoryClear: 'usage-history:clear',
  usageHistoryGetCapacity: 'usage-history:get-capacity',
  usageHistoryHourly: 'usage-history:hourly',
  networkMetadataGetProviders: 'network-metadata:get-providers',
  networkMetadataGetState: 'network-metadata:get-state',
  networkMetadataSelectProvider: 'network-metadata:select-provider',
  networkMetadataResolve: 'network-metadata:resolve',
  networkMetadataResolveAll: 'network-metadata:resolve-all'
} as const

/** Completed attempts report both stages, even when one or both failed. */
export interface CoreRecoveryResult {
  service:
    | { state: 'skipped' }
    | { state: 'installed' }
    | { state: 'previousRunning' | 'failed' | 'busy' | 'cancelled' | 'unconfirmed'; message: string }
  kernel: KernelStatus
}

export interface DesktopApi {
  app: {
    getBrand(): Promise<BrandConfig>
    getInfo(): Promise<AppInfo>
    getProcessIcon(path: string): Promise<string | null>
    /** Persistent stale-if-error cache for HTTPS policy icons. */
    getCachedIcon(cacheKey: string, url?: string, refresh?: boolean): Promise<string | null>
    /** Active host interfaces available for mihomo `interface-name`. */
    listNetworkInterfaces(): Promise<string[]>
    /** This host's IPv4 addresses; `lan` marks the ones other LAN devices can dial. */
    listLocalAddresses(): Promise<LocalAddress[]>
    /** 网关模式: Windows IPv4 forwarding on the LAN and TUN adapters. */
    getLanGateway(): Promise<LanGatewayState>
    /** `device` is the TUN adapter name, used only by the UAC fallback. */
    setLanGateway(enabled: boolean, device: string): Promise<LanGatewayState>
    /** Open an app folder in the system file manager (same set as the tray's 打开目录). */
    openDirectory(directory: AppDirectory): Promise<void>
    /** Main-process requests such as notification clicks navigate an existing window. */
    onNavigate(listener: (path: string) => void): () => void
  }
  diagnostics: {
    /** User-triggered, local-only report with no raw logs or configuration. */
    collect(): Promise<DiagnosticReport>
  }
  logs: {
    /** The newest app-log entries (re-redacted) and the module names seen. */
    readApp(): Promise<AppLogSnapshot>
    /** Open the log directory in the system file manager. */
    openFolder(): Promise<void>
    /** Zip recent logs + the diagnostic report behind a save dialog. */
    exportBundle(): Promise<LogBundleResult>
    /** Save renderer-built text (日志 / 诊断) behind a native save dialog. */
    saveText(fileName: string, contents: string): Promise<LogBundleResult>
  }
  backup: {
    create(password: string): Promise<ConfigBackupResult>
    preview(password: string): Promise<ConfigBackupPreview | null>
    restore(token: string): Promise<void>
    /** `password: null` uses the saved archive passphrase. */
    webdavUpload(target: WebDavBackupTarget, password: string | null): Promise<ConfigBackupResult>
    webdavPreview(target: WebDavBackupTarget, password: string | null): Promise<ConfigBackupPreview>
    /** `null` outside the installed app. */
    webdavSettings(): Promise<WebDavBackupSettings | null>
    webdavSave(form: WebDavBackupForm, secrets: WebDavBackupSecrets): Promise<WebDavBackupSettings>
    webdavForget(): Promise<WebDavBackupSettings>
  }
  kernel: {
    getStatus(): Promise<KernelStatus>
    start(): Promise<KernelStatus>
    stop(): Promise<KernelStatus>
    onStatus(listener: (status: KernelStatus) => void): () => void
  }
  coreRecovery: {
    /** Why the last service installation failed; null when it succeeded. */
    getInstallFailure(): Promise<string | null>
    /** Start the core and bring back the wanted system proxy / TUN state. */
    retry(): Promise<CoreRecoveryResult>
    /** Reinstall the privileged service (UAC prompt), then start the core. */
    repair(): Promise<CoreRecoveryResult>
  }
  kernelManager: {
    getState(): Promise<KernelManagerState>
    setEnabled(enabled: boolean): Promise<KernelManagerState>
    setChannel(channel: KernelManagerState['channel']): Promise<KernelManagerState>
    listVersions(): Promise<KernelManagerState>
    install(version: string): Promise<KernelManagerState>
    onState(listener: (state: KernelManagerState) => void): () => void
  }
  runtime: {
    getSummary(): Promise<RuntimeSummary>
    getExternalIp(): Promise<string | null>
  }
  mihomo: {
    getConfig(): Promise<MihomoConfigSnapshot>
    patchConfig(patch: Partial<MihomoConfigSnapshot>): Promise<void>
    getProxies(): Promise<MihomoProxiesResponse>
    /** One INTERNET-latency sample (gateway/dns/proxy RTTs; null per failed slot). */
    internetLatency(): Promise<{ gatewayMs: number | null; dnsMs: number | null; proxyMs: number | null; proxyNode: string | null; gatewayIp?: string | null; directMs?: number | null }>
    selectProxy(group: string, name: string): Promise<void>
    getRules(): Promise<MihomoRulesResponse>
    getProxyProviders(): Promise<MihomoProxyProvidersResponse>
    refreshProxyProvider(name: string): Promise<void>
    healthCheckProxyProvider(name: string): Promise<void>
    getRuleProviders(): Promise<MihomoRuleProvidersResponse>
    refreshRuleProvider(name: string): Promise<void>
    /** Ask the kernel to re-download every geo database (POST /upgrade/geo). */
    upgradeGeo(): Promise<void>
    delayTest(name: string, opts?: { timeout?: number }): Promise<MihomoDelayResult>
    groupMemberDelayTest(group: string, name: string, opts?: { timeout?: number }): Promise<MihomoDelayResult>
    groupDelayTest(name: string, opts?: { timeout?: number }): Promise<MihomoDelayMap>
    getConnections(): Promise<MihomoConnectionsSnapshot>
    closeConnection(id: string): Promise<void>
    dnsQuery(name: string, type: MihomoDnsQueryType): Promise<MihomoDnsQueryResult>
    flushDnsCache(): Promise<void>
    flushFakeIpCache(): Promise<void>
    onTraffic(listener: (sample: TrafficSample) => void): () => void
    onConnections(listener: (snapshot: MihomoConnectionsSnapshot) => void): () => void
    onLogs(listener: (message: MihomoLogMessage) => void): () => void
    onStreamError(listener: (error: MihomoStreamError) => void): () => void
    /** The outbound mode was switched outside the window (tray menu). */
    onModeChanged(listener: (mode: OutboundMode) => void): () => void
    /** Retained kernel-log history past `afterSeq` (0 = everything retained). */
    logsSnapshot(afterSeq?: number): Promise<MihomoLogsSnapshot>
    /** Drop retained history and return the last sequence included in the clear. */
    clearLogs(): Promise<number>
  }
  profiles: {
    /** Ordered proxy-group names from the ACTIVE profile document (config order). */
    getActiveGroupOrder(): Promise<string[]>
    /** `proxy-providers`/`rule-providers` declarations from the ACTIVE profile document. */
    getActiveProviderCatalog(): Promise<ProfileProviderCatalog>
    /** Actual cached/inline contents materialized by the privileged mihomo host. */
    getProviderContent(kind: 'proxy' | 'rule', name: string): Promise<ProfileProviderContent>
    /** Stored profile versus the exact safe runtime document the app would materialize now. */
    inspectActiveConfig(): Promise<ActiveProfileConfigInspection>
    list(): Promise<ProfileMeta[]>
    get(id: string): Promise<Profile>
    /** 打开文件: open a working copy of the YAML in the chosen editor (or the system default app). */
    openFile(id: string): Promise<{ keptUnapplied: boolean }>
    /** The working copy as the editor last saved it; `null` when there is none. */
    readExternal(id: string): Promise<string | null>
    /** Native picker for the editor program; `null` when cancelled. */
    pickEditor(): Promise<string | null>
    import(request: ImportRequest): Promise<ProfileMeta>
    importFromUrl(name: string, url: string, activate?: boolean): Promise<ProfileMeta>
    updateFromSource(id: string): Promise<ProfileMeta>
    activate(id: string): Promise<ProfileMeta>
    delete(id: string): Promise<void>
    rename(id: string, name: string): Promise<ProfileMeta>
    editDocument(id: string, edits: ConfigEdit[]): Promise<ProfileMeta>
    replaceDocument(id: string, document: string): Promise<ProfileMeta>
    getSourceUrl(id: string): Promise<string | null>
    setSourceUrl(id: string, url: string): Promise<ProfileMeta>
    validate(document: string): Promise<ValidationResult>
  }
  systemProxy: {
    getStatus(): Promise<SystemProxyStatus>
    enable(): Promise<SystemProxyStatus>
    disable(): Promise<SystemProxyStatus>
    onStatus(listener: (status: SystemProxyStatus) => void): () => void
    getProxyBypass(): Promise<ProxyBypassPolicy>
    setProxyBypass(input: ProxyBypassPolicy): Promise<ProxyBypassPolicy>
    previewProxyBypass(input: ProxyBypassPolicy): Promise<string>
  }
  startup: {
    getStatus(): Promise<StartupStatus>
    setEnabled(enabled: boolean): Promise<StartupStatus>
  }
  unlock: {
    /** Test every preset service (AI / streaming / others) concurrently. */
    testAll(): Promise<ServiceUnlockResult[]>
    /** Re-test one preset service (row-level refresh). */
    testOne(name: string): Promise<ServiceUnlockResult>
  }
  bandwidth: {
    /** One download + upload burst through the live mixed port (null per failed direction). */
    test(): Promise<{ downMbps: number | null; upMbps: number | null; testedAt: number }>
  }
  appSettings: {
    get(): Promise<AppSettings>
    set(patch: Partial<AppSettings>): Promise<AppSettings>
  }
  /** 自定义界面样式（字体、强调色、字号、自定义 CSS）。 */
  uiStyle: {
    get(): Promise<UiStyle>
    set(patch: Partial<UiStyle>): Promise<UiStyle>
  }
  subStore: {
    getState(): Promise<SubStoreState>
    ensureRunning(): Promise<SubStoreState>
    stop(): Promise<SubStoreState>
    checkUpdate(): Promise<SubStoreState>
    openExternal(url: string): Promise<void>
  }
  overrides: {
    list(): Promise<OverridesSnapshot>
    create(input: OverrideInput): Promise<OverridesSnapshot>
    update(id: string, input: OverrideInput): Promise<OverridesSnapshot>
    remove(id: string): Promise<OverridesSnapshot>
    setEnabled(id: string, enabled: boolean): Promise<OverridesSnapshot>
    move(id: string, direction: 'up' | 'down'): Promise<OverridesSnapshot>
    preview(): Promise<OverridePreview>
    validate(): Promise<OverrideValidation>
    lastKnownGood(): Promise<OverrideLastKnownGood | null>
    resetToLastGood(): Promise<OverridesSnapshot>
  }
  /** 本地节点与规则 (src-tauri/src/local_edits.rs). */
  local: {
    getState(): Promise<LocalState>
    save(settings: LocalSettings): Promise<LocalState>
    /** Latency of a local node; a Tailscale node without an exit node measures its control server. */
    nodeDelay(name: string): Promise<MihomoDelayResult & { kind: 'proxy' | 'control'; via: string }>
  }
  mitm: {
    getState(): Promise<MitmState>
    setEnabled(enabled: boolean): Promise<void>
    setRewriteEnabled(enabled: boolean): Promise<void>
    setSkipVerify(skip: boolean): Promise<void>
    setHttp2(enabled: boolean): Promise<void>
    setBlockQuic(enabled: boolean): Promise<void>
    setHostnames(hostnames: string[], disabled?: string[]): Promise<void>
    setLocalModule(content: string): Promise<void>
    generateCa(): Promise<void>
    installCa(): Promise<void>
    uninstallCa(): Promise<void>
    deleteCa(): Promise<void>
    exportCa(): Promise<{ saved: boolean }>
    addModule(url: string): Promise<void>
    updateModule(id: string): Promise<void>
    /** Re-download one module script (外部资源). */
    updateScript(url: string): Promise<void>
    removeModule(id: string): Promise<void>
    setModuleEnabled(id: string, enabled: boolean): Promise<void>
    setModuleArguments(id: string, args: Record<string, string>): Promise<void>
    clearScriptStore(): Promise<void>
    recentRequests(): Promise<MitmRequestEntry[]>
    clearRequests(): Promise<void>
  }
  dns: {
    get(): Promise<DnsSnapshot>
    set(input: DnsEnhancement): Promise<DnsSnapshot>
    preview(input: DnsEnhancement): Promise<string>
  }
  sniffer: {
    get(): Promise<SnifferSnapshot>
    set(input: SnifferEnhancement): Promise<SnifferSnapshot>
    preview(input: SnifferEnhancement): Promise<string>
  }
  updates: {
    getState(): Promise<UpdateState>
    check(): Promise<UpdateState>
    download(): Promise<void>
    install(): void
    onState(listener: (state: UpdateState) => void): () => void
  }
  tun: {
    getStatus(): Promise<TunStatus>
    enable(): Promise<TunStatus>
    disable(): Promise<TunStatus>
    onStatus(listener: (status: TunStatus) => void): () => void
  }
  tunConfig: {
    get(): Promise<TunConfigSnapshot>
    set(input: TunConfigModel): Promise<TunConfigSnapshot>
    preview(input: TunConfigModel): Promise<string>
  }
  core: {
    get(): Promise<CoreSettings>
    set(input: CoreSettings): Promise<CoreSettings>
    preview(input: CoreSettings): Promise<string>
  }
  geodata: {
    get(): Promise<GeodataSettings>
    set(input: GeodataSettings): Promise<GeodataSettings>
    preview(input: GeodataSettings): Promise<string>
  }
  usageHistory: {
    getWindow(window: UsageWindow): Promise<UsageHistorySnapshot>
    rank(window: UsageWindow, ranking: UsageRanking, limit?: number): Promise<UsageRankingEntry[]>
    processRanking(window: UsageWindow): Promise<ProcessUsageSnapshot>
    clear(): Promise<void>
    getCapacity(): Promise<UsageCapacity>
    /** Raw hourly buckets from `since` (epoch ms) on, oldest first. */
    hourly(since: number): Promise<UsageBucket[]>
  }
  networkMetadata: {
    getProviders(): Promise<NetworkMetadataProvider[]>
    getState(): Promise<NetworkMetadataState>
    selectProvider(id: string): Promise<NetworkMetadataState>
    resolve(force?: boolean): Promise<NetworkMetadataState>
    resolveAll(force?: boolean): Promise<NetworkMetadataSnapshot>
  }
}
