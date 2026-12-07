<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import AppButton from '@/shared/components/AppButton.vue'
import PresupuestoPdfPreview from '@/shared/components/PresupuestoPdfPreview.vue'
import Column from 'primevue/column'
import DataTable from 'primevue/datatable'
import Message from 'primevue/message'
import Select from 'primevue/select'
import Tag from 'primevue/tag'
import AppIcon from '@/shared/components/AppIcon.vue'
import { faDownload, faEye, faPen, faTrash } from '@/shared/icons'
import { http, apiErrorMessage } from '@/shared/api/httpClient'
import { auth } from '@/auth'
import { confirmAction, notify } from '@/shared/uiFeedback'
import { TABLE_ROWS, TABLE_ROWS_OPTIONS } from '@/shared/tablePagination'
import { branchContext } from '@/branchContext'
import { usaSeguimientoPresupuestosActivo } from '@/sucursalConfig'
import {
  FILTROS_SEGUIMIENTO, abrirRecontactosDesdeQuery, etiquetaSeguimiento, filtrarPorSeguimiento, type FiltroSeguimiento,
} from '@/seguimientoPresupuestos'
import { SEGUIMIENTO_CAMBIADO } from '@/presupuesto/seguimiento/seguimientoApi'
import RecontactosDialog from '@/presupuesto/seguimiento/RecontactosDialog.vue'
import HistorialSeguimientoDialog from '@/presupuesto/seguimiento/HistorialSeguimientoDialog.vue'
import EstadosSeguimientoDialog from '@/presupuesto/seguimiento/EstadosSeguimientoDialog.vue'

const items = ref<any[]>([])
const loading = ref(true)
const error = ref('')
const previewUrl = ref('')
const previewTitle = ref('')
const previewLoading = ref(false)
const selectedId = ref<string | null>(null)
const previewPanelRef = ref<HTMLElement | null>(null)

const route = useRoute()
const router = useRouter()

// Seguimiento de presupuestos: todo depende de la bandera de la sucursal; sin ella la pantalla queda como siempre.
const seguimientoActivo = computed(() => usaSeguimientoPresupuestosActivo(branchContext.state.active, auth.state.user))
const puedeSeguir = computed(() => seguimientoActivo.value && auth.can('presupuestos', 'seguimiento'))
const esAdmin = computed(() => auth.state.user?.rol === 'Administrador')
const filtroSeguimiento = ref<FiltroSeguimiento>('todos')
const visibles = computed(() => seguimientoActivo.value ? filtrarPorSeguimiento(items.value, filtroSeguimiento.value) : items.value)
const pendientes = ref<{ pendientes: number; atrasados: number } | null>(null)
const recontactosVisible = ref(false)
const estadosVisible = ref(false)
const historialId = ref<string | null>(null)

async function cargarResumen() {
  if (!puedeSeguir.value) return
  try { pendientes.value = (await http.get('/presupuestos/seguimiento/resumen')).data }
  catch { pendientes.value = null }
}

function seguimientoCambiado() { load(); cargarResumen() }

function cerrarRecontactos() {
  recontactosVisible.value = false
  if (abrirRecontactosDesdeQuery(route.query)) {
    const { recontactos: _, ...resto } = route.query
    router.replace({ query: resto })
  }
}

const usd = (v: number) => new Intl.NumberFormat('es-AR', { style: 'currency', currency: 'USD' }).format(v)

async function load() {
  loading.value = true
  try {
    items.value = (await http.get('/presupuestos')).data
  } catch (e) {
    error.value = apiErrorMessage(e, 'No se pudieron cargar los presupuestos.')
  } finally {
    loading.value = false
  }
}

async function pdf(x: any) {
  const r = await http.get(`/presupuestos/${x.id}/pdf`, { responseType: 'blob' })
  const url = URL.createObjectURL(new Blob([r.data], { type: 'application/pdf' }))
  const a = document.createElement('a')
  a.href = url
  a.download = `Presupuesto-${String(x.numero).padStart(5, '0')}.pdf`
  a.click()
  URL.revokeObjectURL(url)
}

function closePreview() {
  if (previewUrl.value) URL.revokeObjectURL(previewUrl.value)
  previewUrl.value = ''
  previewTitle.value = ''
  previewLoading.value = false
  selectedId.value = null
}

