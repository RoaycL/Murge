<script setup lang="ts">
import { t } from '@shared/i18n'
import AppIcon from './AppIcon.vue'
import CachedRemoteIcon from './CachedRemoteIcon.vue'
import { toRef, ref } from 'vue'
import { useDialogFocus } from '../composables/use-dialog-focus'

/** `backLabel` shows a back button before the title (a drawer that drills into nested content). */
const props = defineProps<{ open: boolean; title: string; subtitle?: string; icon?: string; iconCacheKey?: string; backLabel?: string }>()
const emit = defineEmits<{ close: []; back: [] }>()
const drawer = ref<HTMLElement | null>(null)
useDialogFocus(toRef(props, 'open'), drawer, () => emit('close'))

</script>

<template>
  <Teleport to="body">
    <Transition name="drawer-fade">
      <button v-if="open" type="button" class="detail-drawer-shade" :aria-label="t('common.closeDetails')" @click="$emit('close')" />
    </Transition>
    <Transition name="drawer-slide">
      <aside v-if="open" ref="drawer" class="detail-drawer" aria-modal="true" role="dialog" :aria-label="title">
        <header class="detail-drawer-header">
          <div class="detail-drawer-heading" :class="{ 'with-icon': icon }"><button v-if="backLabel" type="button" class="detail-drawer-back" :aria-label="backLabel" :title="backLabel" @click="$emit('back')"><AppIcon name="back" :size="16" /></button><CachedRemoteIcon v-if="icon" class="detail-drawer-icon" :src="icon" :cache-key="iconCacheKey" /><div><h2>{{ title }}</h2><p v-if="subtitle">{{ subtitle }}</p></div></div>
          <div class="detail-drawer-actions"><slot name="actions" /><button type="button" class="icon-control" :aria-label="t('common.closeDetails')" @click="$emit('close')"><AppIcon name="drawer-close" /></button></div>
        </header>
        <div class="detail-drawer-body"><slot /></div>
        <footer v-if="$slots.footer" class="detail-drawer-footer"><slot name="footer" /></footer>
      </aside>
    </Transition>
  </Teleport>
</template>

<style scoped>
.detail-drawer-back { display: grid; flex: none; place-items: center; width: 32px; height: 32px; margin-top: 2px; padding: 0; border: 0; border-radius: 50%; background: var(--app-fill); color: var(--app-text); }
.detail-drawer-back:hover { background: color-mix(in srgb, var(--app-text) 12%, transparent); }
.detail-drawer-heading { display: flex; align-items: flex-start; gap: var(--space-4); min-width: 0; }
.detail-drawer-heading.with-icon > div { display: flex; flex-direction: column; justify-content: space-between; min-width: 0; height: 40px; }
.detail-drawer-heading.with-icon h2 { line-height: 24px; }
.detail-drawer-heading.with-icon p { margin: 0; line-height: 12px; }
.detail-drawer-icon { flex: none; width: 40px; height: 40px; margin: 0; border-radius: var(--radius-control); object-fit: contain; }
.detail-drawer-actions { display: flex; align-items: center; gap: var(--space-3); flex: none; }
</style>
