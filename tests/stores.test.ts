import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest'
import { createPinia, setActivePinia } from 'pinia'
import { useTrafficStore } from '../src/renderer/src/stores/traffic'
import { useConnectionsStore } from '../src/renderer/src/stores/connections'
import { useLogsStore } from '../src/renderer/src/stores/logs'
import type { MihomoLogMessage, MihomoLogsSnapshot } from '../src/shared/mihomo-api'
import type { MihomoConnectionsSnapshot, MihomoStreamError } from '../src/shared/mihomo-api'
import type { TrafficSample } from '../src/shared/runtime'

type Mh = {
  trafficListeners: Set<(sample: TrafficSample) => void>
  connectionsListeners: Set<(snapshot: MihomoConnectionsSnapshot) => void>
  errorListeners: Set<(error: MihomoStreamError) => void>
  logsListeners: Set<(message: MihomoLogMessage) => void>
  getConnections: ReturnType<typeof vi.fn>
  closeConnection: ReturnType<typeof vi.fn>
  onTraffic: (listener: (sample: TrafficSample) => void) => () => void
  onConnections: (listener: (snapshot: MihomoConnectionsSnapshot) => void) => () => void
  onLogs: (listener: (message: MihomoLogMessage) => void) => () => void
  onStreamError: (listener: (error: MihomoStreamError) => void) => () => void
  logsSnapshot: (afterSeq?: number) => Promise<MihomoLogsSnapshot>
  clearLogs: () => Promise<number>
  emitLog: (message: MihomoLogMessage) => void
  setLogHistory: (entries: MihomoLogMessage[]) => void
}

let mihomo: Mh

/** Mutable backing for the logs snapshot channel so tests can stage history. */
interface LogChannelState {
  history: MihomoLogMessage[]
  nextSeq: number
  cleared: number
}
let logChannel: LogChannelState

function resetLogChannel(): LogChannelState {
  return { history: [], nextSeq: 0, cleared: 0 }
}

beforeEach(() => {
  setActivePinia(createPinia())
  const listeners = {
    trafficListeners: new Set<(sample: TrafficSample) => void>(),
    connectionsListeners: new Set<(snapshot: MihomoConnectionsSnapshot) => void>(),
    errorListeners: new Set<(error: MihomoStreamError) => void>(),
    logsListeners: new Set<(message: MihomoLogMessage) => void>()
  }
  logChannel = resetLogChannel()
  mihomo = {
    ...listeners,
    getConnections: vi.fn(),
    closeConnection: vi.fn(),
    onTraffic: (listener) => {
      listener && listeners.trafficListeners.add(listener)
      return () => listeners.trafficListeners.delete(listener)
    },
    onConnections: (listener) => {
      listener && listeners.connectionsListeners.add(listener)
      return () => listeners.connectionsListeners.delete(listener)
    },
    onLogs: (listener) => {
      listener && listeners.logsListeners.add(listener)
      return () => listeners.logsListeners.delete(listener)
    },
    onStreamError: (listener) => {
      listener && listeners.errorListeners.add(listener)
      return () => listeners.errorListeners.delete(listener)
    },
    async logsSnapshot(afterSeq) {
      const cursor = typeof afterSeq === 'number' && afterSeq > 0 ? afterSeq : 0
      const entries = logChannel.history.filter((entry) => (entry.seq ?? 0) > cursor)
      return { entries, lastSeq: logChannel.nextSeq }
    },
    async clearLogs() {
      logChannel.cleared += 1
      logChannel.history = []
      return logChannel.nextSeq
    },
    emitLog(message) {
      message.seq = ++logChannel.nextSeq
      logChannel.history.push(message)
      for (const listener of Array.from(listeners.logsListeners)) listener(message)
    },
    setLogHistory(entries) {
      logChannel.history = entries.map((entry) => ({ ...entry, seq: ++logChannel.nextSeq }))
      logChannel.nextSeq = entries.length
    }
  }
  ;(globalThis as unknown as { window: unknown }).window = { desktop: { mihomo } }
})

