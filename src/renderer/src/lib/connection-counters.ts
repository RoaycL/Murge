import type { MihomoConnection } from '@shared/mihomo-api'

interface Counters { start: string; up: number; down: number }

function highWater(value: number, previous: number): number {
  return Number.isFinite(value) ? Math.max(value, previous) : previous
}

/** One definition of growth for Activity and every entity drawer.
 * A smaller counter may be a late sample, not a fresh connection.
 * Only a new id or changed start time establishes a new baseline. */
export class ConnectionCounters {
  private active = new Map<string, Counters>()

  observe(
    connections: readonly MihomoConnection[],
    visit: (connection: MihomoConnection, up: number, down: number, isNew: boolean) => void
  ): void {
    const next = new Map<string, Counters>()
    for (const connection of connections) {
      const { id, start } = connection
      const last = next.get(id) ?? this.active.get(id)
      const isNew = !last || last.start !== start
      const priorUp = isNew ? 0 : last.up
      const priorDown = isNew ? 0 : last.down
      const up = highWater(connection.upload, priorUp)
      const down = highWater(connection.download, priorDown)
      next.set(id, { start, up, down })
      visit(connection, up - priorUp, down - priorDown, isNew)
    }
    this.active = next
  }
}