function rowClass(data: any) {
  return data.id === selectedId.value ? 'presupuesto-row-selected' : ''
}

async function preview(x: any) {
  if (selectedId.value === x.id && !previewLoading.value) {
    closePreview()
    return
  }

  if (previewUrl.value) URL.revokeObjectURL(previewUrl.value)
  previewUrl.value = ''
  selectedId.value = x.id
  previewTitle.value = `Presupuesto #${String(x.numero).padStart(5, '0')}`
  previewLoading.value = true

  await nextTick()
  previewPanelRef.value?.scrollIntoView({ behavior: 'smooth', block: 'start' })

  try {
    const r = await http.get(`/presupuestos/${x.id}/pdf`, { responseType: 'blob' })
    previewUrl.value = URL.createObjectURL(new Blob([r.data], { type: 'application/pdf' }))
  } catch (e) {
    closePreview()
    notify(apiErrorMessage(e, 'No se pudo abrir la vista previa.'))
  } finally {
    previewLoading.value = false
  }
}

async function remove(x: any) {
  if (!await confirmAction({ title: 'Eliminar presupuesto', message: `¿Eliminar el presupuesto #${String(x.numero).padStart(5, '0')}?`, confirmText: 'Eliminar', danger: true })) return
  try {
    await http.delete(`/presupuestos/${x.id}`)
    if (selectedId.value === x.id) closePreview()
    await load()
  } catch (e) {
    notify(apiErrorMessage(e, 'No se pudo eliminar.'))
  }
}

onMounted(() => {
  load()
  cargarResumen()
  if (puedeSeguir.value && abrirRecontactosDesdeQuery(route.query)) recontactosVisible.value = true
  window.addEventListener(SEGUIMIENTO_CAMBIADO, seguimientoCambiado)
})
onBeforeUnmount(() => {
  closePreview()
  window.removeEventListener(SEGUIMIENTO_CAMBIADO, seguimientoCambiado)
})
</script>