afterEach(() => {
  vi.useRealTimers()
  ;(globalThis as unknown as { window?: unknown }).window = undefined
})

function emitConnections(store: ReturnType<typeof useConnectionsStore>, value: MihomoConnectionsSnapshot): void {
  for (const listener of Array.from(mihomo.connectionsListeners)) listener(value)
}

function sample(up = 10, down = 20): TrafficSample {
  return { timestamp: Date.now(), up, down, upTotal: 1000, downTotal: 2000 }
}

function emitTraffic(store: ReturnType<typeof useTrafficStore>, value: TrafficSample): void {
  for (const listener of Array.from(mihomo.trafficListeners)) listener(value)
}

describe('traffic store', () => {
  it('bounds history to a single minute and transitions to live on first sample', () => {
    const store = useTrafficStore()
    expect(store.status).toBe('loading')
    store.connect()
    expect(store.status).toBe('loading')

    for (let i = 0; i < 80; i += 1) emitTraffic(store, sample(i, i))
    expect(store.status).toBe('live')
    expect(store.samples.length).toBe(60)
    expect(store.current).toEqual(store.samples[59])
    expect(store.downloadSeries).toHaveLength(60)
    store.disconnect()
  })

  it('maps stream errors to disconnected or error by kind and filters other sources', () => {
    const store = useTrafficStore()
    store.connect()
    emitTraffic(store, sample())
    expect(store.status).toBe('live')

    const connError: MihomoStreamError = { code: 'UPSTREAM_UNREACHABLE', message: 'traffic stream: closed', source: 'traffic', kind: 'connection' }
    for (const listener of Array.from(mihomo.errorListeners)) listener(connError)
    expect(store.status).toBe('disconnected')
    expect(store.lastError).toBe('traffic stream: closed')

    const wrongSource: MihomoStreamError = { code: 'UPSTREAM_UNREACHABLE', message: 'connections stream: closed', source: 'connections', kind: 'connection' }
    for (const listener of Array.from(mihomo.errorListeners)) listener(wrongSource)
    expect(store.status).toBe('disconnected')

    const parseError: MihomoStreamError = { code: 'UPSTREAM_UNREACHABLE', message: 'traffic stream: bad data', source: 'traffic', kind: 'parse' }
    for (const listener of Array.from(mihomo.errorListeners)) listener(parseError)
    expect(store.status).toBe('error')
    store.disconnect()
  })

  it('re-arms the watchdog after every sample and recovers live after silence', () => {
    vi.useFakeTimers()
    const store = useTrafficStore()
    store.connect()
    emitTraffic(store, sample(1, 1))
    expect(store.status).toBe('live')
    expect(store.lastError).toBeNull()

    // No message for the full watchdog window must flip to disconnected.
    vi.advanceTimersByTime(5000)
    expect(store.status).toBe('disconnected')
    expect(store.lastError).toBe('未收到流量数据')

    // A fresh valid sample recovers to live and clears the stale error.
    emitTraffic(store, sample(2, 2))
    expect(store.status).toBe('live')
    expect(store.lastError).toBeNull()
    store.disconnect()
  })

  it('subscribes once even when connect is called repeatedly (no duplicate messages)', () => {
    const store = useTrafficStore()
    store.connect()
    store.connect()
    expect(mihomo.trafficListeners.size).toBe(1)

    emitTraffic(store, sample(1, 1))
    emitTraffic(store, sample(2, 2))
    expect(store.samples).toHaveLength(2)
    expect(store.samples[1].up).toBe(2)
    store.disconnect()
  })

  it('disconnect releases the watchdog and listeners and stops further updates', () => {
    const store = useTrafficStore()
    store.connect()
    emitTraffic(store, sample(1, 1))
    expect(store.status).toBe('live')

    store.disconnect()
    expect(mihomo.trafficListeners.size).toBe(0)
    expect(mihomo.errorListeners.size).toBe(0)
    expect(store.status).toBe('loading')
    expect(store.lastError).toBeNull()

    // A message emitted after disconnect must not mutate the store.
    emitTraffic(store, sample(2, 2))
    expect(store.samples).toHaveLength(1)
    expect(store.status).toBe('loading')
  })
})

