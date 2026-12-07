<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import Dialog from 'primevue/dialog'
import Select from 'primevue/select'
import Textarea from 'primevue/textarea'
import AppButton from '@/shared/components/AppButton.vue'
import AppDatePicker from '@/shared/components/AppDatePicker.vue'
import { http, apiErrorMessage } from '@/shared/api/httpClient'
import { notify } from '@/shared/uiFeedback'
import {
  MAX_NOTA, atajosProximoContacto, fechaCorta, hoyArgentina, payloadContacto, sumarDias, sumarUnAnio, validarContacto,
  type ContactoForm, type EstadoSeguimiento,
} from '@/seguimientoPresupuestos'
import { avisarCambio, cargarEstados } from './seguimientoApi'

const props = defineProps<{ presupuesto: { id: string; numero: number; cliente: string } | null }>()
const emit = defineEmits<{ close: []; saved: [] }>()

const estados = ref<EstadoSeguimiento[]>([])
const form = ref<ContactoForm>({ estadoId: null, nota: '', proximoContacto: null })
const errores = ref<Record<string, string>>({})
const guardando = ref(false)
const hoy = ref(hoyArgentina())

const estadoElegido = computed(() => estados.value.find(x => x.id === form.value.estadoId) ?? null)
const sigueAbierto = computed(() => estadoElegido.value?.tipo === 'Abierto')
const atajos = computed(() => atajosProximoContacto(hoy.value))
const opciones = computed(() => estados.value.map(x => ({ ...x, etiqueta: x.tipo === 'Abierto' ? x.nombre : `${x.nombre} (cierra el seguimiento)` })))

watch(() => props.presupuesto, async p => {
  if (!p) return
  hoy.value = hoyArgentina()
  form.value = { estadoId: null, nota: '', proximoContacto: null }
  errores.value = {}
  try { estados.value = await cargarEstados() }
  catch (e) { notify(apiErrorMessage(e, 'No se pudieron cargar los estados de seguimiento.')) }
}, { immediate: true })

async function guardar() {
  if (!props.presupuesto || guardando.value) return
  errores.value = validarContacto(form.value, estados.value, hoy.value)
  if (Object.keys(errores.value).length) return
  guardando.value = true
  try {
    await http.post(`/presupuestos/${props.presupuesto.id}/contactos`, payloadContacto(form.value, estados.value))
    notify('Contacto registrado.', 'success')
    avisarCambio()
    emit('saved')
  } catch (e: any) {
    const data = e?.response?.data
    if (data?.errors) for (const [k, v] of Object.entries(data.errors)) errores.value[k] = Array.isArray(v) ? String(v[0]) : String(v)
    else notify(apiErrorMessage(e, 'No se pudo registrar el contacto.'))
  } finally { guardando.value = false }
}
</script>

<template>
  <Dialog :visible="!!presupuesto" modal :header="presupuesto ? `Registrar contacto · #${String(presupuesto.numero).padStart(5, '0')}` : 'Registrar contacto'"
    :style="{ width: '32rem', maxWidth: '95vw' }" @update:visible="v => !v && emit('close')">
    <form v-if="presupuesto" class="p-fluid flex flex-column gap-3" @submit.prevent="guardar">
      <p class="m-0 text-color-secondary">Cliente: <b class="text-color">{{ presupuesto.cliente }}</b></p>
      <div>
        <label for="contacto-estado" class="block mb-1">Resultado del contacto</label>
        <Select v-model="form.estadoId" input-id="contacto-estado" :options="opciones" option-label="etiqueta" option-value="id"
          placeholder="Elegí cómo quedó" :invalid="!!errores.estadoId" />
        <small v-if="errores.estadoId" class="text-red-600">{{ errores.estadoId }}</small>
      </div>
      <div>
        <label for="contacto-nota" class="block mb-1">Nota (opcional)</label>
        <Textarea v-model="form.nota" id="contacto-nota" rows="3" auto-resize :maxlength="MAX_NOTA" :invalid="!!errores.nota" />
        <small class="text-color-secondary">{{ form.nota.length }}/{{ MAX_NOTA }}</small>
        <small v-if="errores.nota" class="block text-red-600">{{ errores.nota }}</small>
      </div>
      <div v-if="sigueAbierto">
        <label for="contacto-proximo" class="block mb-1">Volver a contactar el (opcional)</label>
        <AppDatePicker v-model="form.proximoContacto" input-id="contacto-proximo" :min-date="sumarDias(hoy, 1)" :max-date="sumarUnAnio(hoy)"
          :invalid="!!errores.proximoContacto" />
        <div class="flex flex-wrap gap-2 mt-2">
          <AppButton v-for="a in atajos" :key="a.fecha" type="button" size="small" severity="secondary" outlined
            :label="a.label" :tooltip="fechaCorta(a.fecha)" @click="form.proximoContacto = a.fecha" />
          <AppButton v-if="form.proximoContacto" type="button" size="small" text severity="secondary" label="Quitar" @click="form.proximoContacto = null" />
        </div>
        <small class="block text-color-secondary mt-1">Si elegís una fecha, el presupuesto vuelve a aparecer en recontactos ese día.</small>
        <small v-if="errores.proximoContacto" class="block text-red-600">{{ errores.proximoContacto }}</small>
      </div>
      <div class="flex justify-content-end gap-2">
        <AppButton type="button" label="Cancelar" severity="secondary" outlined @click="emit('close')" />
        <AppButton type="submit" label="Registrar" icon="pi pi-check" :loading="guardando" />
      </div>
    </form>
  </Dialog>
</template>
