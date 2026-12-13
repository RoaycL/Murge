import type { MihomoConnection } from '@shared/mihomo-api'
import { ConnectionCounters } from './connection-counters'

/**
 * Since-start traffic totals for the Activity page.
 *
 * mihomo's /connections snapshot only lists connections that are still open,
 * so summing it loses every byte of a connection the moment it closes. This
 * tracker remembers the last upload/download seen per connection id and adds
 * only the growth on each snapshot, so closed connections keep counting.
 * Bytes a connection moves between its last snapshot and closing are not
 * observable here (at most one tick's worth).
 */

export type TrafficDimension = 'process' | 'host' | 'policy'

export interface CumulativeBucket {
  /** Upload + download across every connection. */
  all: number
  /** Upload + download across proxied (non-DIRECT) connections only. */
  proxy: number
  /** Whether any proxied connection has been seen for this row. */
  proxied: boolean
  iconPath?: string
}

export interface CumulativeKeys {
  process: (connection: MihomoConnection) => string
  host: (connection: MihomoConnection) => string
  policy: (connection: MihomoConnection) => string
  iconPath: (connection: MihomoConnection) => string | undefined
  isProxy: (connection: MihomoConnection) => boolean
}

/** Keeps long sessions bounded: the smallest rows are dropped first. */
const MAX_KEYS_PER_DIMENSION = 2000

export class CumulativeTraffic {
  private readonly counters = new ConnectionCounters()
  private readonly buckets: Record<TrafficDimension, Map<string, CumulativeBucket>> = {
    process: new Map(),
    host: new Map(),
    policy: new Map()
  }
  direct = 0
  proxy = 0
  /** Connections (requests) seen since start, closed ones included. */
  requests = 0

  constructor(private readonly keys: CumulativeKeys) {}

  observe(connections: MihomoConnection[]): void {
    this.counters.observe(connections, (connection, up, down, isNew) => {
      if (isNew) this.requests += 1
      const delta = up + down
      // A brand-new idle connection still lists its process/host (at 0 B).
      if (delta <= 0 && !isNew) return
      const proxied = this.keys.isProxy(connection)
      if (proxied) this.proxy += delta
      else this.direct += delta
      this.add('process', this.keys.process(connection), delta, proxied, this.keys.iconPath(connection))
      this.add('host', this.keys.host(connection), delta, proxied)
      this.add('policy', this.keys.policy(connection), delta, proxied)
    })
  }

  rows(dimension: TrafficDimension): ReadonlyMap<string, CumulativeBucket> {
    return this.buckets[dimension]
  }

  private add(dimension: TrafficDimension, key: string, delta: number, proxied: boolean, iconPath?: string): void {
    if (!key) return
    const map = this.buckets[dimension]
    const current = map.get(key)
    if (current) {
      current.all += delta
      if (proxied) {
        current.proxy += delta
        current.proxied = true
      }
      if (!current.iconPath && iconPath) current.iconPath = iconPath
      return
    }
    map.set(key, { all: delta, proxy: proxied ? delta : 0, proxied, ...(iconPath ? { iconPath } : {}) })
    if (map.size > MAX_KEYS_PER_DIMENSION) {
      const smallest = [...map.entries()].sort((a, b) => a[1].all - b[1].all).slice(0, map.size - MAX_KEYS_PER_DIMENSION * 0.9)
      for (const [name] of smallest) map.delete(name)
    }
  }
}
