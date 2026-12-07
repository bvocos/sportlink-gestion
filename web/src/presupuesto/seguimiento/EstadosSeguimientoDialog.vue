<script setup lang="ts">
import { ref, watch } from 'vue'
import Dialog from 'primevue/dialog'
import InputText from 'primevue/inputtext'
import Select from 'primevue/select'
import Tag from 'primevue/tag'
import AppButton from '@/shared/components/AppButton.vue'
import { http, apiErrorMessage } from '@/shared/api/httpClient'
import { confirmAction, notify } from '@/shared/uiFeedback'
import { moverEstado, puedeDesactivar, type EstadoSeguimiento, type TipoEstado } from '@/seguimientoPresupuestos'
import { avisarCambio, cargarEstados } from './seguimientoApi'

const props = defineProps<{ visible: boolean }>()
const emit = defineEmits<{ close: [] }>()

const TIPOS: { value: TipoEstado; label: string }[] = [
  { value: 'Abierto', label: 'Abierto (sigue el seguimiento)' },
  { value: 'Ganado', label: 'Ganado (compró)' },
  { value: 'Perdido', label: 'Perdido (no compra)' },
]
const estados = ref<EstadoSeguimiento[]>([])
const nuevo = ref<{ nombre: string; tipo: TipoEstado }>({ nombre: '', tipo: 'Abierto' })
const editando = ref<{ id: string; nombre: string; tipo: TipoEstado } | null>(null)
const ocupado = ref(false)

const severidad = (tipo: TipoEstado) => tipo === 'Ganado' ? 'success' : tipo === 'Perdido' ? 'secondary' : 'info'

async function cargar() {
  try { estados.value = await cargarEstados(true) }
  catch (e) { notify(apiErrorMessage(e, 'No se pudieron cargar los estados.')) }
}
watch(() => props.visible, v => { if (v) { editando.value = null; cargar() } }, { immediate: true })

async function ejecutar(accion: () => Promise<unknown>, ok: string, fallo: string) {
  if (ocupado.value) return
  ocupado.value = true
  try { await accion(); notify(ok, 'success'); avisarCambio(); await cargar(); return true }
  catch (e) { notify(apiErrorMessage(e, fallo)); return false }
  finally { ocupado.value = false }
}

async function crear() {
  if (!nuevo.value.nombre.trim()) { notify('Escribí el nombre del estado.'); return }
  if (await ejecutar(() => http.post('/presupuestos/seguimiento/estados', nuevo.value), 'Estado creado.', 'No se pudo crear el estado.'))
    nuevo.value = { nombre: '', tipo: 'Abierto' }
}

async function guardarEdicion() {
  const e = editando.value
  if (!e) return
  if (await ejecutar(() => http.put(`/presupuestos/seguimiento/estados/${e.id}`, { nombre: e.nombre, tipo: e.tipo }), 'Estado actualizado.', 'No se pudo actualizar el estado.'))
    editando.value = null
}

function alternar(x: EstadoSeguimiento) {
  return ejecutar(() => http.patch(`/presupuestos/seguimiento/estados/${x.id}/activo`, { activo: !x.activo }),
    x.activo ? 'Estado desactivado.' : 'Estado activado.', 'No se pudo cambiar el estado.')
}

async function eliminar(x: EstadoSeguimiento) {
  if (!await confirmAction({ title: 'Eliminar estado', message: `¿Eliminar el estado "${x.nombre}"?`, confirmText: 'Eliminar', danger: true })) return
  await ejecutar(() => http.delete(`/presupuestos/seguimiento/estados/${x.id}`), 'Estado eliminado.', 'No se pudo eliminar el estado.')
}

function mover(x: EstadoSeguimiento, delta: -1 | 1) {
  const activos = estados.value.filter(e => e.activo)
  return ejecutar(() => http.put('/presupuestos/seguimiento/estados/orden', { ids: moverEstado(activos, x.id, delta) }), 'Orden actualizado.', 'No se pudo reordenar.')
}
</script>