describe('connections store', () => {
  const snapshot: MihomoConnectionsSnapshot = {
    downloadTotal: 1000,
    uploadTotal: 200,
    memory: 512000,
    connections: [
      { id: 'c1', metadata: { process: 'curl', sourceIP: '10.0.0.1' }, upload: 10, download: 100, start: 'x', chains: ['DIRECT'], rule: 'R', rulePayload: '' },
      { id: 'c2', metadata: { process: 'Browser', processPath: 'C:\\Browser.exe', sourceIP: '10.0.0.1' }, upload: 20, download: 200, start: 'x', chains: ['Socks5', 'Proxy'], rule: 'R', rulePayload: '' },
      { id: 'c3', metadata: { process: 'curl', sourceIP: '10.0.0.2' }, upload: 5, download: 50, start: 'x', chains: ['DIRECT'], rule: 'R', rulePayload: '' }
    ]
  }

  function delayNextRead(): (value: MihomoConnectionsSnapshot) => void {
    let finish!: (value: MihomoConnectionsSnapshot) => void
    mihomo.getConnections.mockReturnValueOnce(new Promise<MihomoConnectionsSnapshot>((resolve) => { finish = resolve }))
    return finish
  }

  it('never counts a delayed bootstrap as a close and reopen after the first push', async () => {
    const store = useConnectionsStore()
    const finish = delayNextRead()
    store.connect()
    emitConnections(store, snapshot)
    finish({ ...snapshot, connections: [] })
    await Promise.resolve()
    emitConnections(store, snapshot)
    expect(store.summary).toMatchObject({ requestCount: 3, directBytes: 165, proxyBytes: 220 })
    store.disconnect()
  })

  it('does not close a newly opened row when a previous DELETE read-back arrives late', async () => {
    const store = useConnectionsStore()
    mihomo.getConnections.mockResolvedValueOnce(snapshot)
    store.connect()
    await Promise.resolve()
    const finish = delayNextRead()
    const closing = store.close('c1')
    await Promise.resolve()
    expect(mihomo.getConnections).toHaveBeenCalledTimes(2)
    const remaining = snapshot.connections.slice(1)
    const newcomer = { ...snapshot.connections[0], id: 'new' }
    emitConnections(store, { ...snapshot, connections: [...remaining, newcomer] })
    finish({ ...snapshot, connections: remaining })
    expect(await closing).toBe(true)
    expect(store.closedConnections.map((c) => c.id)).toEqual(['c1'])
    expect(store.visibleConnections.map((c) => c.id)).toContain('new')
    store.disconnect()
  })

  it('stops a pending batch on teardown instead of deleting rows in the next session', async () => {
    vi.useFakeTimers()
    const store = useConnectionsStore()
    mihomo.getConnections.mockResolvedValue(snapshot)
    store.connect()
    await Promise.resolve()
    const finish = delayNextRead()
    const closing = store.closeMany(['c1', 'c2'])
    await Promise.resolve()
    store.disconnect()
    finish({ ...snapshot, connections: [] })
    expect(await closing).toEqual({ closed: 0, failed: 2 })
    expect(mihomo.closeConnection.mock.calls).toEqual([['c1']])
    expect(store.status).toBe('loading')
    expect(store.actionError).toBeNull()
    expect(vi.getTimerCount()).toBe(0)
  })

  it('counts high-water growth once per direction and restarts both counters on a new start', () => {
    const store = useConnectionsStore()
    mihomo.getConnections.mockResolvedValue(snapshot)
    store.connect()
    const push = (upload: number, download: number, start = '2026-01-01T00:00:00Z') =>
      emitConnections(store, { ...snapshot, connections: [{ ...snapshot.connections[0], upload, download, start }] })
    push(100, 10)
    push(50, 20)
    push(150, 40)
    expect(store.summary).toMatchObject({ requestCount: 1, directBytes: 190 })
    expect(store.entityTotals('device').get('10.0.0.1')).toMatchObject({ up: 150, down: 40 })
    push(200, 50, '2026-01-01T00:01:00Z')
    expect(store.summary).toMatchObject({ requestCount: 2, directBytes: 440 })
    expect(store.entityStats('device', '10.0.0.1')?.totalConnections).toBe(2)
    expect(store.entityTotals('device').get('10.0.0.1')).toMatchObject({ up: 350, down: 90 })
    store.disconnect()
  })

  it('defaults to newest connections first even when an older connection has more traffic', () => {
    const store = useConnectionsStore()
    const dated = {
      ...snapshot,
      connections: [
        { ...snapshot.connections[0], start: '2026-09-29T10:00:00.000Z', upload: 1000 },
        { ...snapshot.connections[1], start: '2026-09-29T10:02:00.000Z', upload: 1 },
        { ...snapshot.connections[2], start: '2026-09-29T10:01:00.000Z', upload: 2 }
      ]
    }
    mihomo.getConnections.mockResolvedValue(dated)
    store.connect()
    emitConnections(store, dated)
    expect(store.sort).toBe('started')
    expect(store.visibleConnections.map((connection) => connection.id)).toEqual(['c2', 'c3', 'c1'])
    store.sort = 'traffic'
    expect(store.visibleConnections.map((connection) => connection.id)).toEqual(['c1', 'c2', 'c3'])
    store.disconnect()
  })

  it('aggregates connections into a bounded summary and ranks processes', () => {
    const store = useConnectionsStore()
    mihomo.getConnections.mockResolvedValue(snapshot)
    store.connect()
    for (const listener of Array.from(mihomo.connectionsListeners)) listener(snapshot)

    const summary = store.summary
    expect(summary).toBeTruthy()
    expect(summary?.totalConnections).toBe(3)
    expect(summary?.distinctProcesses).toBe(2)
    expect(summary?.distinctDevices).toBe(2)
    // Upload + download, since start.
    expect(summary?.directBytes).toBe(165)
    expect(summary?.proxyBytes).toBe(220)
    expect(summary?.topProcesses[0]?.name).toBe('Browser')
    expect(summary?.topProcesses[0]?.bytes).toBe(220)
    expect(summary?.topProcesses[0]?.iconPath).toBe('C:\\Browser.exe')
    expect(summary?.topProcesses[1]?.name).toBe('curl')
    expect(store.status).toBe('live')
    store.disconnect()
  })

  it('re-arms the watchdog after every snapshot and recovers live after silence', async () => {
    vi.useFakeTimers()
    mihomo.getConnections.mockResolvedValue(snapshot)
    const store = useConnectionsStore()
    store.connect()
    emitConnections(store, snapshot)
    expect(store.status).toBe('live')

    vi.advanceTimersByTime(5000)
    expect(store.status).toBe('disconnected')
    expect(store.lastError).toBe('未收到连接数据')

    emitConnections(store, snapshot)
    expect(store.status).toBe('live')
    expect(store.lastError).toBeNull()
    store.disconnect()
    await Promise.resolve()
  })

  it('disconnect releases the watchdogs and listeners and stops further updates', async () => {
    mihomo.getConnections.mockResolvedValue(snapshot)
    const store = useConnectionsStore()
    store.connect()
    emitConnections(store, snapshot)
    expect(store.status).toBe('live')

    store.disconnect()
    expect(mihomo.connectionsListeners.size).toBe(0)
    expect(mihomo.errorListeners.size).toBe(0)
    expect(store.status).toBe('loading')
    expect(store.lastError).toBeNull()

    emitConnections(store, snapshot)
    expect(store.status).toBe('loading')
    await Promise.resolve()
  })

  it('filters and selects live connection details', () => {
    const store = useConnectionsStore()
    mihomo.getConnections.mockResolvedValue(snapshot)
    store.connect()
    emitConnections(store, snapshot)
    store.search = 'browser'
    expect(store.visibleConnections.map((connection) => connection.id)).toEqual(['c2'])
    store.select('c2')
    expect(store.selectedConnection?.metadata.process).toBe('Browser')
    store.disconnect()
  })

  it('keeps counting traffic of connections after they close', () => {
    const store = useConnectionsStore()
    mihomo.getConnections.mockResolvedValue(snapshot)
    store.connect()
    emitConnections(store, snapshot)
    // c2 grows, then closes; c1 keeps growing.
    const grown = snapshot.connections.map((c) => (c.id === 'c2' ? { ...c, download: 300 } : c))
    emitConnections(store, { ...snapshot, connections: grown })
    emitConnections(store, { ...snapshot, connections: grown.filter((c) => c.id !== 'c2').map((c) => (c.id === 'c1' ? { ...c, download: 130 } : c)) })
    expect(store.summary?.proxyBytes).toBe(320)
    expect(store.summary?.directBytes).toBe(195)
    expect(store.topProcesses.map((r) => [r.name, r.bytes])).toEqual([['Browser', 320], ['curl', 195]])
    store.setRankScope('proxy')
    expect(store.topProcesses.map((r) => r.name)).toEqual(['Browser'])
    store.disconnect()
  })

  it('keeps zero-byte ranking widths finite', () => {
    const store = useConnectionsStore()
    mihomo.getConnections.mockResolvedValue({ ...snapshot, connections: [] })
    store.connect()
    emitConnections(store, {
      ...snapshot,
      connections: [{ ...snapshot.connections[0], upload: 0, download: 0 }]
    })
    expect(store.topProcesses[0]?.width).toBe(0)
    expect(Number.isFinite(store.topProcesses[0]?.width)).toBe(true)
    store.disconnect()
  })

  it('moves vanished connections into the bounded closed view', () => {
    const store = useConnectionsStore()
    mihomo.getConnections.mockResolvedValue(snapshot)
    store.connect()
    emitConnections(store, snapshot)
    emitConnections(store, { ...snapshot, connections: snapshot.connections.filter((item) => item.id !== 'c2') })
    expect(store.closedConnections.map((item) => item.id)).toContain('c2')
    store.setView('closed')
    expect(store.visibleConnections.map((item) => item.id)).toEqual(['c2'])
    store.select('c2')
    expect(store.selectedConnection?.closedAt).toBeTruthy()
    store.clearClosed()
    expect(store.closedConnections).toEqual([])
    store.disconnect()
  })

  it('sorts connections without mutating the controller snapshot', () => {
    const store = useConnectionsStore()
    mihomo.getConnections.mockResolvedValue(snapshot)
    store.connect()
    emitConnections(store, snapshot)
    const original = store.snapshot?.connections.map((connection) => connection.id)

    store.sort = 'process'
    expect(store.visibleConnections.map((connection) => connection.id)).toEqual(['c2', 'c1', 'c3'])
    store.sort = 'traffic'
    expect(store.visibleConnections.map((connection) => connection.id)).toEqual(['c2', 'c1', 'c3'])
    expect(store.snapshot?.connections.map((connection) => connection.id)).toEqual(original)
    store.disconnect()
  })

  it('closes once and only reports success after a confirming controller read', async () => {
    const store = useConnectionsStore()
    emitConnections(store, snapshot)
    mihomo.closeConnection.mockResolvedValue(undefined)
    mihomo.getConnections.mockResolvedValue({ ...snapshot, connections: snapshot.connections.filter((connection) => connection.id !== 'c2') })

    const result = await store.close('c2')
    expect(result).toBe(true)
    expect(mihomo.closeConnection).toHaveBeenCalledTimes(1)
    expect(mihomo.closeConnection).toHaveBeenCalledWith('c2')
    expect(store.snapshot?.connections.some((connection) => connection.id === 'c2')).toBe(false)
    expect(store.actionError).toBeNull()
  })

  it('keeps the connection visible and recoverable when confirmation diverges', async () => {
    const store = useConnectionsStore()
    emitConnections(store, snapshot)
    mihomo.closeConnection.mockResolvedValue(undefined)
    mihomo.getConnections.mockResolvedValue(snapshot)

    expect(await store.close('c1')).toBe(false)
    expect(store.actionError).toBe('控制器未确认连接已关闭')
    expect(store.snapshot?.connections.some((connection) => connection.id === 'c1')).toBe(true)
    expect(store.closingIds).toEqual([])
  })

  it('deduplicates an in-flight close and surfaces a typed failure', async () => {
    const store = useConnectionsStore()
    let rejectClose: ((error: Error) => void) | undefined
    mihomo.closeConnection.mockImplementation(() => new Promise<void>((_resolve, reject) => { rejectClose = reject }))

    const first = store.close('c3')
    expect(store.closingIds).toEqual(['c3'])
    expect(await store.close('c3')).toBe(false)
    expect(mihomo.closeConnection).toHaveBeenCalledTimes(1)
    rejectClose?.(new Error('controller unavailable'))
    expect(await first).toBe(false)
    expect(store.actionError).toContain('controller unavailable')
    expect(store.closingIds).toEqual([])
  })

  it('closes a deduplicated batch sequentially with controller confirmation', async () => {
    const store = useConnectionsStore()
    emitConnections(store, snapshot)
    const active = new Set(snapshot.connections.map((connection) => connection.id))
    mihomo.closeConnection.mockImplementation(async (id: string) => { active.delete(id) })
    mihomo.getConnections.mockImplementation(async () => ({
      ...snapshot,
      connections: snapshot.connections.filter((connection) => active.has(connection.id))
    }))

    expect(await store.closeMany(['c1', 'c1', 'c3'])).toEqual({ closed: 2, failed: 0 })
    expect(mihomo.closeConnection.mock.calls.map(([id]) => id)).toEqual(['c1', 'c3'])
    expect(store.snapshot?.connections.map((connection) => connection.id)).toEqual(['c2'])
    expect(store.closingMany).toBe(false)
  })
})

