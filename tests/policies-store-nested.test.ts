import { beforeEach, describe, expect, it, vi } from 'vitest'
import { createPinia, setActivePinia } from 'pinia'
import { usePoliciesStore } from '../src/renderer/src/stores/policies'
import type { MihomoProxiesResponse } from '../src/shared/mihomo-api'

/**
 * Multi-level groups (入口 → 机场 → 地区 → 节点): helper groups marked
 * `hidden: true` get no card, and every group can be followed down to the
 * node that carries its traffic.
 */
const PROXIES: MihomoProxiesResponse = {
  proxies: {
    入口: { name: '入口', type: 'Selector', now: '主力机场', all: ['主力机场', '备用机场'] },
    主力机场: { name: '主力机场', type: 'Selector', now: '主力-香港', all: ['主力-香港'] },
    '主力-香港': { name: '主力-香港', type: 'Selector', now: 'HK 02', all: ['HK 01', 'HK 02'] },
    备用机场: { name: '备用机场', type: 'Fallback', now: '备用-自动', all: ['备用-自动'] },
    '备用-自动': { name: '备用-自动', type: 'URLTest', now: 'B-JP', fixed: 'B-HK', all: ['B-HK', 'B-JP'], hidden: true },
    环A: { name: '环A', type: 'Selector', now: '环B', all: ['环B'] },
    环B: { name: '环B', type: 'Selector', now: '环A', all: ['环A'] },
    均衡: { name: '均衡', type: 'LoadBalance', all: ['HK 01'] },
    'HK 01': { name: 'HK 01', type: 'Vless' },
    'HK 02': { name: 'HK 02', type: 'Vless' },
    'B-HK': { name: 'B-HK', type: 'Vless' },
    'B-JP': { name: 'B-JP', type: 'Vless' }
  }
}

describe('policies store nested groups', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    ;(globalThis as unknown as { window: unknown }).window = {
      desktop: {
        mihomo: { getProxies: vi.fn().mockResolvedValue(PROXIES) },
        profiles: { getActiveGroupOrder: vi.fn().mockResolvedValue(['备用-自动', '入口', '主力机场', '主力-香港', '备用机场', '环A', '环B', '均衡']) }
      }
    }
  })

  it('leaves hidden groups out of the cards but keeps them reachable', async () => {
    const store = usePoliciesStore()
    await store.load()
    expect(store.visibleGroups.map((group) => group.name)).toEqual(['入口', '主力机场', '主力-香港', '备用机场', '环A', '环B', '均衡'])
    expect(store.groups.map((group) => group.name)).toContain('备用-自动')
    // The first visible group opens by default, not the hidden helper.
    expect(store.selectedGroup).toBe('入口')
    store.selectGroup('备用-自动')
    expect(store.selectedGroup).toBe('备用-自动')
  })

  it('follows the selection down to the node', async () => {
    const store = usePoliciesStore()
    await store.load()
    expect(store.resolveChain('入口')).toEqual(['主力机场', '主力-香港', 'HK 02'])
    // A pinned url-test member wins over the automatic pick, as on the card.
    expect(store.resolveChain('备用机场')).toEqual(['备用-自动', 'B-HK'])
    expect(store.resolveChain('HK 01')).toEqual([])
  })

  it('stops at loops and at groups without a selection', async () => {
    const store = usePoliciesStore()
    await store.load()
    expect(store.resolveChain('环A')).toEqual(['环B'])
    expect(store.resolveChain('均衡')).toEqual([])
  })
})
