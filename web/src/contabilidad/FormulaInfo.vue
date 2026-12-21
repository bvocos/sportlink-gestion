<script setup lang="ts">
import { ref } from 'vue'
import Popover from 'primevue/popover'
import type { FormulaContable } from './contabilidad'

defineProps<{ formula: FormulaContable | null | undefined }>()

const popover = ref<InstanceType<typeof Popover> | null>(null)

function toggle(event: Event) {
  popover.value?.toggle(event)
}
</script>

<template>
  <template v-if="formula">
    <button type="button" class="formula-info-btn" :aria-label="`Cómo se calcula: ${formula.nombre}`" @click.stop="toggle">
      <i class="fa-solid fa-circle-info" aria-hidden="true" />
    </button>
    <Popover ref="popover">
      <div class="formula-info">
        <p class="formula-info-title"><b>{{ formula.id }}</b> · {{ formula.nombre }}</p>
        <p>{{ formula.explicacion }}</p>
        <code>{{ formula.expresion }}</code>
        <dl>
          <dt>De dónde sale</dt><dd>{{ formula.fuentes }}</dd>
          <dt>Ejemplo</dt><dd>{{ formula.ejemplo }}</dd>
          <dt>En la planilla</dt><dd>{{ formula.equivalentePlanilla }}</dd>
          <template v-if="formula.diferenciaConPlanilla">
            <dt>Diferencia con la planilla</dt><dd>{{ formula.diferenciaConPlanilla }}</dd>
          </template>
        </dl>
      </div>
    </Popover>
  </template>
</template>

<style scoped>
.formula-info-btn { border: 0; background: transparent; color: #5c7f6b; cursor: pointer; padding: 0 2px; font-size: 12px; line-height: 1; }
.formula-info-btn:hover { color: #285743; }
.formula-info { max-width: 380px; font-size: 13px; color: #18332a; }
.formula-info p { margin: 0 0 8px; }
.formula-info-title { font-size: 14px; }
.formula-info code { display: block; white-space: pre-wrap; background: #f3f6f1; border-radius: 6px; padding: 6px 8px; margin-bottom: 8px; font-size: 12px; }
.formula-info dl { margin: 0; display: grid; gap: 2px; }
.formula-info dt { font-weight: 700; font-size: 11px; color: #5c6f65; text-transform: uppercase; letter-spacing: .04em; margin-top: 6px; }
.formula-info dd { margin: 0; }
</style>
