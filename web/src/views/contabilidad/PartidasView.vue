<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import Column from 'primevue/column'
import DataTable from 'primevue/datatable'
import InputText from 'primevue/inputtext'
import Message from 'primevue/message'
import Panel from 'primevue/panel'
import Select from 'primevue/select'
import Tag from 'primevue/tag'
import AppButton from '@/shared/components/AppButton.vue'
import AppDatePicker from '@/shared/components/AppDatePicker.vue'
import AppIcon from '@/shared/components/AppIcon.vue'
import { faDownload, faPen, faTrash } from '@/shared/icons'
import { auth } from '@/auth'
import { http, apiErrorMessage } from '@/shared/api/httpClient'
import { downloadBlob } from '@/shared/csv'
import { isoDate } from '@/shared/dateFilters'
import { pluralize } from '@/shared/formatters'
import { confirmAction, notify } from '@/shared/uiFeedback'
import { isSearchFilterActive, searchQuery, useDebouncedSearch, useImmediateFilters } from '@/shared/composables/useFilterTriggers'
import { TABLE_ROWS_OPTIONS, tableFirst, type DataTablePageEvent } from '@/shared/tablePagination'
import PartidaDialog from '@/contabilidad/PartidaDialog.vue'
import ConciliarDialog from '@/contabilidad/ConciliarDialog.vue'
import {
  ESTADOS_PARTIDA, ETIQUETAS_RUBRO, RUBROS, estadoVisible, formatFecha, formatMoneda, severidadPartida,
} from '@/contabilidad/contabilidad'

const route = useRoute()
const router = useRouter()
const hoy = isoDate()

type Totales = { ingresos: number; egresos: number; cantidad: number }
const items = ref<any[]>([])
const total = ref(0)
const totales = ref<{ ars: Totales; usd: Totales } | null>(null)
const page = ref(1)
const pageSize = ref(20)
const first = computed(() => tableFirst(page.value, pageSize.value))
const orden = ref<{ campo: string; desc: boolean }>({ campo: 'fecha', desc: false })
const loading = ref(false)
const loadError = ref('')
const exportando = ref(false)

const filtrosVacios = () => ({ rubro: null as string | null, estado: null as string | null, moneda: null as string | null, desde: '', hasta: '', buscar: '' })
const filters = ref({
  ...filtrosVacios(),
  estado: typeof route.query.estado === 'string' ? route.query.estado : null,
  buscar: typeof route.query.buscar === 'string' ? route.query.buscar : '',
})

const opcionesRubro = RUBROS.map(r => ({ value: r, label: ETIQUETAS_RUBRO[r] }))
const opcionesEstado = ESTADOS_PARTIDA.map(e => ({ value: e, label: e === 'Realizada' ? 'Realizada (conciliada)' : e }))
const opcionesMoneda = [{ value: 'ARS', label: 'Pesos' }, { value: 'USD', label: 'Dólares' }]

function params() {
  const f = filters.value
  return {
    rubro: f.rubro ?? undefined, estado: f.estado ?? undefined, moneda: f.moneda ?? undefined,
    desde: f.desde || undefined, hasta: f.hasta || undefined, buscar: searchQuery(f.buscar) ?? undefined,
    orden: orden.value.campo, desc: orden.value.desc,
  }
}

async function load(reset = false) {
  if (reset) page.value = 1
  loading.value = true
  loadError.value = ''
  try {
    const { data } = await http.get('/contabilidad/partidas', { params: { ...params(), page: page.value, pageSize: pageSize.value } })
    items.value = data.items
    total.value = data.total
    totales.value = data.totales
  } catch (e: any) {
    loadError.value = apiErrorMessage(e, 'No se pudieron cargar las partidas.')
  } finally {
    loading.value = false
  }
}

function onPage(event: DataTablePageEvent) {
  page.value = event.page + 1
  pageSize.value = event.rows
  load()
}

