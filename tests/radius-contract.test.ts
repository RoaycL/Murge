import { readFile } from 'node:fs/promises'
import { describe, expect, it } from 'vitest'

const read = (path: string) => readFile(`src/renderer/src/${path}`, 'utf8')
const radiusOf = (source: string, selector: string) => {
  const rule = [...source.matchAll(new RegExp(`(?:^|[}\\n])\\s*${selector.replace(/[.()]/g, '\\$&')}\\s*\\{([^}]*)\\}`, 'g'))].map((match) => match[1]).find((body) => body.includes('border-radius'))
  return rule?.match(/border-radius\s*:\s*([^;}]+)/)?.[1].trim()
}

describe('corner radius levels', () => {
  it('gives every dialog the same corner radius', async () => {
    for (const [file, selector] of [['components/GroupWizardModal.vue', '.group-wizard'], ['components/GroupEditModal.vue', '.group-edit'], ['components/NodeEditorModal.vue', '.node-modal'], ['components/KernelVersionModal.vue', '.km-modal'], ['components/ProviderContentModal.vue', '.provider-content-modal'], ['styles/base.css', '.confirm-modal'], ['styles/base.css', '.profile-edit-modal']]) {
      expect(radiusOf(await read(file), selector), selector).toBe('var(--radius-panel)')
    }
  })

  it('gives every popup menu the same corner radius', async () => {
    for (const [file, selector] of [['components/PopoverMenu.vue', '.popover-menu'], ['components/AppSelect.vue', '.app-select-menu'], ['views/ConfigView.vue', '.card-menu']]) {
      expect(radiusOf(await read(file), selector), selector).toBe('var(--radius-card)')
    }
  })
})
