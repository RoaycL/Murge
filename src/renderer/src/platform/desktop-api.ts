import { invoke as tauriInvoke } from '@tauri-apps/api/core'
import { listen as tauriListen, type UnlistenFn } from '@tauri-apps/api/event'
import { IPC, type DesktopApi } from '@shared/ipc'
import { decodeProtocolError } from '@shared/protocol-errors'

type Channel = (typeof IPC)[keyof typeof IPC]
type EventChannel = Extract<Channel, `${string}-event`>

async function invoke<T>(channel: Exclude<Channel, EventChannel>, ...payload: unknown[]): Promise<T> {
  try {
    return await tauriInvoke<T>('desktop_ipc', { channel, payload })
  } catch (error) {
    const message = error instanceof Error ? error.message : String(error)
    throw decodeProtocolError(message) ?? error
  }
}

// Vue disposes synchronously even when Tauri is still registering the listener.
function listen<T>(channel: EventChannel, listener: (value: T) => void): UnlistenFn {
  let disposed = false
  const subscription = tauriListen<T>(channel, ({ payload }) => {
    if (!disposed) listener(payload)
  }).catch(() => {
    console.error(`[desktop] failed to subscribe to ${channel}`)
    return undefined
  })
  return () => {
    if (disposed) return
    disposed = true
    // The Tauri callback may actually return a promise despite its void type.
    void subscription.then((stop) => stop?.()).catch(() => {
      console.error(`[desktop] failed to unsubscribe from ${channel}`)
    })
  }
}

