import { describe, expect, it } from 'vitest'
import { diffLines } from '@shared/overrides'

describe('override preview diff', () => {
  it('shows a rule replacement in context without building a line-pair matrix', () => {
    const rules = Array.from({ length: 12_000 }, (_, i) => `  - DOMAIN,site-${i}.example,Proxy`)
    const before = rules.join('\n')
    const old = rules[6_000]
    rules[6_000] = '  - DOMAIN,site-6000.example,DIRECT'
    expect(diffLines(before, rules.join('\n'), 1)).toEqual([
      { type: 'context', text: '…' },
      { type: 'context', text: rules[5_999] },
      { type: 'removed', text: old },
      { type: 'added', text: rules[6_000] },
      { type: 'context', text: rules[6_001] },
      { type: 'context', text: '…' }
    ])
  })

  it('prefers removal on ties without losing duplicate or trailing blank lines', () => {
    expect(diffLines('a\na\n', 'b\na\n')).toEqual([
      { type: 'removed', text: 'a' },
      { type: 'added', text: 'b' },
      { type: 'context', text: 'a' },
      { type: 'context', text: '' }
    ])
  })

  it('preserves both inputs and the shortest edit count when blocks move', () => {
    const block = Array.from({ length: 100 }, (_, i) => String(i))
    const before = block.join('\n')
    const after = [...block.slice(40), ...block.slice(0, 40)].join('\n')
    const diff = diffLines(before, after, Infinity)
    expect(diff.filter(s => s.type !== 'added').map(s => s.text).join('\n')).toBe(before)
    expect(diff.filter(s => s.type !== 'removed').map(s => s.text).join('\n')).toBe(after)
    expect(diff.filter(s => s.type !== 'context')).toHaveLength(80)
  })

  it('rejects fractional or invalid context instead of emitting undefined lines', () => {
    for (const bad of [-1, 0.5, NaN]) expect(() => diffLines('a', 'b', bad)).toThrow(/context/)
  })
})
