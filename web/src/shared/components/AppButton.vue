<script setup lang="ts">
import Button from 'primevue/button'
import { computed, useAttrs } from 'vue'

defineOptions({ inheritAttrs: false })

const props = defineProps<{
  tooltip?: string
  label?: string
  /** Sin permiso: el botón queda deshabilitado y explica por qué al pasar el mouse o enfocarlo. */
  noPermission?: boolean
}>()

const SIN_PERMISO = 'No tenés permiso para esto'

const attrs = useAttrs()

const tip = computed(() => {
  const explicit = props.tooltip?.trim()
  if (explicit) return explicit
  const lbl = props.label?.trim()
  if (lbl) return lbl
  const aria = (attrs['aria-label'] as string | undefined)?.trim()
  if (aria) return aria
  const title = (attrs.title as string | undefined)?.trim()
  return title || ''
})

/** Sin permiso no se pasan los manejadores de eventos: el botón no hace nada aunque se fuerce. */
const lockedAttrs = computed(() =>
  Object.fromEntries(Object.entries(attrs).filter(([key]) => !/^on[A-Z]/.test(key) && key !== 'class' && key !== 'style')))
</script>

<template>
  <!-- Un botón deshabilitado no recibe eventos del mouse: el tooltip va en un contenedor enfocable. -->
  <span v-if="noPermission" v-tooltip.top="SIN_PERMISO" class="app-button-locked" :class="attrs.class" :style="attrs.style as any"
    tabindex="0" :aria-label="`${label || tip || 'Acción'}: ${SIN_PERMISO}`">
    <Button v-bind="lockedAttrs" :label="label" disabled aria-disabled="true" tabindex="-1">
      <slot />
    </Button>
  </span>
  <Button v-else v-bind="$attrs" :label="label" v-tooltip.top="tip">
    <slot />
  </Button>
</template>

<style scoped>
.app-button-locked {
  display: inline-flex;
  cursor: not-allowed;
}
.app-button-locked :deep(.p-button) {
  pointer-events: none;
}
</style>