<template>
  <section class="page compact-page">
    <div class="page-toolbar flex justify-content-between align-items-center flex-wrap gap-3">
      <p class="page-desc text-color-secondary m-0">Propuestas comerciales en USD listas para enviar.</p>
      <div class="flex flex-wrap gap-2 align-items-center">
        <template v-if="seguimientoActivo">
          <Select v-model="filtroSeguimiento" :options="FILTROS_SEGUIMIENTO" option-label="label" option-value="value"
            aria-label="Filtrar por seguimiento" class="filtro-seguimiento" style="width: 13rem" />
          <AppButton v-if="puedeSeguir" :label="`Recontactos (${pendientes?.pendientes ?? 0})`" icon="pi pi-phone"
            :severity="pendientes?.atrasados ? 'danger' : 'secondary'" :outlined="!pendientes?.pendientes"
            :tooltip="pendientes?.atrasados ? `${pendientes.atrasados} atrasados` : 'Presupuestos para recontactar'"
            @click="recontactosVisible = true" />
          <AppButton v-else no-permission label="Recontactos" icon="pi pi-phone" severity="secondary" outlined />
          <AppButton v-if="esAdmin" text severity="secondary" icon="pi pi-cog" tooltip="Administrar estados de seguimiento"
            aria-label="Administrar estados de seguimiento" @click="estadosVisible = true" />
        </template>
        <RouterLink v-if="auth.can('presupuestos', 'crear')" to="/presupuestos/nuevo">
          <AppButton label="Nuevo presupuesto" icon="pi pi-plus" />
        </RouterLink>
        <AppButton v-else no-permission label="Nuevo presupuesto" icon="pi pi-plus" />
      </div>
    </div>

    <Message v-if="error" severity="error" class="mb-3" :closable="false">{{ error }}</Message>
    <div v-else class="table-panel">
      <DataTable
        :value="visibles"
        :loading="loading"
        :row-class="rowClass"
        paginator
        :rows="TABLE_ROWS"
        :rows-per-page-options="TABLE_ROWS_OPTIONS"
        striped-rows
      >
        <template #empty>
          <div v-if="items.length" class="text-center py-5">
            <p class="font-bold mb-2">Ningún presupuesto coincide con el filtro de seguimiento</p>
            <AppButton label="Ver todos" severity="secondary" outlined @click="filtroSeguimiento = 'todos'" />
          </div>
          <div v-else class="text-center py-5">
            <p class="font-bold mb-2">Todavía no hay presupuestos</p>
            <p class="text-color-secondary mb-3">Armá una propuesta en USD lista para enviar al cliente.</p>
            <RouterLink v-if="auth.can('presupuestos', 'crear')" to="/presupuestos/nuevo">
              <AppButton label="Nuevo presupuesto" icon="pi pi-plus" />
            </RouterLink>
          </div>
        </template>
        <Column header="N.º">
          <template #body="{ data }"><b>#{{ String(data.numero).padStart(5, '0') }}</b></template>
        </Column>
        <Column header="Fecha">
          <template #body="{ data }">{{ new Date(data.fecha + 'T00:00:00').toLocaleDateString('es-AR') }}</template>
        </Column>
        <Column field="cliente" header="Cliente" body-class="cell-wrap" />
        <Column header="Contado" body-class="cell-num">
          <template #body="{ data }">{{ usd(data.totalContado) }}</template>
        </Column>
        <Column header="Financiado" body-class="cell-num">
          <template #body="{ data }">{{ usd(data.totalFinanciado) }}</template>
        </Column>
        <Column header="Vigencia">
          <template #body>24 horas</template>
        </Column>
        <Column v-if="seguimientoActivo" header="Seguimiento">
          <template #body="{ data }">
            <template v-if="etiquetaSeguimiento(data.seguimiento)">
              <button v-if="puedeSeguir" type="button" class="seguimiento-chip" :aria-label="`Ver seguimiento: ${data.seguimiento.estado}`"
                v-tooltip.top="etiquetaSeguimiento(data.seguimiento)!.detalle || 'Ver historial'" @click="historialId = data.id">
                <Tag :value="etiquetaSeguimiento(data.seguimiento)!.texto" :severity="etiquetaSeguimiento(data.seguimiento)!.severidad" />
              </button>
              <span v-else v-tooltip.top="etiquetaSeguimiento(data.seguimiento)!.detalle">
                <Tag :value="etiquetaSeguimiento(data.seguimiento)!.texto" :severity="etiquetaSeguimiento(data.seguimiento)!.severidad" />
              </span>
            </template>
            <small v-else class="text-color-secondary" v-tooltip.top="'Anterior al inicio del seguimiento'">—</small>
          </template>
        </Column>
        <Column header="" body-class="cell-actions">
          <template #body="{ data }">
            <div class="flex gap-1">
              <AppButton
                text
                rounded
                :severity="selectedId === data.id ? 'success' : 'secondary'"
                title="Visualizar presupuesto"
                @click="preview(data)"
              >
                <AppIcon :icon="faEye" />
              </AppButton>
              <AppButton text rounded severity="secondary" title="Descargar PDF" @click="pdf(data)">
                <AppIcon :icon="faDownload" />
              </AppButton>
              <RouterLink v-if="auth.can('presupuestos', 'editar')" :to="`/presupuestos/${data.id}/editar`">
                <AppButton text rounded severity="secondary" title="Editar presupuesto">
                  <AppIcon :icon="faPen" />
                </AppButton>
              </RouterLink>
              <AppButton v-if="auth.can('presupuestos', 'eliminar')" text rounded severity="danger" title="Eliminar presupuesto" @click="remove(data)">
                <AppIcon :icon="faTrash" />
              </AppButton>
            </div>
          </template>
        </Column>
      </DataTable>
    </div>

    <template v-if="puedeSeguir">
      <RecontactosDialog :visible="recontactosVisible" @close="cerrarRecontactos" @historial="id => historialId = id" />
      <HistorialSeguimientoDialog :presupuesto-id="historialId" @close="historialId = null" />
    </template>
    <EstadosSeguimientoDialog v-if="esAdmin && seguimientoActivo" :visible="estadosVisible" @close="estadosVisible = false" />

    <div v-if="selectedId" ref="previewPanelRef">
      <PresupuestoPdfPreview
        :title="previewTitle"
        :url="previewUrl"
        :loading="previewLoading"
        @close="closePreview"
      />
    </div>
  </section>
</template>

<style scoped>
.filtro-seguimiento { min-width: 12rem; }
.seguimiento-chip { background: none; border: 0; padding: 0; cursor: pointer; border-radius: 1rem; }
.seguimiento-chip:focus-visible { outline: 2px solid var(--p-primary-color, #16a34a); outline-offset: 2px; }
</style>
