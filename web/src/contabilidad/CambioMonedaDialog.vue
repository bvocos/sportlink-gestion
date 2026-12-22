<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import Dialog from 'primevue/dialog'
import InputNumber from 'primevue/inputnumber'
import InputText from 'primevue/inputtext'
import Message from 'primevue/message'
import SelectButton from 'primevue/selectbutton'
import Textarea from 'primevue/textarea'
import AppButton from '@/shared/components/AppButton.vue'
import AppDatePicker from '@/shared/components/AppDatePicker.vue'
import { apiErrorMessage } from '@/shared/api/httpClient'
import { crearCambioMoneda } from './api'
import { cotizacionCambio, formatMoneda, monedaOpuesta, validarCambio, type CambioForm } from './contabilidad'

const props = defineProps<{ visible: boolean; hoy: string }>()
const emit = defineEmits<{ 'update:visible': [value: boolean]; saved: [cambio: unknown] }>()

const blank = (): CambioForm => ({ fecha: props.hoy, concepto: '', nota: '', monedaSale: 'USD', importeSale: null, importeEntra: null })
const form = ref<CambioForm>(blank())
const errors = ref<Record<string, string>>({})
const error = ref('')
const saving = ref(false)

const monedas = [{ label: 'Dólares', value: 'USD' }, { label: 'Pesos', value: 'ARS' }]
const monedaEntra = computed(() => monedaOpuesta(form.value.monedaSale))
const cotizacion = computed(() => cotizacionCambio(form.value.monedaSale, form.value.importeSale, form.value.importeEntra))
const prefijo = (m: string) => (m === 'USD' ? 'US$ ' : '$ ')

watch(() => props.visible, visible => {
  if (!visible) return
  form.value = blank()
  errors.value = {}
  error.value = ''
})

// Al dar vuelta las monedas, los importes se dan vuelta con ellas: lo que salía en dólares ahora entra.
watch(() => form.value.monedaSale, () => {
  const { importeSale, importeEntra } = form.value
  form.value.importeSale = importeEntra
  form.value.importeEntra = importeSale
})

function cerrar() {
  emit('update:visible', false)
}

async function guardar() {
  errors.value = validarCambio(form.value)
  if (Object.keys(errors.value).length) return
  saving.value = true
  error.value = ''
  try {
    const data = await crearCambioMoneda({
      fecha: form.value.fecha, concepto: form.value.concepto.trim() || null, nota: form.value.nota.trim() || null,
      monedaSale: form.value.monedaSale, importeSale: form.value.importeSale!, monedaEntra: monedaEntra.value, importeEntra: form.value.importeEntra!,
    })
    emit('saved', data)
    cerrar()
  } catch (e: any) {
    const campos = e.response?.status === 400 ? e.response.data?.errors : null
    if (campos && typeof campos === 'object')
      errors.value = Object.fromEntries(Object.entries(campos).map(([k, v]) => [k.charAt(0).toLowerCase() + k.slice(1), Array.isArray(v) ? String(v[0]) : String(v)]))
    error.value = apiErrorMessage(e, 'No se pudo cargar el cambio de moneda.')
  } finally {
    saving.value = false
  }
}
</script>

<template>
  <Dialog :visible="visible" modal header="Cambio de moneda" :style="{ width: 'min(640px, 96vw)' }" @update:visible="emit('update:visible', $event)">
    <form @submit.prevent="guardar">
      <p class="mt-0 text-color-secondary text-sm">
        Una sola operación con dos patas: lo que sale en una moneda y lo que entra en la otra. Cada pata queda en su moneda,
        en la columna "Cambio de moneda y transferencias", y se concilia con la pata correspondiente de "Transferir" en Caja (F-22).
      </p>
      <Message v-if="error" severity="error" class="mb-3" :closable="false">{{ error }}</Message>
      <div class="grid formgrid p-fluid">
        <div class="field col-12 md:col-5">
          <label for="cambio-fecha">Fecha prevista</label>
          <AppDatePicker id="cambio-fecha" v-model="form.fecha" :invalid="!!errors.fecha" />
          <small v-if="errors.fecha" class="p-error">{{ errors.fecha }}</small>
        </div>
        <div class="field col-12 md:col-7">
          <label for="cambio-concepto">Concepto (opcional)</label>
          <InputText id="cambio-concepto" v-model="form.concepto" maxlength="200" placeholder="Cambio de moneda" :invalid="!!errors.concepto" />
          <small v-if="errors.concepto" class="p-error">{{ errors.concepto }}</small>
        </div>
        <div class="field col-12">
          <label>Moneda que sale</label>
          <SelectButton v-model="form.monedaSale" :options="monedas" option-label="label" option-value="value" :allow-empty="false" />
        </div>
        <div class="field col-12 md:col-6">
          <label for="cambio-sale">Sale ({{ form.monedaSale === 'USD' ? 'dólares' : 'pesos' }})</label>
          <InputNumber v-model="form.importeSale" input-id="cambio-sale" :min="0" :min-fraction-digits="2" :max-fraction-digits="2" locale="es-AR"
            :prefix="prefijo(form.monedaSale)" :invalid="!!errors.importeSale" />
          <small v-if="errors.importeSale" class="p-error">{{ errors.importeSale }}</small>
        </div>
        <div class="field col-12 md:col-6">
          <label for="cambio-entra">Entra ({{ monedaEntra === 'USD' ? 'dólares' : 'pesos' }})</label>
          <InputNumber v-model="form.importeEntra" input-id="cambio-entra" :min="0" :min-fraction-digits="2" :max-fraction-digits="2" locale="es-AR"
            :prefix="prefijo(monedaEntra)" :invalid="!!errors.importeEntra" />
          <small v-if="errors.importeEntra" class="p-error">{{ errors.importeEntra }}</small>
        </div>
        <div class="field col-12">
          <small class="text-color-secondary">
            Cotización implícita: <b>{{ cotizacion != null ? `${formatMoneda(cotizacion, 'ARS')} por dólar` : '—' }}</b>
            (se valida con las mismas reglas que "Transferir" en Caja).
          </small>
        </div>
        <div class="field col-12">
          <label for="cambio-nota">Nota interna</label>
          <Textarea id="cambio-nota" v-model="form.nota" rows="2" maxlength="1000" auto-resize :invalid="!!errors.nota" />
          <small v-if="errors.nota" class="p-error">{{ errors.nota }}</small>
        </div>
      </div>
      <div class="flex justify-content-end gap-2">
        <AppButton type="button" label="Cancelar" severity="secondary" size="small" @click="cerrar" />
        <AppButton type="submit" :label="saving ? 'Guardando…' : 'Cargar cambio'" :loading="saving" size="small" />
      </div>
    </form>
  </Dialog>
</template>
