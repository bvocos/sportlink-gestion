<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import Checkbox from 'primevue/checkbox'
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
import CambioMonedaDialog from '@/contabilidad/CambioMonedaDialog.vue'
import RegistrarCajaDialog from '@/contabilidad/RegistrarCajaDialog.vue'
import { unirComoCambio } from '@/contabilidad/api'
import {
  ESTADOS_PARTIDA, ETIQUETAS_RUBRO, RUBROS, estadoVisible, formatFecha, formatMoneda, motivoNoRegistrarEnCaja, motivoNoUnir, ofrecerRegistrarAhora,
  severidadPartida, textoComision, type Rubro,
} from '@/contabilidad/contabilidad'

const route = useRoute()
const router = useRouter()
const hoy = isoDate()

type Totales = { ingresos: number; egresos: number; cantidad: number }
const items = ref<any[]>([])
const total = ref(0)
const totales = ref<{ ars: Totales; usd: Totales; comisionesUsd: number; fueraDeCaja?: { ars: Totales; usd: Totales } } | null>(null)
const page = ref(1)
const pageSize = ref(20)
const first = computed(() => tableFirst(page.value, pageSize.value))
const orden = ref<{ campo: string; desc: boolean }>({ campo: 'fecha', desc: false })
const loading = ref(false)
const loadError = ref('')
const exportando = ref(false)

const filtrosVacios = () => ({ rubro: null as string | null, estado: null as string | null, moneda: null as string | null, desde: '', hasta: '', buscar: '', fueraDeCaja: null as string | null })
const q = (k: string) => (typeof route.query[k] === 'string' ? route.query[k] as string : null)
const filters = ref({
  ...filtrosVacios(),
  // Desde el flujo ("Ver registros") o desde /gastos llegan rubro, fueraDeCaja y el rango.
  rubro: RUBROS.includes(q('rubro') as Rubro) ? q('rubro') : null,
  fueraDeCaja: q('fueraDeCaja') === 'true' || q('fueraDeCaja') === 'false' ? q('fueraDeCaja') : null,
  desde: q('desde') ?? '', hasta: q('hasta') ?? '',
  estado: typeof route.query.estado === 'string' ? route.query.estado : null,
  buscar: typeof route.query.buscar === 'string' ? route.query.buscar : '',
})

const opcionesRubro = RUBROS.map(r => ({ value: r, label: ETIQUETAS_RUBRO[r] }))
const opcionesEstado = ESTADOS_PARTIDA.map(e => ({ value: e, label: e === 'Realizada' ? 'Realizada (conciliada)' : e }))
const opcionesMoneda = [{ value: 'ARS', label: 'Pesos' }, { value: 'USD', label: 'Dólares' }]
const opcionesFueraDeCaja = [{ value: 'true', label: 'Solo registros fuera de Caja' }, { value: 'false', label: 'Sin registros fuera de Caja' }]

