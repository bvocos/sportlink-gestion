<script setup lang="ts">
import { ref, watch } from 'vue'
import Dialog from 'primevue/dialog'
import Message from 'primevue/message'
import Tag from 'primevue/tag'
import AppButton from '@/shared/components/AppButton.vue'
import { http, apiErrorMessage } from '@/shared/api/httpClient'
import { confirmAction, notify } from '@/shared/uiFeedback'
import { fechaCorta, telefonoParaCopiar, textoMotivo, type MotivoClave, type TipoEstado } from '@/seguimientoPresupuestos'
import { confirmarCompra, copiar } from './seguimientoApi'
import RegistrarContactoDialog from './RegistrarContactoDialog.vue'

type Historial = {
  presupuesto: { id: string; numero: number; fecha: string; cliente: string; telefono: string | null; correo: string | null }
  seguible: boolean
  estadoActual: { estado: string; tipo: TipoEstado | null }
  pendiente: boolean
  motivo: MotivoClave | null
  ventaSugerida: { id: string; fecha: string; nota: string } | null
  contactos: { id: string; fecha: string; fechaHora: string; estado: string; tipo: TipoEstado; nota: string | null; usuario: string; proximoContacto: string | null }[]
}

const props = defineProps<{ presupuestoId: string | null }>()
const emit = defineEmits<{ close: [] }>()

const data = ref<Historial | null>(null)
const cargando = ref(false)
const error = ref('')
const registrando = ref(false)
const confirmando = ref(false)

const severidad = (tipo: TipoEstado | null) => tipo === 'Ganado' ? 'success' : tipo === 'Perdido' ? 'secondary' : tipo === 'Abierto' ? 'info' : 'warn'
const hora = (iso: string) => new Date(iso).toLocaleTimeString('es-AR', { hour: '2-digit', minute: '2-digit', timeZone: 'America/Argentina/Buenos_Aires' })

async function cargar() {
  if (!props.presupuestoId) return
  cargando.value = true; error.value = ''
  try { data.value = (await http.get(`/presupuestos/${props.presupuestoId}/seguimiento`)).data }
  catch (e) { error.value = apiErrorMessage(e, 'No se pudo cargar el seguimiento.') }
  finally { cargando.value = false }
}

watch(() => props.presupuestoId, id => { data.value = null; if (id) cargar() }, { immediate: true })

async function confirmar() {
  const d = data.value
  if (!d?.ventaSugerida || confirmando.value) return
  if (!await confirmAction({ title: 'Confirmar compra', message: `¿Marcar el presupuesto como comprado? Se registra "${d.ventaSugerida.nota}".`, confirmText: 'Confirmar compra' })) return
  confirmando.value = true
  try { await confirmarCompra(d.presupuesto.id); notify('Compra confirmada.', 'success'); await cargar() }
  catch (e) { notify(apiErrorMessage(e, 'No se pudo confirmar la compra.')) }
  finally { confirmando.value = false }
}

async function registrado() { registrando.value = false; await cargar() }
</script>

<template>
  <Dialog :visible="!!presupuestoId" modal :header="data ? `Seguimiento · #${String(data.presupuesto.numero).padStart(5, '0')}` : 'Seguimiento'"
    :style="{ width: '40rem', maxWidth: '96vw' }" @update:visible="v => !v && emit('close')">
    <Message v-if="error" severity="error" :closable="false">{{ error }}</Message>
    <p v-else-if="cargando && !data" class="text-color-secondary">Cargando…</p>
    <div v-else-if="data" class="seguimiento-historial">
      <div class="flex justify-content-between align-items-start flex-wrap gap-2 mb-3">
        <div>
          <p class="m-0 font-bold">{{ data.presupuesto.cliente }}</p>
          <p class="m-0 text-color-secondary">Presupuesto del {{ fechaCorta(data.presupuesto.fecha) }}</p>
          <div class="flex flex-wrap gap-2 mt-2">
            <AppButton v-if="data.presupuesto.telefono" size="small" severity="secondary" outlined icon="pi pi-copy"
              :label="data.presupuesto.telefono" tooltip="Copiar teléfono" @click="copiar(telefonoParaCopiar(data.presupuesto.telefono), 'Teléfono')" />
            <AppButton v-if="data.presupuesto.correo" size="small" severity="secondary" outlined icon="pi pi-copy"
              :label="data.presupuesto.correo" tooltip="Copiar email" @click="copiar(data.presupuesto.correo!, 'Email')" />
          </div>
        </div>
        <div class="text-right">
          <Tag :value="data.estadoActual.estado" :severity="severidad(data.estadoActual.tipo)" />
          <p v-if="data.pendiente && data.motivo" class="m-0 mt-1 text-sm text-orange-600">Para recontactar ({{ textoMotivo(data.motivo) }})</p>
        </div>
      </div>

      <Message v-if="!data.seguible" severity="info" :closable="false" class="mb-3">
        Este presupuesto es anterior al inicio del seguimiento: se puede ver, pero no registrar contactos.
      </Message>
      <Message v-if="data.ventaSugerida" severity="success" :closable="false" class="mb-3">
        <div class="flex align-items-center justify-content-between flex-wrap gap-2 w-full">
          <span>El cliente tiene una venta del {{ fechaCorta(data.ventaSugerida.fecha) }}. ¿Compró por este presupuesto?</span>
          <AppButton size="small" label="Confirmar compra" icon="pi pi-check" :loading="confirmando" @click="confirmar" />
        </div>
      </Message>

      <div class="flex justify-content-between align-items-center mb-2">
        <h4 class="m-0">Historial</h4>
        <AppButton v-if="data.seguible" size="small" label="Registrar contacto" icon="pi pi-plus" @click="registrando = true" />
      </div>
      <p v-if="!data.contactos.length" class="text-color-secondary m-0">Todavía no se registraron contactos.</p>
      <ol v-else class="seguimiento-timeline">
        <li v-for="c in data.contactos" :key="c.id">
          <div class="flex align-items-center gap-2 flex-wrap">
            <Tag :value="c.estado" :severity="severidad(c.tipo)" />
            <span class="text-sm text-color-secondary">{{ fechaCorta(c.fecha) }} {{ hora(c.fechaHora) }} · {{ c.usuario }}</span>
          </div>
          <p v-if="c.nota" class="m-0 mt-1 seguimiento-nota">{{ c.nota }}</p>
          <p v-if="c.proximoContacto" class="m-0 mt-1 text-sm">Volver a contactar el {{ fechaCorta(c.proximoContacto) }}</p>
        </li>
      </ol>
    </div>
  </Dialog>
  <RegistrarContactoDialog :presupuesto="registrando && data ? data.presupuesto : null" @close="registrando = false" @saved="registrado" />
</template>

<style scoped>
.seguimiento-timeline { list-style: none; margin: 0; padding: 0 0 0 1rem; border-left: 2px solid var(--p-surface-300, #d4d4d8); }
.seguimiento-timeline li { position: relative; padding: 0 0 1rem 0.75rem; }
.seguimiento-timeline li::before {
  content: ''; position: absolute; left: -1.45rem; top: 0.45rem; width: 0.7rem; height: 0.7rem; border-radius: 50%;
  background: var(--p-primary-color, #16a34a); border: 2px solid var(--p-surface-0, #fff);
}
.seguimiento-nota { white-space: pre-wrap; overflow-wrap: anywhere; }
</style>
