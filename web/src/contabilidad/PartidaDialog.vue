<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import AutoComplete from 'primevue/autocomplete'
import Dialog from 'primevue/dialog'
import InputNumber from 'primevue/inputnumber'
import Message from 'primevue/message'
import Select from 'primevue/select'
import SelectButton from 'primevue/selectbutton'
import Textarea from 'primevue/textarea'
import AppButton from '@/shared/components/AppButton.vue'
import AppDatePicker from '@/shared/components/AppDatePicker.vue'
import { http, apiErrorMessage } from '@/shared/api/httpClient'
import {
  ETIQUETAS_RUBRO, RUBROS_CARGABLES, admiteComision, equivalenteUsd, formatMoneda, tipoDeRubro, validarPartida,
  type Moneda, type PartidaForm, type Rubro,
} from './contabilidad'

/** rubroInicial: el rubro con el que abre una partida nueva ("Nuevo gasto" abre en Gastos operativos). */
const props = defineProps<{ visible: boolean; partida?: any | null; hoy: string; rubroInicial?: Rubro | null }>()
const emit = defineEmits<{ 'update:visible': [value: boolean]; saved: [partida: any] }>()

const blank = (): PartidaForm => ({ rubro: props.rubroInicial ?? null, fecha: props.hoy, concepto: '', moneda: 'ARS', importe: null, cotizacion: null, detalle: '', nota: '', importeVenta: null, comision: null })
const form = ref<PartidaForm>(blank())
const errors = ref<Record<string, string>>({})
const error = ref('')
const saving = ref(false)
const sugerencias = ref<string[]>([])
const blue = ref<number | null>(null)
const blueError = ref(false)

const editando = computed(() => !!props.partida?.id)
const conciliada = computed(() => !!props.partida?.movimientoCajaId)
// Una pata de cambio de moneda (F-22) queda en su rubro, con su moneda e importe: se editan fecha y textos.
const esPata = computed(() => props.partida?.rubro === 'CambioMoneda')
const rubros = computed(() => esPata.value
  ? [{ value: 'CambioMoneda', label: `${ETIQUETAS_RUBRO.CambioMoneda} (pata que ${props.partida?.tipo === 'Ingreso' ? 'entra' : 'sale'})` }]
  : RUBROS_CARGABLES.map(r => ({ value: r, label: `${ETIQUETAS_RUBRO[r]} (${tipoDeRubro(r) === 'Ingreso' ? 'ingreso' : 'egreso'})` })))
const conComision = computed(() => admiteComision(form.value.rubro))
const monedas = [{ label: 'Pesos', value: 'ARS' }, { label: 'Dólares', value: 'USD' }]
const usd = computed(() => equivalenteUsd(form.value.importe, form.value.moneda, form.value.cotizacion))

watch(() => props.visible, visible => {
  if (!visible) return
  const p = props.partida
  form.value = p
    ? { rubro: p.rubro, fecha: p.fecha, concepto: p.concepto, moneda: p.moneda, importe: p.importe, cotizacion: p.cotizacion ?? null, detalle: p.detalle ?? '', nota: p.nota ?? '',
        importeVenta: p.importeVenta ?? null, comision: p.comision ?? null }
    : blank()
  errors.value = {}
  error.value = ''
  cargarBlue()
}, { immediate: true })

watch(() => form.value.moneda, moneda => { if (moneda === 'USD' && !esPata.value) form.value.cotizacion = null })
// La comisión solo vale en cobros: si cambia el rubro, no se manda una que quedó escrita.
watch(conComision, si => { if (!si) { form.value.importeVenta = null; form.value.comision = null } })

async function cargarBlue() {
  if (blue.value != null) return
  try {
    blue.value = (await http.get('/cotizaciones/dolar-blue')).data.venta
    blueError.value = false
  } catch {
    blueError.value = true
  }
}

