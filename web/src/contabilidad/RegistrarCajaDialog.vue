<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import Dialog from 'primevue/dialog'
import InputNumber from 'primevue/inputnumber'
import Message from 'primevue/message'
import Select from 'primevue/select'
import AppButton from '@/shared/components/AppButton.vue'
import AppDatePicker from '@/shared/components/AppDatePicker.vue'
import { auth } from '@/auth'
import { apiErrorMessage } from '@/shared/api/httpClient'
import { cajaPorDefecto, motivoBancoBloqueado, opcionesMovimientoManual, useCuentasCaja } from '@/cuentasCaja'
import { registrarEnCaja } from './api'
import { efectoEnCaja, formatFecha, formatMoneda, validarRegistroCaja, type Moneda, type RegistroCajaForm } from './contabilidad'

/**
 * "Registrar en Caja" (Fase 3b): crea el movimiento de Caja por el importe de la partida y la concilia con él, todo o nada.
 * Dos pasos: elegir caja, fecha real (y cotización si la caja es en pesos); después una confirmación que repite todo.
 */
const props = defineProps<{ visible: boolean; partida: any | null; hoy: string }>()
const emit = defineEmits<{ 'update:visible': [value: boolean]; saved: [resultado: { partida: any; movimiento: any }] }>()

const { cuentas, cargar } = useCuentasCaja()
const form = ref<RegistroCajaForm>({ cuentaCajaId: null, fecha: props.hoy, cotizacion: null })
const errors = ref<Record<string, string>>({})
const error = ref('')
const paso = ref<'datos' | 'confirmar'>('datos')
const guardando = ref(false)
const cargandoCajas = ref(false)

const esAdmin = computed(() => auth.state.user?.rol === 'Administrador')
const moneda = computed<Moneda>(() => props.partida?.moneda ?? 'USD')
const tipoMovimiento = computed(() => (props.partida?.tipo === 'Ingreso' ? 'Ingreso' : 'Retiro') as 'Ingreso' | 'Retiro')
// Solo las cajas de la moneda de la partida; las de banco quedan bloqueadas sin caja.moverBanco (como en Caja).
const opciones = computed(() => opcionesMovimientoManual(cuentas.value, esAdmin.value, auth.can('caja', 'moverBanco'))
  .filter(c => c.moneda === moneda.value)
  .map(c => ({ ...c, etiqueta: c.bloqueada ? `${c.etiqueta} · sin permiso` : c.etiqueta })))
const hayCajas = computed(() => opciones.value.length > 0)
const caja = computed(() => opciones.value.find(c => c.id === form.value.cuentaCajaId) ?? null)
const nombreCaja = computed(() => caja.value?.nombre ?? `la caja predeterminada en ${moneda.value === 'USD' ? 'dólares' : 'pesos'}`)
const efecto = computed(() => props.partida ? efectoEnCaja(props.partida, nombreCaja.value) : '')

watch(() => props.visible, async visible => {
  if (!visible || !props.partida) return
  paso.value = 'datos'
  errors.value = {}
  error.value = ''
  form.value = { cuentaCajaId: null, fecha: props.hoy, cotizacion: props.partida.moneda === 'ARS' ? props.partida.cotizacion ?? null : null }
  cargandoCajas.value = true
  try {
    await cargar()
    const porDefecto = cajaPorDefecto(cuentas.value.filter(c => c.moneda === moneda.value), moneda.value)
    form.value.cuentaCajaId = opciones.value.find(c => c.id === porDefecto && !c.bloqueada)?.id ?? opciones.value.find(c => !c.bloqueada)?.id ?? null
  } finally {
    cargandoCajas.value = false
  }
})

function siguiente() {
  errors.value = validarRegistroCaja(form.value, props.hoy, moneda.value)
  if (!hayCajas.value) delete errors.value.cuentaCajaId // sin cajas cargadas, Caja usa la predeterminada de la moneda
  if (caja.value?.bloqueada) errors.value.cuentaCajaId = motivoBancoBloqueado(tipoMovimiento.value)
  if (Object.keys(errors.value).length) return
  error.value = ''
  paso.value = 'confirmar'
}