/** The typed surface is the executable bridge; there is no generated copy. */
export function createDesktopApi(): DesktopApi {
  return {
    app: {
      getBrand: () => invoke(IPC.appGetBrand),
      getInfo: () => invoke(IPC.appGetInfo),
      getProcessIcon: (path) => invoke(IPC.appGetProcessIcon, path),
      getCachedIcon: (cacheKey, url, refresh) => invoke(IPC.appGetCachedIcon, cacheKey, url, refresh),
      listNetworkInterfaces: () => invoke(IPC.appListNetworkInterfaces),
      listLocalAddresses: () => invoke(IPC.appListLocalAddresses),
      getLanGateway: () => invoke(IPC.appGetLanGateway),
      setLanGateway: (enabled, device) => invoke(IPC.appSetLanGateway, enabled, device),
      openDirectory: (directory) => invoke(IPC.appOpenDirectory, directory),
      onNavigate: (listener) => listen(IPC.appNavigateEvent, listener)
    },
    diagnostics: {
      collect: () => invoke(IPC.diagnosticsCollect)
    },
    logs: {
      readApp: () => invoke(IPC.logsReadApp),
      openFolder: () => invoke(IPC.logsOpenFolder),
      exportBundle: () => invoke(IPC.logsExportBundle),
      saveText: (fileName, contents) => invoke(IPC.logsSaveText, fileName, contents)
    },
    backup: {
      create: (password) => invoke(IPC.backupCreate, password),
      preview: (password) => invoke(IPC.backupPreview, password),
      restore: (token) => invoke(IPC.backupRestore, token),
      webdavUpload: (target, password) => invoke(IPC.backupWebDavUpload, target, password),
      webdavPreview: (target, password) => invoke(IPC.backupWebDavPreview, target, password),
      webdavSettings: () => invoke(IPC.backupWebDavSettings),
      webdavSave: (form, secrets) => invoke(IPC.backupWebDavSave, form, secrets),
      webdavForget: () => invoke(IPC.backupWebDavForget)
    },
    kernel: {
      getStatus: () => invoke(IPC.kernelGetStatus),
      start: () => invoke(IPC.kernelStart),
      stop: () => invoke(IPC.kernelStop),
      onStatus: (listener) => listen(IPC.kernelStatusEvent, listener)
    },
    coreRecovery: {
      getInstallFailure: () => invoke(IPC.coreRecoveryGetInstallFailure),
      retry: () => invoke(IPC.coreRecoveryRetry),
      repair: () => invoke(IPC.coreRecoveryRepair)
    },
    kernelManager: {
      getState: () => invoke(IPC.kernelManagerGetState),
      setEnabled: (enabled) => invoke(IPC.kernelManagerSetEnabled, enabled),
      setChannel: (channel) => invoke(IPC.kernelManagerSetChannel, channel),
      listVersions: () => invoke(IPC.kernelManagerListVersions),
      install: (version) => invoke(IPC.kernelManagerInstall, version),
      onState: (listener) => listen(IPC.kernelManagerStateEvent, listener)
    },
    runtime: {
      getSummary: () => invoke(IPC.runtimeGetSummary),
      getExternalIp: () => invoke(IPC.runtimeGetExternalIp)
    },
    mihomo: {
      getConfig: () => invoke(IPC.mihomoGetConfig),
      patchConfig: (patch) => invoke(IPC.mihomoPatchConfig, patch),
      getProxies: () => invoke(IPC.mihomoGetProxies),
      internetLatency: () => invoke(IPC.mihomoInternetLatency),
      selectProxy: (group, name) => invoke(IPC.mihomoSelectProxy, group, name),
      getRules: () => invoke(IPC.mihomoGetRules),
      getProxyProviders: () => invoke(IPC.mihomoGetProxyProviders),
      refreshProxyProvider: (name) => invoke(IPC.mihomoRefreshProxyProvider, name),
      healthCheckProxyProvider: (name) => invoke(IPC.mihomoHealthCheckProxyProvider, name),
      getRuleProviders: () => invoke(IPC.mihomoGetRuleProviders),
      refreshRuleProvider: (name) => invoke(IPC.mihomoRefreshRuleProvider, name),
      upgradeGeo: () => invoke(IPC.mihomoUpgradeGeo),
      delayTest: (name, opts) => invoke(IPC.mihomoDelayTest, name, opts),
      groupMemberDelayTest: (group, name, opts) => invoke(IPC.mihomoGroupMemberDelayTest, group, name, opts),
      groupDelayTest: (name, opts) => invoke(IPC.mihomoGroupDelayTest, name, opts),
      getConnections: () => invoke(IPC.mihomoGetConnections),
      closeConnection: (id) => invoke(IPC.mihomoCloseConnection, id),
      dnsQuery: (name, type) => invoke(IPC.mihomoDnsQuery, name, type),
      flushDnsCache: () => invoke(IPC.mihomoFlushDnsCache),
      flushFakeIpCache: () => invoke(IPC.mihomoFlushFakeIpCache),
      logsSnapshot: (afterSeq) => invoke(IPC.mihomoLogsSnapshot, afterSeq),
      clearLogs: () => invoke(IPC.mihomoClearLogs),
      onTraffic: (listener) => listen(IPC.mihomoTrafficEvent, listener),
      onConnections: (listener) => listen(IPC.mihomoConnectionsEvent, listener),
      onLogs: (listener) => listen(IPC.mihomoLogEvent, listener),
      onStreamError: (listener) => listen(IPC.mihomoStreamErrorEvent, listener),
      onModeChanged: (listener) => listen(IPC.mihomoModeChangedEvent, listener)
    },
    profiles: {
      getActiveGroupOrder: () => invoke(IPC.profilesGetActiveGroupOrder),
      getActiveProviderCatalog: () => invoke(IPC.profilesGetActiveProviderCatalog),
      getProviderContent: (kind, name) => invoke(IPC.profilesGetProviderContent, kind, name),
      inspectActiveConfig: () => invoke(IPC.profilesInspectActiveConfig),
      list: () => invoke(IPC.profilesList),
      get: (id) => invoke(IPC.profilesGet, id),
      openFile: (id) => invoke(IPC.profilesOpenFile, id),
      pickEditor: () => invoke(IPC.profilesPickEditor),
      readExternal: (id) => invoke(IPC.profilesReadExternal, id),
      import: (request) => invoke(IPC.profilesImport, request),
      importFromUrl: (name, url, activate) => invoke(IPC.profilesImportFromUrl, name, url, activate),
      updateFromSource: (id) => invoke(IPC.profilesUpdateFromSource, id),
      activate: (id) => invoke(IPC.profilesActivate, id),
      delete: (id) => invoke(IPC.profilesDelete, id),
      rename: (id, name) => invoke(IPC.profilesRename, id, name),
      editDocument: (id, edits) => invoke(IPC.profilesEditDocument, id, edits),
      replaceDocument: (id, document) => invoke(IPC.profilesReplaceDocument, id, document),
      getSourceUrl: (id) => invoke(IPC.profilesGetSourceUrl, id),
      setSourceUrl: (id, url) => invoke(IPC.profilesSetSourceUrl, id, url),
      validate: (document) => invoke(IPC.profilesValidate, document)
    },
    systemProxy: {
      getStatus: () => invoke(IPC.systemProxyGetStatus),
      enable: () => invoke(IPC.systemProxyEnable),
      disable: () => invoke(IPC.systemProxyDisable),
      onStatus: (listener) => listen(IPC.systemProxyStatusEvent, listener),
      getProxyBypass: () => invoke(IPC.systemProxyGetProxyBypass),
      setProxyBypass: (input) => invoke(IPC.systemProxySetProxyBypass, input),
      previewProxyBypass: (input) => invoke(IPC.systemProxyPreviewProxyBypass, input)
    },
    startup: {
      getStatus: () => invoke(IPC.startupGetStatus),
      setEnabled: (enabled) => invoke(IPC.startupSetEnabled, enabled)
    },
    unlock: {
      testAll: () => invoke(IPC.unlockTestAll),
      testOne: (name) => invoke(IPC.unlockTestOne, name)
    },
    bandwidth: {
      test: () => invoke(IPC.bandwidthTest)
    },
    appSettings: {
      get: () => invoke(IPC.appSettingsGet),
      set: (patch) => invoke(IPC.appSettingsSet, patch)
    },
    uiStyle: {
      get: () => invoke(IPC.uiStyleGet),
      set: (patch) => invoke(IPC.uiStyleSet, patch)
    },
    subStore: {
      getState: () => invoke(IPC.subStoreGetState),
      ensureRunning: () => invoke(IPC.subStoreEnsureRunning),
      stop: () => invoke(IPC.subStoreStop),
      checkUpdate: () => invoke(IPC.subStoreCheckUpdate),
      openExternal: (url) => invoke(IPC.subStoreOpenExternal, url)
    },
    overrides: {
      list: () => invoke(IPC.overridesList),
      create: (input) => invoke(IPC.overridesCreate, input),
      update: (id, input) => invoke(IPC.overridesUpdate, id, input),
      remove: (id) => invoke(IPC.overridesRemove, id),
      setEnabled: (id, enabled) => invoke(IPC.overridesSetEnabled, id, enabled),
      move: (id, direction) => invoke(IPC.overridesMove, id, direction),
      preview: () => invoke(IPC.overridesPreview),
      validate: () => invoke(IPC.overridesValidate),
      lastKnownGood: () => invoke(IPC.overridesLastKnownGood),
      resetToLastGood: () => invoke(IPC.overridesResetToLastGood)
    },
    local: {
      getState: () => invoke(IPC.localGetState),
      save: (settings) => invoke(IPC.localSave, settings),
      nodeDelay: (name) => invoke(IPC.localNodeDelay, name)
    },
    mitm: {
      getState: () => invoke(IPC.mitmGetState),
      setEnabled: (enabled) => invoke(IPC.mitmSetEnabled, enabled),
      setRewriteEnabled: (enabled) => invoke(IPC.mitmSetRewriteEnabled, enabled),
      setSkipVerify: (skip) => invoke(IPC.mitmSetSkipVerify, skip),
      setHttp2: (enabled) => invoke(IPC.mitmSetHttp2, enabled),
      setBlockQuic: (enabled) => invoke(IPC.mitmSetBlockQuic, enabled),
      setHostnames: (hostnames, disabled) => invoke(IPC.mitmSetHostnames, hostnames, disabled ?? null),
      setLocalModule: (content) => invoke(IPC.mitmSetLocalModule, content),
      generateCa: () => invoke(IPC.mitmGenerateCa),
      installCa: () => invoke(IPC.mitmInstallCa),
      uninstallCa: () => invoke(IPC.mitmUninstallCa),
      deleteCa: () => invoke(IPC.mitmDeleteCa),
      exportCa: () => invoke(IPC.mitmExportCa),
      addModule: (url) => invoke(IPC.mitmAddModule, url),
      updateModule: (id) => invoke(IPC.mitmUpdateModule, id),
      updateScript: (url) => invoke(IPC.mitmUpdateScript, url),
      removeModule: (id) => invoke(IPC.mitmRemoveModule, id),
      setModuleEnabled: (id, enabled) => invoke(IPC.mitmSetModuleEnabled, id, enabled),
      setModuleArguments: (id, args) => invoke(IPC.mitmSetModuleArguments, id, args),
      clearScriptStore: () => invoke(IPC.mitmClearScriptStore),
      recentRequests: () => invoke(IPC.mitmRecentRequests),
      clearRequests: () => invoke(IPC.mitmClearRequests)
    },
    dns: {
      get: () => invoke(IPC.dnsGet),
      set: (input) => invoke(IPC.dnsSet, input),
      preview: (input) => invoke(IPC.dnsPreview, input)
    },
    sniffer: {
      get: () => invoke(IPC.snifferGet),
      set: (input) => invoke(IPC.snifferSet, input),
      preview: (input) => invoke(IPC.snifferPreview, input)
    },
    updates: {
      getState: () => invoke(IPC.updatesGetState),
      check: () => invoke(IPC.updatesCheck),
      download: () => invoke(IPC.updatesDownload),
      install: () => invoke(IPC.updatesInstall),
      onState: (listener) => listen(IPC.updatesStateEvent, listener)
    },
    tun: {
      getStatus: () => invoke(IPC.tunGetStatus),
      enable: () => invoke(IPC.tunEnable),
      disable: () => invoke(IPC.tunDisable),
      onStatus: (listener) => listen(IPC.tunStatusEvent, listener)
    },
    tunConfig: {
      get: () => invoke(IPC.tunConfigGet),
      set: (input) => invoke(IPC.tunConfigSet, input),
      preview: (input) => invoke(IPC.tunConfigPreview, input)
    },
    core: {
      get: () => invoke(IPC.coreSettingsGet),
      set: (input) => invoke(IPC.coreSettingsSet, input),
      preview: (input) => invoke(IPC.coreSettingsPreview, input)
    },
    geodata: {
      get: () => invoke(IPC.geodataSettingsGet),
      set: (input) => invoke(IPC.geodataSettingsSet, input),
      preview: (input) => invoke(IPC.geodataSettingsPreview, input)
    },
    usageHistory: {
      getWindow: (window) => invoke(IPC.usageHistoryGetWindow, window),
      rank: (window, ranking, limit) => invoke(IPC.usageHistoryRank, window, ranking, limit),
      processRanking: (window) => invoke(IPC.usageHistoryProcessRanking, window),
      clear: () => invoke(IPC.usageHistoryClear),
      getCapacity: () => invoke(IPC.usageHistoryGetCapacity),
      hourly: (since) => invoke(IPC.usageHistoryHourly, since)
    },
    networkMetadata: {
      getProviders: () => invoke(IPC.networkMetadataGetProviders),
      getState: () => invoke(IPC.networkMetadataGetState),
      selectProvider: (id) => invoke(IPC.networkMetadataSelectProvider, id),
      resolve: (force) => invoke(IPC.networkMetadataResolve, force),
      resolveAll: (force) => invoke(IPC.networkMetadataResolveAll, force)
    }
  }
}