async function buscarConceptos(event: { query: string }) {
  try {
    sugerencias.value = (await http.get('/contabilidad/conceptos', { params: { rubro: form.value.rubro ?? undefined, buscar: event.query || undefined } })).data
  } catch {
    sugerencias.value = []
  }
}

function cerrar() {
  emit('update:visible', false)
}

async function guardar() {
  errors.value = validarPartida(form.value)
  if (Object.keys(errors.value).length) return
  saving.value = true
  error.value = ''
  try {
    const body = { ...form.value, concepto: form.value.concepto.trim(), detalle: form.value.detalle || null, nota: form.value.nota || null }
    const { data } = editando.value
      ? await http.put(`/contabilidad/partidas/${props.partida.id}`, { ...body, ventaId: props.partida.ventaId, cuotaId: props.partida.cuotaId, importacionId: props.partida.importacionId, clienteId: props.partida.clienteId })
      : await http.post('/contabilidad/partidas', body)
    emit('saved', data)
    cerrar()
  } catch (e: any) {
    const campos = e.response?.status === 400 ? e.response.data?.errors : null
    if (campos && typeof campos === 'object')
      errors.value = Object.fromEntries(Object.entries(campos).map(([k, v]) => [k.charAt(0).toLowerCase() + k.slice(1), Array.isArray(v) ? String(v[0]) : String(v)]))
    error.value = apiErrorMessage(e, 'No se pudo guardar la partida.')
  } finally {
    saving.value = false
  }
}
</script>

