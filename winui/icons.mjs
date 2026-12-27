// Optional asset refresh. Normal WinUI builds use the checked-in masks and need no JS renderer.
import { execFileSync } from 'node:child_process'
import { copyFileSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { h } from 'vue'
import { renderToString } from 'vue/server-renderer'
import * as icons from 'lucide-vue-next'

const root = fileURLToPath(new URL('../', import.meta.url))
const output = root + 'winui/Desktop/Assets/Icons/'
mkdirSync(output, { recursive: true })
const routes = readFileSync(root + 'winui/Desktop/Routes.cs', 'utf8')
const names = new Set([...routes.matchAll(/, "(\w+)", \(\) => new /g)].map(m => m[1]))
for (const name of ['ChevronLeft', 'ChevronRight', 'RotateCw', 'PanelRightClose', 'History', 'Globe', 'X', 'Ellipsis', 'Pencil', 'FilePlus2']) {
  names.add(name)
}
for (const name of names) {
  const svg = name === 'SubStore'
    ? '<svg xmlns="http://www.w3.org/2000/svg" viewBox="14 14 80 80">' +
      readFileSync(root + 'src/renderer/src/components/SubStoreIcon.vue', 'utf8').match(/<path[\s\S]*?<\/svg>/)[0]
    : await renderToString(h(icons[name], { size: 24, strokeWidth: 1.8, color: 'black' }))
  // The 4x alpha mask stays sharp at high DPI. BitmapIcon supplies the theme color.
  const png = execFileSync('rsvg-convert', ['--width', '96', '--height', '96'], { input: svg })
  writeFileSync(output + name + '.png', png)
}
copyFileSync(root + 'node_modules/lucide-vue-next/LICENSE', output + 'Lucide-LICENSE.txt')