function params() {
  const f = filters.value
  return {
    rubro: f.rubro ?? undefined, estado: f.estado ?? undefined, moneda: f.moneda ?? undefined,
    desde: f.desde || undefined, hasta: f.hasta || undefined, buscar: searchQuery(f.buscar) ?? undefined,
    fueraDeCaja: f.fueraDeCaja ?? undefined,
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
    // La selección (para unir como cambio) sigue solo con las filas que siguen en la página, ya actualizadas.
    seleccion.value = data.items.filter((i: any) => seleccion.value.some(s => s.id === i.id))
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

const rubroNueva = ref<Rubro | null>(null)

function nueva(rubro: Rubro | null = null) {
  editando.value = null
  rubroNueva.value = rubro
  dialogVisible.value = true
}

function editar(p: any) {
  editando.value = p
  dialogVisible.value = true
}

// ── Registrar en Caja (Fase 3b) ─────────────────────────────────────────
const registrarVisible = ref(false)
const aRegistrar = ref<any | null>(null)
const puedeRegistrar = computed(() => auth.can('contabilidad', 'conciliar') && auth.can('caja', 'crear'))

function registrar(p: any) {
  aRegistrar.value = p
  registrarVisible.value = true
}

function registrada(r: { movimiento: any }) {
  notify(`Registrada en Caja (${r.movimiento.cuentaNombre}) y conciliada.`, 'success')
  load()
}

async function guardada(p: any) {
  const eraNueva = !editando.value
  notify('Partida guardada.', 'success')
  load()
  // Un egreso nuevo con fecha de hoy o anterior: se ofrece registrarlo en Caja ya (si no, queda pendiente).
  if (eraNueva && p && puedeRegistrar.value && ofrecerRegistrarAhora(p, hoy) && await confirmAction({
    title: 'Registrar en Caja ahora',
    message: `“${p.concepto}” por ${formatMoneda(p.importe, p.moneda)} tiene fecha ${formatFecha(p.fecha)}. ¿Ya se pagó? Podés registrarlo en Caja ahora; si no, queda pendiente.`,
    confirmText: 'Registrar en Caja',
  })) registrar(p)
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
  const pata = p.rubro === 'CambioMoneda'
    ? ' Es una pata de un cambio de moneda: solo se desconcilia esta pata. La otra sigue como está (conciliada o pendiente); desconciliala aparte si hace falta.'
    : ''
  if (!await confirmAction({ title: 'Desconciliar', message: `“${p.concepto}” vuelve a quedar pendiente y el movimiento de Caja queda libre.${pata} ¿Seguimos?`, confirmText: 'Desconciliar' })) return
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

// ── Cambio de moneda (F-22) ─────────────────────────────────────────────
const cambioVisible = ref(false)
const seleccion = ref<any[]>([])
const motivoUnir = computed(() => motivoNoUnir(seleccion.value))
const uniendo = ref(false)

function cambioCreado() {
  notify('Cambio de moneda cargado: dos patas, una en cada moneda.', 'success')
  load()
}

async function unir() {
  if (motivoUnir.value) return
  const [a, b] = seleccion.value
  const linea = (p: any) => `“${p.concepto}” (${p.tipo === 'Ingreso' ? 'entra' : 'sale'} ${formatMoneda(p.importe, p.moneda)}, ${formatFecha(p.fecha)})`
  if (!await confirmAction({
    title: 'Unir como cambio de moneda',
    message: `${linea(a)} y ${linea(b)} pasan al rubro Cambio de moneda, con la cotización que sale de los dos importes. Cada una conserva su fecha, su moneda y su importe; si alguna tenía comisión, se borra. ¿Unir?`,
    confirmText: 'Unir',
  })) return
  uniendo.value = true
  try {
    const r = await unirComoCambio([a.id, b.id])
    notify(`Unidas como cambio de moneda (cotización ${formatMoneda(r.cotizacion, 'ARS')}).`, 'success')
    seleccion.value = []
    load()
  } catch (e: any) {
    notify(apiErrorMessage(e, 'No se pudieron unir.'))
  } finally {
    uniendo.value = false
  }
}

// Columnas opcionales de la comisión (F-21): informativas, no cambian el flujo.
const verComision = ref(localStorage.getItem('contabilidad.partidas.verComision') === '1')
function alternarComision(v: boolean) {
  verComision.value = v
  localStorage.setItem('contabilidad.partidas.verComision', v ? '1' : '0')
}

const hayFiltros = computed(() => {
  const f = filters.value
  return !!(f.rubro || f.estado || f.moneda || f.desde || f.hasta || f.fueraDeCaja || searchQuery(f.buscar))
})

onMounted(() => {
  load()
  if (route.query.nueva === '1' && auth.can('contabilidad', 'crear')) nueva(filters.value.rubro as Rubro | null)
})
useDebouncedSearch(computed({ get: () => filters.value.buscar, set: v => { filters.value.buscar = v } }), () => load(true))
useImmediateFilters([() => filters.value.rubro, () => filters.value.estado, () => filters.value.moneda, () => filters.value.desde, () => filters.value.hasta,
  () => filters.value.fueraDeCaja], () => load(true))
</script>

<template>
  <section class="page compact-page">
    <div class="page-toolbar flex justify-content-between align-items-center flex-wrap gap-2">
      <p class="page-desc text-color-secondary m-0">
        Ingresos y egresos previstos que no salen de Ventas ni de Cuotas. Al pasar por Caja se concilian con el movimiento real.
      </p>
      <div class="flex gap-2">
        <AppButton label="Exportar CSV" :icon="faDownload" size="small" severity="secondary" :loading="exportando" :no-permission="!auth.can('contabilidad', 'exportar')" @click="exportar" />
        <AppButton v-if="seleccion.length" :label="`Unir como cambio (${seleccion.length})`" size="small" severity="secondary" :loading="uniendo"
          :disabled="!!motivoUnir" :title="motivoUnir ?? 'Unir las dos partidas como las patas de un cambio de moneda'"
          :no-permission="!auth.can('contabilidad', 'editar')" @click="unir" />
        <AppButton label="Cambio de moneda" icon="pi pi-arrow-right-arrow-left" size="small" severity="secondary" :no-permission="!auth.can('contabilidad', 'crear')" @click="cambioVisible = true" />
        <AppButton label="Nuevo gasto" icon="pi pi-plus" size="small" severity="secondary" :no-permission="!auth.can('contabilidad', 'crear')" @click="nueva('GastoOperativo')" />
        <AppButton label="Nueva partida" icon="pi pi-plus" size="small" :no-permission="!auth.can('contabilidad', 'crear')" @click="nueva()" />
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
        <div class="field col-12 md:col-6 xl:col-2">
          <label for="partidas-fuera">Fuera de Caja</label>
          <Select id="partidas-fuera" v-model="filters.fueraDeCaja" :options="opcionesFueraDeCaja" option-label="label" option-value="value" show-clear placeholder="Todas" />
        </div>
        <div class="field col-12 md:col-6 xl:col-2">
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
        <article v-if="totales.comisionesUsd || verComision" class="card metric">
          <small>Comisiones (informativas, sin anuladas)</small>
          <strong>{{ formatMoneda(totales.comisionesUsd, 'USD') }}</strong>
          <em>De los cobros del filtro. No cambian el flujo (F-21).</em>
        </article>
      </div>
      <div v-if="totales?.fueraDeCaja && (totales.fueraDeCaja.ars.cantidad || totales.fueraDeCaja.usd.cantidad)" class="card partidas-fuera mb-3">
        <b>Registros fuera de Caja</b> <small class="text-color-secondary">(no suman a ingresos ni egresos, ni a ningún saldo · F-19)</small>
        <span v-for="m in (['usd', 'ars'] as const)" :key="m">
          <template v-if="totales.fueraDeCaja[m].cantidad">
            {{ m === 'usd' ? 'Dólares' : 'Pesos' }}: +{{ formatMoneda(totales.fueraDeCaja[m].ingresos, m === 'usd' ? 'USD' : 'ARS') }} /
            −{{ formatMoneda(totales.fueraDeCaja[m].egresos, m === 'usd' ? 'USD' : 'ARS') }} · {{ pluralize(totales.fueraDeCaja[m].cantidad, 'registro', 'registros') }}
          </template>
        </span>
      </div>

      <div class="flex justify-content-between align-items-center flex-wrap gap-2 mb-2">
        <small v-if="seleccion.length" class="text-color-secondary">
          {{ motivoUnir ?? 'Listas para unir como cambio de moneda.' }}
          <button type="button" class="link-button" @click="seleccion = []">Limpiar selección</button>
        </small>
        <span v-else />
        <label class="flex align-items-center gap-2 text-sm">
          <Checkbox :model-value="verComision" binary input-id="partidas-ver-comision" @update:model-value="alternarComision" />
          Ver importe de venta y comisión
        </label>
      </div>

      <div class="table-panel">
        <DataTable :value="items" :loading="loading" lazy paginator :rows="pageSize" :total-records="total" :first="first"
          :rows-per-page-options="TABLE_ROWS_OPTIONS" striped-rows sort-field="fecha" :sort-order="1" removable-sort
          v-model:selection="seleccion" data-key="id" @page="onPage" @sort="onSort">
          <template #empty>
            <div class="text-center py-5">
              <p class="font-bold mb-2">{{ hayFiltros ? 'Ningún resultado' : 'Todavía no hay partidas' }}</p>
              <p class="text-color-secondary mb-3">
                {{ hayFiltros ? 'Probá ajustar los filtros.' : 'Cargá los ingresos y egresos previstos (financiamiento, importación, impuestos…) para verlos en el flujo.' }}
              </p>
              <AppButton v-if="!hayFiltros && auth.can('contabilidad', 'crear')" label="Nueva partida" icon="pi pi-plus" size="small" @click="nueva()" />
            </div>
          </template>
          <Column selection-mode="multiple" header-style="width: 2.5rem" :pt="{ headerCheckbox: { style: 'display:none' } }" />
          <Column field="fecha" header="Fecha" sortable>
            <template #body="{ data: p }">
              {{ formatFecha(p.fecha) }}
              <small v-if="p.fechaReal && p.fechaReal !== p.fecha" class="block text-color-secondary">real {{ formatFecha(p.fechaReal) }}</small>
            </template>
          </Column>
          <Column field="rubro" header="Rubro" sortable>
            <template #body="{ data: p }">
              <Tag v-if="p.rubro === 'CambioMoneda'" :value="p.rubroEtiqueta" severity="info" icon="pi pi-arrow-right-arrow-left" />
              <Tag v-else :value="p.rubroEtiqueta" :severity="p.tipo === 'Ingreso' ? 'success' : 'warn'" />
              <small v-if="p.rubro === 'CambioMoneda'" class="block text-color-secondary">pata que {{ p.tipo === 'Ingreso' ? 'entra' : 'sale' }}</small>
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
              <small v-if="!verComision && p.comision != null" class="block text-color-secondary">{{ textoComision(p) }}</small>
            </template>
          </Column>
          <Column v-if="verComision" field="importeVenta" header="Importe de venta" sortable body-class="cell-num">
            <template #body="{ data: p }">{{ p.importeVenta != null ? formatMoneda(p.importeVenta, 'USD') : '' }}</template>
          </Column>
          <Column v-if="verComision" field="comision" header="Comisión" sortable body-class="cell-num">
            <template #body="{ data: p }">{{ p.comision != null ? formatMoneda(p.comision, 'USD') : '' }}</template>
          </Column>
          <Column field="estado" header="Estado" sortable>
            <template #body="{ data: p }">
              <Tag :value="estadoVisible(p)" :severity="severidadPartida(estadoVisible(p))" />
              <Tag v-if="p.fueraDeCaja" value="Fuera de Caja" severity="warn" class="ml-1"
                title="Registro fuera de Caja (F-19): un hecho que no pasó por Caja. No suma al flujo ni a ningún saldo." />
            </template>
          </Column>
          <Column header="" body-class="cell-actions">
            <template #body="{ data: p }">
              <div class="flex gap-1 align-items-center">
                <template v-if="p.estado !== 'Anulada'">
                  <AppButton v-if="puedeRegistrar && !motivoNoRegistrarEnCaja(p)" label="Registrar en Caja" size="small" text @click="registrar(p)" />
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

    <PartidaDialog v-model:visible="dialogVisible" :partida="editando" :hoy="hoy" :rubro-inicial="rubroNueva" @saved="guardada" />
    <RegistrarCajaDialog v-model:visible="registrarVisible" :partida="aRegistrar" :hoy="hoy" @saved="registrada" />
    <ConciliarDialog v-model:visible="conciliarVisible" :partida="aConciliar" @saved="conciliada" />
    <CambioMonedaDialog v-model:visible="cambioVisible" :hoy="hoy" @saved="cambioCreado" />
  </section>
</template>

<style scoped>
.partidas-totales { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 12px; margin-bottom: 12px; }
.partidas-totales .metric strong { font-size: 18px; }
.partidas-fuera { display: flex; flex-wrap: wrap; gap: 6px 16px; align-items: baseline; padding: 10px 14px; font-size: 13px; border-left: 4px solid #c9a227; }
@media (max-width: 650px) { .partidas-totales { grid-template-columns: 1fr; } }
</style>