async function registrar() {
  guardando.value = true
  error.value = ''
  try {
    const r = await registrarEnCaja(props.partida.id, {
      cuentaCajaId: form.value.cuentaCajaId, fecha: form.value.fecha,
      cotizacion: moneda.value === 'ARS' ? form.value.cotizacion : null, confirmo: true,
    })
    emit('saved', r)
    emit('update:visible', false)
  } catch (e: any) {
    error.value = apiErrorMessage(e, 'No se pudo registrar en Caja: no se guardó nada.')
    paso.value = 'datos'
  } finally {
    guardando.value = false
  }
}
</script>

<template>
  <Dialog :visible="visible" modal header="Registrar en Caja" :style="{ width: 'min(560px, 96vw)' }" @update:visible="emit('update:visible', $event)">
    <template v-if="partida">
      <p class="mt-0">
        <b>{{ partida.concepto }}</b> · {{ partida.rubroEtiqueta }} · prevista {{ formatFecha(partida.fecha) }} ·
        <b>{{ partida.tipo === 'Egreso' ? '−' : '+' }}{{ formatMoneda(partida.importe, partida.moneda) }}</b>
      </p>
      <Message v-if="error" severity="error" class="mb-3" :closable="false">{{ error }}</Message>

      <form v-if="paso === 'datos'" @submit.prevent="siguiente">
        <p class="text-color-secondary text-sm mt-0">
          Se crea {{ tipoMovimiento === 'Ingreso' ? 'un ingreso' : 'un retiro' }} en Caja por el importe de la partida y la partida queda conciliada con él.
          Si algo falla, no se guarda nada.
        </p>
        <div class="grid formgrid p-fluid">
          <div class="field col-12">
            <label for="registrar-caja">Caja ({{ moneda === 'USD' ? 'dólares' : 'pesos' }})</label>
            <Select v-if="hayCajas || cargandoCajas" id="registrar-caja" v-model="form.cuentaCajaId" :options="opciones" option-label="etiqueta" option-value="id"
              option-disabled="bloqueada" :loading="cargandoCajas" placeholder="Elegí la caja" :invalid="!!errors.cuentaCajaId" />
            <small v-else class="block text-color-secondary">Caja predeterminada en {{ moneda === 'USD' ? 'dólares' : 'pesos' }}.</small>
            <small v-if="errors.cuentaCajaId" class="p-error">{{ errors.cuentaCajaId }}</small>
          </div>
          <div class="field col-12 md:col-6">
            <label for="registrar-fecha">Fecha real</label>
            <AppDatePicker id="registrar-fecha" v-model="form.fecha" :invalid="!!errors.fecha" />
            <small v-if="errors.fecha" class="p-error">{{ errors.fecha }}</small>
          </div>
          <div v-if="moneda === 'ARS'" class="field col-12 md:col-6">
            <label for="registrar-cotizacion">Cotización</label>
            <InputNumber v-model="form.cotizacion" input-id="registrar-cotizacion" :min="0" :min-fraction-digits="2" :max-fraction-digits="2" locale="es-AR" prefix="$ "
              :invalid="!!errors.cotizacion" />
            <small v-if="errors.cotizacion" class="p-error">{{ errors.cotizacion }}</small>
            <small v-else class="text-color-secondary">Para el equivalente en dólares del movimiento (como en Caja).</small>
          </div>
        </div>
        <div class="flex justify-content-end gap-2">
          <AppButton type="button" label="Cancelar" severity="secondary" size="small" @click="emit('update:visible', false)" />
          <AppButton type="submit" label="Siguiente" size="small" :disabled="cargandoCajas" />
        </div>
      </form>

      <template v-else>
        <Message severity="warn" class="mb-3" :closable="false">
          <b>{{ efecto }}</b><br>
          Importe: {{ formatMoneda(partida.importe, partida.moneda) }} · Moneda: {{ moneda === 'USD' ? 'dólares' : 'pesos' }} · Caja: {{ nombreCaja }} ·
          Fecha real: {{ formatFecha(form.fecha) }}<template v-if="moneda === 'ARS'"> · Cotización: {{ formatMoneda(form.cotizacion, 'ARS') }}</template>.
          <br>La partida queda realizada y conciliada con ese movimiento.
        </Message>
        <div class="flex justify-content-end gap-2">
          <AppButton label="Volver" severity="secondary" size="small" :disabled="guardando" @click="paso = 'datos'" />
          <AppButton :label="tipoMovimiento === 'Ingreso' ? 'Registrar el ingreso' : 'Registrar el retiro'" size="small" :loading="guardando" @click="registrar" />
        </div>
      </template>
    </template>
  </Dialog>
</template>