function onSort(event: { sortField?: unknown; sortOrder?: number | null }) {
  orden.value = { campo: typeof event.sortField === 'string' ? event.sortField : 'fecha', desc: event.sortOrder === -1 }
  load(true)
}

function resetFilters() {
  filters.value = filtrosVacios()
  router.replace({ query: {} })
  load(true)
}

async function exportar() {
  exportando.value = true
  try {
    const { data } = await http.get('/contabilidad/partidas/export', { params: params(), responseType: 'blob' })
    downloadBlob(data, `partidas-${hoy}.csv`)
  } catch (e: any) {
    notify(apiErrorMessage(e, 'No se pudo exportar.'))
  } finally {
    exportando.value = false
  }
}

// ── Alta, edición y acciones ─────────────────────────────────────────────
const dialogVisible = ref(false)
const editando = ref<any | null>(null)
const conciliarVisible = ref(false)
const aConciliar = ref<any | null>(null)

function nueva() {
  editando.value = null
  dialogVisible.value = true
}

function editar(p: any) {
  editando.value = p
  dialogVisible.value = true
}

function guardada() {
  notify('Partida guardada.', 'success')
  load()
}

function conciliar(p: any) {
  aConciliar.value = p
  conciliarVisible.value = true
}

function conciliada() {
  notify('Partida conciliada con Caja.', 'success')
  load()
}

async function desconciliar(p: any) {
  if (!await confirmAction({ title: 'Desconciliar', message: `“${p.concepto}” vuelve a quedar pendiente y el movimiento de Caja queda libre. ¿Seguimos?`, confirmText: 'Desconciliar' })) return
  try {
    await http.post(`/contabilidad/partidas/${p.id}/desconciliar`)
    load()
  } catch (e: any) {
    notify(apiErrorMessage(e, 'No se pudo desconciliar.'))
  }
}

async function anular(p: any) {
  const extra = p.movimientoCajaId ? ' También se desvincula del movimiento de Caja (el movimiento no se toca).' : ''
  if (!await confirmAction({ title: 'Anular partida', message: `“${p.concepto}” por ${formatMoneda(p.importe, p.moneda)} deja de sumar en el flujo.${extra} ¿Anular?`, confirmText: 'Anular', danger: true })) return
  try {
    await http.post(`/contabilidad/partidas/${p.id}/anular`)
    load()
  } catch (e: any) {
    notify(apiErrorMessage(e, 'No se pudo anular la partida.'))
  }
}

async function eliminar(p: any) {
  if (!await confirmAction({ title: 'Eliminar partida', message: `¿Eliminar “${p.concepto}”? No se puede deshacer (queda en la auditoría).`, confirmText: 'Eliminar', danger: true })) return
  try {
    await http.delete(`/contabilidad/partidas/${p.id}`)
    load()
  } catch (e: any) {
    notify(apiErrorMessage(e, 'No se pudo eliminar la partida.'))
  }
}

const hayFiltros = computed(() => {
  const f = filters.value
  return !!(f.rubro || f.estado || f.moneda || f.desde || f.hasta || searchQuery(f.buscar))
})

onMounted(() => {
  load()
  if (route.query.nueva === '1' && auth.can('contabilidad', 'crear')) nueva()
})
useDebouncedSearch(computed({ get: () => filters.value.buscar, set: v => { filters.value.buscar = v } }), () => load(true))
useImmediateFilters([() => filters.value.rubro, () => filters.value.estado, () => filters.value.moneda, () => filters.value.desde, () => filters.value.hasta], () => load(true))
</script>