describe('activity ranking scope', () => {
  const rich: MihomoConnectionsSnapshot = {
    downloadTotal: 0,
    uploadTotal: 0,
    memory: 0,
    connections: [
      { id: 'p1', metadata: { process: 'curl', host: 'a.com', sourceIP: '10.0.0.1' }, upload: 0, download: 100, start: '', chains: ['DIRECT'], rule: 'MATCH', rulePayload: '' },
      { id: 'p2', metadata: { process: 'Browser', host: 'b.com', sourceIP: '10.0.0.1' }, upload: 0, download: 200, start: '', chains: ['Socks5', 'Proxy'], rule: 'GEOIP,CN', rulePayload: '' },
      { id: 'p3', metadata: { process: 'curl', host: 'a.com', sourceIP: '10.0.0.2' }, upload: 0, download: 50, start: '', chains: ['DIRECT'], rule: 'MATCH', rulePayload: '' }
    ]
  }

  it('ranks by host and policy and honors the 全部/仅代理 scope', () => {
    const store = useConnectionsStore()
    mihomo.getConnections.mockResolvedValue(rich)
    store.connect()
    emitConnections(store, rich)

    expect(store.rankScope).toBe('all')
    // 域名: b.com (200) ahead of a.com (150).
    expect(store.topHosts[0]?.name).toBe('b.com')
    expect(store.topHosts[0]?.bytes).toBe(200)
    expect(store.topHosts[1]?.name).toBe('a.com')
    // 策略显示实际链路入口，而不是 GeoIP/MATCH 规则匹配器。
    expect(store.topPolicies[0]?.name).toBe('Proxy')
    expect(store.topPolicies[1]?.name).toBe('DIRECT')

    store.setRankScope('proxy')
    expect(store.rankScope).toBe('proxy')
    // Only the proxied connection (p2) remains in every breakdown slot.
    expect(store.topHosts.map((r) => r.name)).toEqual(['b.com'])
    expect(store.topPolicies.map((r) => r.name)).toEqual(['Proxy'])
    expect(store.topProcesses.map((r) => r.name)).toEqual(['Browser'])
    store.disconnect()
  })

  it('keeps the summary process rank bounded to the live snapshot', () => {
    const store = useConnectionsStore()
    mihomo.getConnections.mockResolvedValue(rich)
    store.connect()
    emitConnections(store, rich)

    expect(store.summary?.topProcesses[0]?.name).toBe('Browser')
    expect(store.summary?.topProcesses[1]?.name).toBe('curl')
    store.disconnect()
  })
})