<template>
  <Dialog :visible="visible" modal :header="editando ? 'Editar partida' : rubroInicial === 'GastoOperativo' ? 'Nuevo gasto' : 'Nueva partida'" :style="{ width: 'min(680px, 96vw)' }" @update:visible="emit('update:visible', $event)">
    <form @submit.prevent="guardar">
      <Message v-if="error" severity="error" class="mb-3" :closable="false">{{ error }}</Message>
      <Message v-if="conciliada" severity="info" class="mb-3" :closable="false">
        Está conciliada con un movimiento de Caja: no se pueden cambiar el importe ni la moneda, y el rubro tiene que seguir siendo del mismo tipo.
      </Message>
      <Message v-if="partida?.fueraDeCaja" severity="info" class="mb-3" :closable="false">
        Es un registro fuera de Caja (F-19): no tiene movimiento de Caja que lo respalde, así que se puede corregir todo, también el importe y la moneda.
        Un cambio de importe o moneda queda además en la auditoría. Para que cuente en el saldo, usá "Registrar en Caja" o conciliala con un movimiento.
      </Message>
      <Message v-if="esPata" severity="info" class="mb-3" :closable="false">
        Es una pata de un cambio de moneda: el rubro, la moneda y el importe no se cambian acá. Se editan la fecha, el concepto, el detalle y la nota de esta pata.
      </Message>
      <div class="grid formgrid p-fluid">
        <div class="field col-12 md:col-7">
          <label for="partida-rubro">Rubro</label>
          <Select id="partida-rubro" v-model="form.rubro" :options="rubros" option-label="label" option-value="value" placeholder="Elegí un rubro" :disabled="esPata" :invalid="!!errors.rubro" />
          <small v-if="errors.rubro" class="p-error">{{ errors.rubro }}</small>
        </div>
        <div class="field col-12 md:col-5">
          <label for="partida-fecha">Fecha prevista</label>
          <AppDatePicker id="partida-fecha" v-model="form.fecha" :invalid="!!errors.fecha" />
          <small v-if="errors.fecha" class="p-error">{{ errors.fecha }}</small>
        </div>
        <div class="field col-12">
          <label for="partida-concepto">Concepto</label>
          <AutoComplete v-model="form.concepto" input-id="partida-concepto" :suggestions="sugerencias" maxlength="200" :invalid="!!errors.concepto"
            placeholder="Ej.: Despachante contenedor 12" @complete="buscarConceptos" />
          <small v-if="errors.concepto" class="p-error">{{ errors.concepto }}</small>
        </div>
        <div class="field col-12 md:col-4">
          <label>Moneda</label>
          <SelectButton v-model="form.moneda" :options="monedas" option-label="label" option-value="value" :allow-empty="false" :disabled="conciliada || esPata" />
        </div>
        <div class="field col-12 md:col-4">
          <label for="partida-importe">Importe</label>
          <InputNumber v-model="form.importe" input-id="partida-importe" :min="0" :min-fraction-digits="2" :max-fraction-digits="2" locale="es-AR"
            :prefix="form.moneda === 'USD' ? 'US$ ' : '$ '" :disabled="conciliada || esPata" :invalid="!!errors.importe" />
          <small v-if="errors.importe" class="p-error">{{ errors.importe }}</small>
        </div>
        <div v-if="form.moneda === 'ARS' && !esPata" class="field col-12 md:col-4">
          <label for="partida-cotizacion">Cotización (opcional)</label>
          <InputNumber v-model="form.cotizacion" input-id="partida-cotizacion" :min="0" :min-fraction-digits="2" :max-fraction-digits="2" locale="es-AR" prefix="$ " :invalid="!!errors.cotizacion" />
          <small v-if="errors.cotizacion" class="p-error">{{ errors.cotizacion }}</small>
          <small v-else-if="blue" class="text-color-secondary">
            Blue hoy: {{ formatMoneda(blue, 'ARS') }}
            <button type="button" class="link-button" @click="form.cotizacion = blue">Usar</button>
          </small>
          <small v-else-if="blueError" class="text-color-secondary">No se pudo traer la cotización del blue.</small>
        </div>
        <template v-if="conComision">
          <div class="field col-12 md:col-6">
            <label for="partida-importe-venta">Importe de venta en USD (opcional)</label>
            <InputNumber v-model="form.importeVenta" input-id="partida-importe-venta" :min="0" :min-fraction-digits="2" :max-fraction-digits="2" locale="es-AR"
              prefix="US$ " :invalid="!!errors.importeVenta" />
            <small v-if="errors.importeVenta" class="p-error">{{ errors.importeVenta }}</small>
          </div>
          <div class="field col-12 md:col-6">
            <label for="partida-comision">Comisión en USD (opcional)</label>
            <InputNumber v-model="form.comision" input-id="partida-comision" :min="0" :min-fraction-digits="2" :max-fraction-digits="2" locale="es-AR"
              prefix="US$ " :invalid="!!errors.comision" />
            <small v-if="errors.comision" class="p-error">{{ errors.comision }}</small>
            <small v-else class="text-color-secondary">Informativa, como en la planilla: venta − pagado al proveedor. No cambia el flujo (F-21).</small>
          </div>
        </template>
        <div class="field col-12">
          <small class="text-color-secondary">
            Equivalente en dólares (informativo, no se usa en el flujo):
            <b>{{ usd != null ? formatMoneda(usd, 'USD') : '—' }}</b>
          </small>
        </div>
        <div class="field col-12">
          <label for="partida-detalle">Detalle</label>
          <Textarea id="partida-detalle" v-model="form.detalle" rows="2" maxlength="500" auto-resize :invalid="!!errors.detalle" />
          <small v-if="errors.detalle" class="p-error">{{ errors.detalle }}</small>
        </div>
        <div class="field col-12">
          <label for="partida-nota">Nota interna</label>
          <Textarea id="partida-nota" v-model="form.nota" rows="2" maxlength="1000" auto-resize :invalid="!!errors.nota" />
          <small v-if="errors.nota" class="p-error">{{ errors.nota }}</small>
        </div>
      </div>
      <div class="flex justify-content-end gap-2">
        <AppButton type="button" label="Cancelar" severity="secondary" size="small" @click="cerrar" />
        <AppButton type="submit" :label="saving ? 'Guardando…' : 'Guardar'" :loading="saving" size="small" />
      </div>
    </form>
  </Dialog>
</template>