<template>
  <Dialog :visible="visible" modal header="Estados de seguimiento" :style="{ width: '44rem', maxWidth: '96vw' }" @update:visible="v => !v && emit('close')">
    <p class="m-0 mb-3 text-color-secondary">
      Los estados de tipo <b>Ganado</b> y <b>Perdido</b> cierran el seguimiento. Los que ya se usaron no se eliminan: se desactivan.
      Los estados del sistema se pueden renombrar y desactivar, pero no cambiar de tipo.
    </p>
    <ul class="estados-lista">
      <li v-for="(x, i) in estados" :key="x.id" :class="{ inactivo: !x.activo }">
        <template v-if="editando?.id === x.id">
          <InputText v-model="editando.nombre" maxlength="60" aria-label="Nombre del estado" style="flex: 1 1 10rem; width: auto" @keyup.enter="guardarEdicion" />
          <Select v-model="editando.tipo" :options="TIPOS" option-label="label" option-value="value" :disabled="x.esDelSistema" aria-label="Tipo" style="width: 14rem; max-width: 100%" />
          <AppButton size="small" icon="pi pi-check" tooltip="Guardar" :loading="ocupado" @click="guardarEdicion" />
          <AppButton size="small" icon="pi pi-times" text severity="secondary" tooltip="Cancelar" @click="editando = null" />
        </template>
        <template v-else>
          <div class="flex align-items-center gap-2 flex-1 flex-wrap">
            <b>{{ x.nombre }}</b>
            <Tag :value="x.tipo" :severity="severidad(x.tipo)" />
            <Tag v-if="!x.activo" value="Inactivo" severity="contrast" />
            <small v-if="x.esDelSistema" class="text-color-secondary">del sistema</small>
          </div>
          <template v-if="x.activo">
            <AppButton size="small" text severity="secondary" icon="pi pi-arrow-up" tooltip="Subir" :disabled="i === 0 || ocupado" @click="mover(x, -1)" />
            <AppButton size="small" text severity="secondary" icon="pi pi-arrow-down" tooltip="Bajar"
              :disabled="!estados[i + 1]?.activo || ocupado" @click="mover(x, 1)" />
          </template>
          <AppButton size="small" text severity="secondary" icon="pi pi-pencil" tooltip="Editar"
            @click="editando = { id: x.id, nombre: x.nombre, tipo: x.tipo }" />
          <AppButton size="small" text :severity="x.activo ? 'warn' : 'success'" :icon="x.activo ? 'pi pi-eye-slash' : 'pi pi-eye'"
            :tooltip="x.activo ? (puedeDesactivar(estados, x) ? 'Desactivar' : `Tiene que quedar al menos un estado ${x.tipo} activo`) : 'Activar'"
            :disabled="ocupado || (x.activo && !puedeDesactivar(estados, x))" @click="alternar(x)" />
          <AppButton v-if="!x.esDelSistema && !x.usado" size="small" text severity="danger" icon="pi pi-trash" tooltip="Eliminar"
            :disabled="ocupado" @click="eliminar(x)" />
        </template>
      </li>
    </ul>
    <form class="flex flex-wrap gap-2 mt-3 align-items-center" @submit.prevent="crear">
      <InputText v-model="nuevo.nombre" maxlength="60" placeholder="Nuevo estado (ej.: Pidió visita)" aria-label="Nombre del nuevo estado" style="flex: 1 1 14rem; width: auto" />
      <Select v-model="nuevo.tipo" :options="TIPOS" option-label="label" option-value="value" aria-label="Tipo del nuevo estado" style="width: 16rem; max-width: 100%" />
      <AppButton type="submit" label="Agregar" icon="pi pi-plus" :loading="ocupado" />
    </form>
  </Dialog>
</template>

<style scoped>
.estados-lista { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 0.35rem; }
.estados-lista li {
  display: flex; align-items: center; gap: 0.35rem; padding: 0.4rem 0.6rem; flex-wrap: wrap;
  border: 1px solid var(--p-surface-200, #e4e4e7); border-radius: 0.45rem;
}
.estados-lista li.inactivo { opacity: 0.65; }
</style>