describe('logs store (snapshot + live dedup, sparkle-style)', () => {
  async function importFreshStore(): Promise<typeof import('../src/renderer/src/stores/logs')> {
    vi.resetModules()
    return vi.importActual<typeof import('../src/renderer/src/stores/logs')>('../src/renderer/src/stores/logs')
  }

  it('merges the retained snapshot and dedups overlapping live lines by seq', async () => {
    vi.useFakeTimers()
    // History that existed BEFORE the logs view ever opened (the bug surface).
    mihomo.setLogHistory([
      { type: 'info', payload: 'boot-1' },
      { type: 'info', payload: 'boot-2' }
    ])
    const { useLogsStore: freshLogsStore } = await importFreshStore()
    const store = freshLogsStore()
    store.connect()

    expect(store.level).toBe('info')

    // A live line that overlaps the snapshot arrives during the in-flight sync.
    mihomo.emitLog({ type: 'warning', payload: 'live-1' })
    await vi.advanceTimersByTimeAsync(50)
    // After the sync flush, all three unique lines are present with no dup.
    const payloads = store.entries.map((entry) => entry.message)
    expect(payloads).toContain('boot-1')
    expect(payloads).toContain('boot-2')
    expect(payloads).toContain('live-1')
    expect(store.entries.length).toBe(3)
    expect(store.status).toBe('live')

    // Once the initial snapshot has settled, ordinary live rows must resume the
    // 32 ms flush path. This catches a tracked-Promise identity bug that left
    // syncPromise permanently non-null and froze the visible log after startup.
    mihomo.emitLog({ type: 'info', payload: 'after-sync' })
    await vi.advanceTimersByTimeAsync(50)
    expect(store.entries.map((entry) => entry.message)).toContain('after-sync')
    expect(store.visibleEntries[0]?.message).toBe('after-sync')

    store.clear()
    await vi.advanceTimersByTimeAsync(0)
    expect(store.entries).toEqual([])
    expect(mihomo).toBeTruthy()
    vi.useRealTimers()
  })

  it('does not restore an obsolete snapshot after clear and retains post-clear live rows', async () => {
    vi.useFakeTimers()
    mihomo.setLogHistory([{ type: 'info', payload: 'obsolete' }])
    let resolveSnapshot!: (value: MihomoLogsSnapshot) => void
    let resolveClear!: (value: number) => void
    mihomo.logsSnapshot = vi.fn(() => new Promise<MihomoLogsSnapshot>((resolve) => {
      resolveSnapshot = resolve
    }))
    mihomo.clearLogs = vi.fn(() => {
      logChannel.history = []
      return new Promise<number>((resolve) => {
        resolveClear = resolve
      })
    })

    const { useLogsStore: freshLogsStore } = await importFreshStore()
    const store = freshLogsStore()
    store.clear()

    // This row is sequenced after the main-process clear high-water mark and
    // must survive even though the obsolete startup snapshot is still pending.
    mihomo.emitLog({ type: 'info', payload: 'after-clear' })
    resolveClear(1)
    resolveSnapshot({ entries: [{ type: 'info', payload: 'obsolete', seq: 1 }], lastSeq: 1 })
    await vi.advanceTimersByTimeAsync(50)

    expect(store.entries.map((entry) => entry.message)).toEqual(['after-clear'])
  })
})
