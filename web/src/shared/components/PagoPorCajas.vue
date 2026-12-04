<script setup lang="ts">
// Cobro repartido en una o varias cajas (solo sucursales con varias cajas).
// La última fila es el resto y se calcula sola; una sola cotización por cobro.
import { computed, watch } from 'vue'
import InputNumber from 'primevue/inputnumber'
import Select from 'primevue/select'
import AppButton from '@/shared/components/AppButton.vue'
import { etiquetaCaja, type CuentaCaja } from '@/cuentasCaja'
import {
  agregarFila, ajustarResto, cajasUsadas, medioPagoSugerido, pesosDeParte, quitarFila, requiereCotizacionPagos,
  resumenPago, type FilaPago,
} from '@/pagoPorCajas'

const props = defineProps<{ total: number; cuentas: CuentaCaja[]; cotizacionSugerida?: number | null; idPrefix?: string }>()
const filas = defineModel<FilaPago[]>('filas', { required: true })
const cotizacion = defineModel<number | null>('cotizacion', { default: null })
const emit = defineEmits<{ medio: [string] }>()

const activas = computed(() => props.cuentas.filter(x => x.activa !== false))
const prefijo = computed(() => props.idPrefix ?? 'pago')
const conPesos = computed(() => requiereCotizacionPagos(filas.value, activas.value))
const resumen = computed(() => resumenPago(filas.value, props.total))
const puedeDividir = computed(() => filas.value.length < activas.value.length)
const usd = (v: number) => `USD ${v.toLocaleString('es-AR', { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`
const ars = (v: number) => `ARS ${v.toLocaleString('es-AR', { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`

function opciones(indice: number) {
  const usadas = cajasUsadas(filas.value, indice)
  return activas.value.map(x => ({ ...x, etiqueta: etiquetaCaja(x), usada: usadas.has(x.id) }))
}
function moneda(fila: FilaPago) { return activas.value.find(x => x.id === fila.cuentaCajaId)?.moneda }
function actualizar(nuevas: FilaPago[]) { filas.value = ajustarResto(nuevas, props.total) }
function cambiarImporte(indice: number, valor: number | null) {
  const copia = filas.value.map(x => ({ ...x }))
  copia[indice]!.importeUsd = Number(valor) || 0
  actualizar(copia)
}
function cambiarCaja(indice: number, id: string) {
  const copia = filas.value.map(x => ({ ...x }))
  copia[indice]!.cuentaCajaId = id
  filas.value = copia
}

// Con una fila, sigue al total; con varias, la última se recalcula.
watch(() => props.total, () => actualizar(filas.value))
// Solo cuando cambia la combinación de tipos de caja: así no pisa un medio de pago editado a mano.
watch(() => medioPagoSugerido(filas.value, activas.value), value => emit('medio', value))
watch(conPesos, value => { if (value && !cotizacion.value) cotizacion.value = props.cotizacionSugerida ?? null; if (!value) cotizacion.value = null })
</script>

<template>
  <div class="pago-cajas">
    <div v-for="(fila, i) in filas" :key="i" class="pago-fila">
      <div class="pago-campo pago-caja">
        <label :for="`${prefijo}-caja-${i}`">{{ filas.length > 1 ? `Caja ${i + 1}` : 'Caja' }}</label>
        <Select :input-id="`${prefijo}-caja-${i}`" :model-value="fila.cuentaCajaId" :options="opciones(i)" option-label="etiqueta"
          option-value="id" option-disabled="usada" size="small" fluid @update:model-value="(v: string) => cambiarCaja(i, v)" />
      </div>
      <div class="pago-campo pago-importe">
        <label :for="`${prefijo}-importe-${i}`">Importe USD<template v-if="filas.length > 1 && i === filas.length - 1"> (resto)</template></label>
        <InputNumber :input-id="`${prefijo}-importe-${i}`" :model-value="fila.importeUsd" :min-fraction-digits="2" :max-fraction-digits="2"
          locale="es-AR" size="small" fluid :readonly="i === filas.length - 1" :class="{ 'pago-resto': i === filas.length - 1 && filas.length > 1 }"
          @update:model-value="(v: number | null) => cambiarImporte(i, v)" />
        <small v-if="moneda(fila) === 'ARS' && pesosDeParte(fila.importeUsd, cotizacion) !== null" class="text-color-secondary">
          = {{ ars(pesosDeParte(fila.importeUsd, cotizacion)!) }}
        </small>
      </div>
      <AppButton v-if="filas.length > 1" type="button" label="Quitar" text severity="secondary" size="small" class="pago-quitar"
        @click="filas = quitarFila(filas, i, total)" />
    </div>
    <div class="pago-acciones">
      <AppButton type="button" label="Dividir en otra caja" icon="pi pi-plus" text size="small" :disabled="!puedeDividir || total <= 0"
        @click="filas = agregarFila(filas, activas, total)" />
      <div v-if="conPesos" class="pago-campo pago-cotizacion">
        <label :for="`${prefijo}-cotizacion`">Cotización (ARS por USD)</label>
        <InputNumber :input-id="`${prefijo}-cotizacion`" v-model="cotizacion" :min="0.0001" :min-fraction-digits="2" :max-fraction-digits="4"
          locale="es-AR" size="small" fluid />
      </div>
    </div>
    <small class="pago-pie text-color-secondary">
      Total {{ usd(resumen.total) }} · Asignado {{ usd(resumen.asignado) }} · Falta {{ usd(resumen.falta) }}
    </small>
    <small v-if="resumen.error" class="pago-error">{{ resumen.error }}</small>
  </div>
</template>

<style scoped>
.pago-cajas { display: grid; gap: 0.5rem; min-width: 0; }
.pago-fila { display: grid; grid-template-columns: minmax(0, 1.4fr) minmax(0, 1fr) auto; gap: 0.5rem; align-items: start; }
.pago-quitar { margin-top: 1.35rem; }
.pago-campo { display: grid; gap: 0.25rem; min-width: 0; }
.pago-campo label { font-size: 0.8rem; font-weight: 600; }
.pago-acciones { display: flex; flex-wrap: wrap; gap: 0.5rem; align-items: end; justify-content: space-between; }
.pago-cotizacion { width: min(14rem, 100%); }
.pago-resto :deep(input) { background: var(--p-surface-100, #f1f5f9); }
.pago-error { color: var(--p-red-600, #dc2626); font-weight: 600; }
@media (max-width: 640px) {
  .pago-fila { grid-template-columns: 1fr; }
  .pago-quitar { justify-self: end; margin-top: 0; }
}
</style>