<template>
  <section class="page compact-page">
    <div class="page-toolbar flex justify-content-between align-items-center flex-wrap gap-2">
      <p class="page-desc text-color-secondary m-0">
        Ingresos y egresos previstos que no salen de Ventas ni de Cuotas. Al pasar por Caja se concilian con el movimiento real.
      </p>
      <div class="flex gap-2">
        <AppButton label="Exportar CSV" :icon="faDownload" size="small" severity="secondary" :loading="exportando" :no-permission="!auth.can('contabilidad', 'exportar')" @click="exportar" />
        <AppButton label="Nueva partida" icon="pi pi-plus" size="small" :no-permission="!auth.can('contabilidad', 'crear')" @click="nueva" />
      </div>
    </div>

    <Panel class="filter-panel filter-panel-inline">
      <div class="grid formgrid p-fluid filter-form filter-form-inline">
        <div class="field col-12 md:col-4 xl:col-2">
          <label for="partidas-rubro">Rubro</label>
          <Select id="partidas-rubro" v-model="filters.rubro" :options="opcionesRubro" option-label="label" option-value="value" show-clear placeholder="Todos" />
        </div>
        <div class="field col-12 md:col-4 xl:col-2">
          <label for="partidas-estado">Estado</label>
          <Select id="partidas-estado" v-model="filters.estado" :options="opcionesEstado" option-label="label" option-value="value" show-clear placeholder="Todos" />
        </div>
        <div class="field col-12 md:col-4 xl:col-1">
          <label for="partidas-moneda">Moneda</label>
          <Select id="partidas-moneda" v-model="filters.moneda" :options="opcionesMoneda" option-label="label" option-value="value" show-clear placeholder="Ambas" />
        </div>
        <div class="field col-12 md:col-6 xl:col-2">
          <label for="partidas-desde">Desde</label>
          <AppDatePicker id="partidas-desde" v-model="filters.desde" />
        </div>
        <div class="field col-12 md:col-6 xl:col-2">
          <label for="partidas-hasta">Hasta</label>
          <AppDatePicker id="partidas-hasta" v-model="filters.hasta" />
        </div>
        <div class="field col-12 md:col-8 xl:col-2">
          <label for="partidas-buscar">Buscar</label>
          <InputText id="partidas-buscar" v-model="filters.buscar" type="search" placeholder="Concepto, detalle o nota" />
          <small v-if="filters.buscar.trim() && !isSearchFilterActive(filters.buscar)" class="text-color-secondary">Escribí al menos 3 caracteres</small>
        </div>
        <div class="field col-12 md:col-4 xl:col-1 filter-actions flex align-items-end justify-content-end">
          <AppButton type="button" label="Restablecer" icon="pi pi-filter-slash" severity="secondary" size="small" @click="resetFilters" />
        </div>
      </div>
    </Panel>

    <Message v-if="loadError" severity="error" class="mb-3" :closable="false">
      {{ loadError }}
      <AppButton label="Reintentar" size="small" severity="secondary" class="ml-2" @click="load()" />
    </Message>

    <template v-else>
      <div v-if="totales" class="summary-metrics partidas-totales">
        <article class="card metric">
          <small>Pesos (sin anuladas)</small>
          <strong>+{{ formatMoneda(totales.ars.ingresos, 'ARS') }} / −{{ formatMoneda(totales.ars.egresos, 'ARS') }}</strong>
          <em>{{ pluralize(totales.ars.cantidad, 'partida', 'partidas') }}</em>
        </article>
        <article class="card metric">
          <small>Dólares (sin anuladas)</small>
          <strong>+{{ formatMoneda(totales.usd.ingresos, 'USD') }} / −{{ formatMoneda(totales.usd.egresos, 'USD') }}</strong>
          <em>{{ pluralize(totales.usd.cantidad, 'partida', 'partidas') }}</em>
        </article>
      </div>

      <div class="table-panel">
        <DataTable :value="items" :loading="loading" lazy paginator :rows="pageSize" :total-records="total" :first="first"
          :rows-per-page-options="TABLE_ROWS_OPTIONS" striped-rows sort-field="fecha" :sort-order="1" removable-sort
          @page="onPage" @sort="onSort">
          <template #empty>
            <div class="text-center py-5">
              <p class="font-bold mb-2">{{ hayFiltros ? 'Ningún resultado' : 'Todavía no hay partidas' }}</p>
              <p class="text-color-secondary mb-3">
                {{ hayFiltros ? 'Probá ajustar los filtros.' : 'Cargá los ingresos y egresos previstos (financiamiento, importación, impuestos…) para verlos en el flujo.' }}
              </p>
              <AppButton v-if="!hayFiltros && auth.can('contabilidad', 'crear')" label="Nueva partida" icon="pi pi-plus" size="small" @click="nueva" />
            </div>
          </template>
          <Column field="fecha" header="Fecha" sortable>
            <template #body="{ data: p }">
              {{ formatFecha(p.fecha) }}
              <small v-if="p.fechaReal && p.fechaReal !== p.fecha" class="block text-color-secondary">real {{ formatFecha(p.fechaReal) }}</small>
            </template>
          </Column>
          <Column field="rubro" header="Rubro" sortable>
            <template #body="{ data: p }">
              <Tag :value="p.rubroEtiqueta" :severity="p.tipo === 'Ingreso' ? 'success' : 'warn'" />
            </template>
          </Column>
          <Column field="concepto" header="Concepto" sortable body-class="cell-wrap">
            <template #body="{ data: p }">
              <b>{{ p.concepto }}</b>
              <small v-if="p.detalle" class="block text-color-secondary">{{ p.detalle }}</small>
            </template>
          </Column>
          <Column field="importe" header="Importe" sortable body-class="cell-num">
            <template #body="{ data: p }">
              <b>{{ p.tipo === 'Egreso' ? '−' : '' }}{{ formatMoneda(p.importe, p.moneda) }}</b>
              <small v-if="p.moneda === 'ARS' && p.importeUsd" class="block text-color-secondary">≈ {{ formatMoneda(p.importeUsd, 'USD') }}</small>
            </template>
          </Column>
          <Column field="estado" header="Estado" sortable>
            <template #body="{ data: p }">
              <Tag :value="estadoVisible(p)" :severity="severidadPartida(estadoVisible(p))" />
            </template>
          </Column>
          <Column header="" body-class="cell-actions">
            <template #body="{ data: p }">
              <div class="flex gap-1 align-items-center">
                <template v-if="p.estado !== 'Anulada'">
                  <AppButton v-if="!p.movimientoCajaId && auth.can('contabilidad', 'conciliar')" label="Conciliar" size="small" text @click="conciliar(p)" />
                  <AppButton v-if="p.movimientoCajaId && auth.can('contabilidad', 'conciliar')" label="Desconciliar" size="small" text severity="secondary" @click="desconciliar(p)" />
                  <AppButton v-if="auth.can('contabilidad', 'editar')" text rounded severity="secondary" aria-label="Editar partida" @click="editar(p)">
                    <AppIcon :icon="faPen" />
                  </AppButton>
                  <AppButton v-if="auth.can('contabilidad', 'editar')" label="Anular" size="small" text severity="danger"
                    :no-permission="!!p.movimientoCajaId && !auth.can('contabilidad', 'conciliar')" @click="anular(p)" />
                </template>
                <AppButton v-if="p.estado !== 'Realizada' && auth.can('contabilidad', 'eliminar')" text rounded severity="danger" aria-label="Eliminar partida" @click="eliminar(p)">
                  <AppIcon :icon="faTrash" />
                </AppButton>
              </div>
            </template>
          </Column>
        </DataTable>
      </div>
    </template>

    <PartidaDialog v-model:visible="dialogVisible" :partida="editando" :hoy="hoy" @saved="guardada" />
    <ConciliarDialog v-model:visible="conciliarVisible" :partida="aConciliar" @saved="conciliada" />
  </section>
</template>

<style scoped>
.partidas-totales { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 12px; margin-bottom: 12px; }
.partidas-totales .metric strong { font-size: 18px; }
@media (max-width: 650px) { .partidas-totales { grid-template-columns: 1fr; } }
</style>
