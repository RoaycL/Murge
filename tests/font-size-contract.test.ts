import { readFile, readdir } from 'node:fs/promises'
import { join } from 'node:path'
import { describe, expect, it } from 'vitest'

const ROOT = 'src/renderer/src'

// 托盘菜单是独立窗口，不跟随主窗口字号设置；试用条刻意用固定字号，避免自定义样式把它弄坏；
// 「添加」卡片里的 + 是放在固定 22px 方框里的图形，不是文字。
const ALLOWED = new Set([
  'tray-menu/TrayMenuApp.vue',
  'components/UiStyleTrialBar.vue',
  'components/LocalNodesSection.vue',
  'views/PolicyView.vue',
])

async function styleFiles(dir: string, prefix = ''): Promise<string[]> {
  const out: string[] = []
  for (const entry of await readdir(dir, { withFileTypes: true })) {
    const rel = prefix ? `${prefix}/${entry.name}` : entry.name
    if (entry.isDirectory()) out.push(...await styleFiles(join(dir, entry.name), rel))
    else if (/\.(vue|css)$/.test(entry.name)) out.push(rel)
  }
  return out
}

describe('font size scale', () => {
  it('uses the --font-size-* tokens so the font size setting reaches every text', async () => {
    const offenders: string[] = []
    for (const file of await styleFiles(ROOT)) {
      if (ALLOWED.has(file)) continue
      const source = await readFile(join(ROOT, file), 'utf8')
      for (const match of source.matchAll(/(?<![-\w])font(?:-size)?\s*:\s*[\d.]+px/g)) offenders.push(`${file}: ${match[0]}`)
    }
    expect(offenders).toEqual([])
  })

  it('gives every page the same large title and every section heading the same weight', async () => {
    const css = await readFile(join(ROOT, 'styles/base.css'), 'utf8')
    expect(css).toMatch(/\.surge-title h1 \{ margin: 0; \}/)
    for (const selector of ['.overview-view h2', '.appearance-view h2', '.general-view h2', '.dns-view h2', '.about-view h2', '.form-columns h2', '.surge-section h2', '.more-hidden-pages h2']) {
      const rule = css.match(new RegExp(`${selector.replace(/[.]/g, '\\.')} \\{([^}]*)\\}`))
      expect(rule?.[1], selector).toMatch(/font-size: var\(--font-size-md\);[^}]*font-weight: var\(--font-weight-semibold\)/)
    }
  })

  it('gives large editor dialogs one title size', async () => {
    for (const [file, selector] of [['GroupWizardModal', '.gw-head h2'], ['GroupEditModal', '.ge-head h2'], ['NodeEditorModal', '.node-modal-head h2'], ['KernelVersionModal', '.km-head h2'], ['ProviderContentModal', '.provider-content-heading h2']]) {
      const source = await readFile(join(ROOT, `components/${file}.vue`), 'utf8')
      const rule = source.match(new RegExp(`${selector.replace(/[.]/g, '\\.')} \\{([^}]*)\\}`))
      expect(rule?.[1], selector).toMatch(/font-size: var\(--font-size-lg\);[^}]*font-weight: var\(--font-weight-semibold\)/)
    }
  })

  it('shows setting descriptions at 11px', async () => {
    const css = await readFile(join(ROOT, 'styles/base.css'), 'utf8')
    for (const selector of ['.preference-list small', '.inline-setting p', '.setting-help', '.form-columns p']) {
      const rule = css.match(new RegExp(`${selector.replace(/[.]/g, '\\.')} \\{([^}]*)\\}`))
      expect(rule?.[1], selector).toMatch(/font-size: var\(--font-size-xs\)/)
    }
  })
})
