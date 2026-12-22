<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import { useRouter } from 'vue-router'
import Checkbox from 'primevue/checkbox'
import Column from 'primevue/column'
import DataTable from 'primevue/datatable'
import Dialog from 'primevue/dialog'
import Message from 'primevue/message'
import Panel from 'primevue/panel'
import SelectButton from 'primevue/selectbutton'
import Tag from 'primevue/tag'
import ToggleSwitch from 'primevue/toggleswitch'
import AppButton from '@/shared/components/AppButton.vue'
import AppDatePicker from '@/shared/components/AppDatePicker.vue'
import { auth } from '@/auth'
import { http, apiErrorMessage } from '@/shared/api/httpClient'
import { pluralize } from '@/shared/formatters'
import FormulaInfo from '@/contabilidad/FormulaInfo.vue'
import { cargarCatalogo } from '@/contabilidad/api'
import {
  agruparColumnas, claseFila, columnasConDatos, columnasDeRubro, etiquetaEstado, etiquetaOrigen, etiquetaTramo,
  formatCelda, formatDia, formatFecha, formatMoneda, formulaDe, severidadEstado, textoRegistrosFueraDeCaja,
  type ColumnaMeta, type FilaFlujo, type FlujoResponse, type FormulaContable, type Moneda, type MonedaDia,
} from '@/contabilidad/contabilidad'

const router = useRouter()
const data = ref<FlujoResponse | null>(null)
const formulas = ref<FormulaContable[]>([])
const loading = ref(false)
const loadError = ref('')
const filters = ref({ desde: '', hasta: '', incluirVencidosEnHoy: false })
const vista = ref<'Ambas' | Moneda>('Ambas')
const soloConDatos = ref(true)
const vistas = [
  { label: 'Pesos y dólares', value: 'Ambas' },
  { label: 'Solo pesos', value: 'ARS' },
  { label: 'Solo dólares', value: 'USD' },
]

const monedas = computed<Moneda[]>(() => vista.value === 'Ambas' ? ['ARS', 'USD'] : [vista.value])
const columnasVisibles = computed<ColumnaMeta[]>(() => {
  if (!data.value) return []
  return soloConDatos.value ? columnasConDatos(data.value.columnas, data.value.filas) : columnasDeRubro(data.value.columnas)
})
const grupos = computed(() => agruparColumnas(columnasVisibles.value))
const meta = (clave: string) => data.value?.columnas.find(c => c.clave === clave)
const formulaColumna = (clave: string) => formulaDe(formulas.value, meta(clave)?.formulaId)
const formulaIndicador = (clave: string) => formulaDe(formulas.value, data.value?.indicadores.find(i => i.clave === clave)?.formulaId)
const hayVencidos = computed(() => !!data.value && (data.value.resumen.ars.vencido.cantidad + data.value.resumen.usd.vencido.cantidad) > 0)

const TOTALES: { clave: keyof MonedaDia; clase: string }[] = [
  { clave: 'totalIngresosConfirmados', clase: 'cell-num' },
  { clave: 'totalEgresos', clase: 'cell-num' },
  { clave: 'netoDia', clase: 'cell-num' },
  { clave: 'saldoFinal', clase: 'cell-num flujo-saldo' },
  { clave: 'saldoConProyectadas', clase: 'cell-num flujo-proyectada' },
]

async function load() {
  loading.value = true
  loadError.value = ''
  try {
    const params: Record<string, unknown> = { incluirVencidosEnHoy: filters.value.incluirVencidosEnHoy }
    if (filters.value.desde) params.desde = filters.value.desde
    if (filters.value.hasta) params.hasta = filters.value.hasta
    const [flujo, catalogo] = await Promise.all([http.get<FlujoResponse>('/contabilidad/flujo', { params }), cargarCatalogo()])
    data.value = flujo.data
    formulas.value = catalogo.formulas
    filters.value.desde = flujo.data.desde
    filters.value.hasta = flujo.data.hasta
  } catch (e: any) {
    loadError.value = apiErrorMessage(e, 'No se pudo cargar el flujo diario.')
  } finally {
    loading.value = false
  }
}

function resetFilters() {
  filters.value = { desde: '', hasta: '', incluirVencidosEnHoy: false }
  load()
}

function importeDe(fila: FilaFlujo, moneda: Moneda, clave: string) {
  return dia(fila, moneda).columnas[clave]?.importe ?? 0
}

function res(moneda: Moneda) {
  return moneda === 'ARS' ? data.value!.resumen.ars : data.value!.resumen.usd
}

function dia(fila: FilaFlujo, moneda: Moneda): MonedaDia {
  return moneda === 'ARS' ? fila.ars : fila.usd
}

// ── Detalle de una celda ─────────────────────────────────────────────────
const detalle = ref<any | null>(null)
const detalleVisible = ref(false)
const detalleLoading = ref(false)
const detalleError = ref('')

async function abrirDetalle(fila: FilaFlujo, moneda: Moneda, columna: ColumnaMeta) {
  if (!importeDe(fila, moneda, columna.clave)) return
  detalleVisible.value = true
  detalleLoading.value = true
  detalleError.value = ''
  detalle.value = { etiqueta: columna.etiqueta, fecha: fila.fecha, moneda, componentes: [] }
  try {
    const { data: r } = await http.get('/contabilidad/flujo/detalle', {
      params: { fecha: fila.fecha, columna: columna.clave, moneda, incluirVencidosEnHoy: filters.value.incluirVencidosEnHoy },
    })
    detalle.value = r
  } catch (e: any) {
    detalleError.value = apiErrorMessage(e, 'No se pudo cargar el detalle.')
  } finally {
    detalleLoading.value = false
  }
}

function irAOrigen(c: any) {
  detalleVisible.value = false
  if (c.origen === 'Partida') router.push({ path: '/contabilidad/partidas', query: { buscar: c.concepto } })
  else if (c.cuotaId) router.push('/cuotas')
  else if (c.ventaId) router.push('/ventas')
  else router.push('/caja')
}

function etiquetaOrigenDestino(c: any) {
  if (c.origen === 'Partida') return 'Ver partidas'
  if (c.cuotaId) return 'Ir a Cuotas'
  if (c.ventaId) return 'Ir a Ventas'
  return 'Ir a Caja'
}

onMounted(load)
watch(() => filters.value.incluirVencidosEnHoy, () => load())
</script>

<template>
  <section class="page compact-page flujo-page">
    <div class="page-toolbar flex justify-content-between align-items-center flex-wrap gap-2">
      <p class="page-desc text-color-secondary m-0">
        Flujo de fondos día por día, en pesos y en dólares por separado (nunca se convierten). Hasta hoy es real (Caja); desde hoy, previsto.
      </p>
      <AppButton label="Nueva partida" icon="pi pi-plus" size="small" severity="secondary" :no-permission="!auth.can('contabilidad', 'crear')" @click="router.push({ path: '/contabilidad/partidas', query: { nueva: '1' } })" />
    </div>

    <Panel class="filter-panel filter-panel-inline">
      <div class="grid formgrid p-fluid filter-form filter-form-inline">
        <div class="field col-12 md:col-6 xl:col-2">
          <label for="flujo-desde">Desde</label>
          <AppDatePicker id="flujo-desde" v-model="filters.desde" @change="load()" />
        </div>
        <div class="field col-12 md:col-6 xl:col-2">
          <label for="flujo-hasta">Hasta</label>
          <AppDatePicker id="flujo-hasta" v-model="filters.hasta" @change="load()" />
        </div>
        <div class="field col-12 xl:col-4">
          <label>Moneda</label>
          <SelectButton v-model="vista" :options="vistas" option-label="label" option-value="value" :allow-empty="false" size="small" />
        </div>
        <div class="field col-12 xl:col-3 flex flex-column gap-2 justify-content-end">
          <label class="flex align-items-center gap-2 m-0" for="flujo-vencidos">
            <ToggleSwitch v-model="filters.incluirVencidosEnHoy" input-id="flujo-vencidos" />
            Sumar lo vencido en hoy
          </label>
          <label class="flex align-items-center gap-2 m-0" for="flujo-con-datos">
            <Checkbox v-model="soloConDatos" input-id="flujo-con-datos" binary />
            Ocultar columnas vacías
          </label>
        </div>
        <div class="field col-12 xl:col-1 filter-actions flex align-items-end justify-content-end">
          <AppButton type="button" label="Restablecer" icon="pi pi-filter-slash" severity="secondary" size="small" @click="resetFilters" />
        </div>
      </div>
    </Panel>

    <Message v-if="loadError" severity="error" class="mb-3" :closable="false">
      {{ loadError }}
      <AppButton label="Reintentar" size="small" severity="secondary" class="ml-2" @click="load()" />
    </Message>

    <template v-else-if="data">
      <div v-for="m in monedas" :key="`ind-${m}`" class="flujo-indicadores">
        <h3 class="flujo-moneda-titulo">{{ m === 'ARS' ? 'Pesos' : 'Dólares' }}</h3>
        <div class="flujo-cards">
          <article class="card metric">
            <small>Saldo inicial <FormulaInfo :formula="formulaIndicador('saldoInicial')" /></small>
            <strong>{{ formatMoneda(res(m).saldoInicial, m) }}</strong>
            <em>al {{ formatFecha(data.desde) }}, {{ data.desde > data.hoy ? 'Caja de hoy + previsto hasta esa fecha' : 'según Caja' }}</em>
          </article>
          <article class="card metric">
            <small>Saldo de hoy <FormulaInfo :formula="formulaIndicador('saldoHoy')" /></small>
            <strong>{{ formatMoneda(res(m).saldoHoy, m) }}</strong>
            <em>{{ formatFecha(data.hoy) }}</em>
          </article>
          <article class="card metric">
            <small>Saldo mínimo <FormulaInfo :formula="formulaIndicador('saldoMinimo')" /></small>
            <strong :class="{ 'flujo-negativo': (res(m).saldoMinimo ?? 0) < 0 }">
              {{ formatMoneda(res(m).saldoMinimo, m) }}
            </strong>
            <em>{{ res(m).fechaSaldoMinimo ? `el ${formatFecha(res(m).fechaSaldoMinimo)}` : '—' }}
              <template v-if="res(m).minimo != null"> · mínimo de caja {{ formatMoneda(res(m).minimo, m) }}</template>
            </em>
          </article>
          <article class="card metric">
            <small>Días SIN CAJA <FormulaInfo :formula="formulaIndicador('diasSinCaja')" /></small>
            <strong :class="{ 'flujo-negativo': res(m).diasSinCaja > 0 }">{{ res(m).diasSinCaja }}</strong>
            <em>en el rango</em>
          </article>
          <article class="card metric">
            <small>Próximos 7 días <FormulaInfo :formula="formulaIndicador('proximos7Dias')" /></small>
            <strong class="flujo-metric-small">
              +{{ formatMoneda(res(m).proximos7Dias.ingresos, m) }}
              / −{{ formatMoneda(res(m).proximos7Dias.egresos, m) }}
            </strong>
            <em v-if="res(m).proximos7Dias.proyectadas">
              + {{ formatMoneda(res(m).proximos7Dias.proyectadas, m) }} en ventas proyectadas
            </em>
            <em v-else>ingresos / egresos previstos</em>
          </article>
          <article class="card metric">
            <small>Vencido <FormulaInfo :formula="formulaIndicador('vencidos')" /></small>
            <strong :class="{ 'flujo-negativo': res(m).vencido.cantidad > 0 }">
              {{ res(m).vencido.cantidad }}
            </strong>
            <em>{{ pluralize(res(m).vencido.cantidad, 'pendiente con fecha pasada', 'pendientes con fecha pasada') }}</em>
          </article>
        </div>
      </div>

      <Message v-if="hayVencidos" severity="warn" class="mb-3" :closable="false">
        <div class="flujo-vencidos">
          <div>
            <b>Hay previstos con fecha pasada que no se realizaron.</b>
            <template v-for="m in (['ARS', 'USD'] as Moneda[])" :key="`venc-${m}`">
              <span v-if="res(m).vencido.cantidad" class="block">
                {{ m === 'ARS' ? 'Pesos' : 'Dólares' }}: {{ pluralize(res(m).vencido.cantidad, 'ítem', 'ítems') }} ·
                ingresos {{ formatMoneda(res(m).vencido.ingresos, m) }} ·
                egresos {{ formatMoneda(res(m).vencido.egresos, m) }}
              </span>
            </template>
            <span class="block text-sm">
              {{ filters.incluirVencidosEnHoy ? 'Se están sumando en el día de hoy.' : 'No suman en el flujo: activá “Sumar lo vencido en hoy” para verlos en el saldo.' }}
              Reprogramalos, conciliálos o anulalos desde Partidas; las cuotas vencidas se cobran desde Cuotas.
            </span>
          </div>
          <div class="flex gap-2 flex-wrap">
            <AppButton label="Ver partidas vencidas" size="small" severity="secondary" @click="router.push({ path: '/contabilidad/partidas', query: { estado: 'Vencida' } })" />
            <AppButton label="Ir a Cuotas" size="small" severity="secondary" text @click="router.push('/cuotas')" />
          </div>
        </div>
      </Message>

      <div class="flujo-gastos card">
        <span>
          <b>{{ textoRegistrosFueraDeCaja(data.registrosFueraDeCaja) }}</b> <FormulaInfo :formula="formulaDe(formulas, data.registrosFueraDeCaja.formulaId)" />
        </span>
        <span>
          <small class="text-color-secondary">Hechos del rango que no pasaron por Caja: no suman al flujo ni a ningún saldo.</small>
          <AppButton v-if="data.registrosFueraDeCaja.cantidad" label="Ver registros" size="small" severity="secondary" text
            @click="router.push({ path: '/contabilidad/partidas', query: { fueraDeCaja: 'true', desde: data.desde, hasta: data.hasta } })" />
        </span>
      </div>

      <div class="flujo-leyenda">
        <span class="flujo-chip flujo-fila-real">{{ etiquetaTramo('Real') }}</span>
        <span class="flujo-chip flujo-fila-hoy">{{ etiquetaTramo('Hoy') }}</span>
        <span class="flujo-chip flujo-fila-previsto">{{ etiquetaTramo('Previsto') }}</span>
        <small class="text-color-secondary">Tocá un importe para ver de dónde sale. ⓘ explica cada fórmula.</small>
      </div>

      <div v-for="m in monedas" :key="`tabla-${m}`" class="table-panel flujo-tabla-panel">
        <h3 class="flujo-moneda-titulo">{{ m === 'ARS' ? 'Flujo en pesos' : 'Flujo en dólares' }}</h3>
        <div class="flujo-scroll" :aria-busy="loading">
          <table class="flujo-tabla">
            <thead>
              <tr>
                <th rowspan="2" class="flujo-fija">Fecha <FormulaInfo :formula="formulaColumna('esReal')" /></th>
                <th v-for="g in grupos" :key="g.grupo" :colspan="g.columnas.length" class="flujo-grupo">{{ g.grupo }}</th>
                <th colspan="3" class="flujo-grupo">Totales</th>
                <th colspan="2" class="flujo-grupo">Saldos</th>
                <th colspan="2" class="flujo-grupo">Estado</th>
              </tr>
              <tr>
                <th v-for="c in columnasVisibles" :key="c.clave" class="cell-num" :class="{ 'flujo-proyectada': c.soloConProyectadas }">
                  {{ c.etiqueta }} <FormulaInfo :formula="formulaColumna(c.clave)" />
                </th>
                <th v-for="t in TOTALES" :key="t.clave" class="cell-num">{{ meta(t.clave)?.etiqueta }} <FormulaInfo :formula="formulaColumna(t.clave)" /></th>
                <th>{{ meta('estado')?.etiqueta }} <FormulaInfo :formula="formulaColumna('estado')" /></th>
                <th>Con proyectadas</th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="fila in data.filas" :key="fila.fecha" :class="claseFila(fila)">
                <th scope="row" class="flujo-fija">
                  <span>{{ formatDia(fila.fecha) }}</span>
                  <small v-if="fila.esHoy" class="flujo-hoy-tag">HOY</small>
                </th>
                <td v-for="c in columnasVisibles" :key="c.clave" class="cell-num" :class="{ 'flujo-proyectada': c.soloConProyectadas, 'flujo-negativo': importeDe(fila, m, c.clave) < 0 }">
                  <button v-if="importeDe(fila, m, c.clave)" type="button" class="flujo-celda" @click="abrirDetalle(fila, m, c)">
                    {{ formatCelda(importeDe(fila, m, c.clave), m) }}
                  </button>
                </td>
                <td v-for="t in TOTALES" :key="t.clave" :class="[t.clase, { 'flujo-negativo': (dia(fila, m)[t.clave] as number) < 0 }]">
                  {{ t.clave === 'saldoFinal' || t.clave === 'saldoConProyectadas' ? formatMoneda(dia(fila, m)[t.clave] as number, m) : formatCelda(dia(fila, m)[t.clave] as number, m) }}
                </td>
                <td><Tag :value="etiquetaEstado(dia(fila, m).estado)" :severity="severidadEstado(dia(fila, m).estado)" /></td>
                <td><Tag :value="etiquetaEstado(dia(fila, m).estadoConProyectadas)" :severity="severidadEstado(dia(fila, m).estadoConProyectadas)" /></td>
              </tr>
              <tr v-if="!data.filas.length">
                <td :colspan="columnasVisibles.length + 8" class="text-center py-4">No hay días en el rango elegido.</td>
              </tr>
            </tbody>
          </table>
        </div>
      </div>
    </template>

    <Dialog v-model:visible="detalleVisible" modal :header="detalle ? `${detalle.etiqueta} · ${formatFecha(detalle.fecha)}` : 'Detalle'" :style="{ width: 'min(860px, 96vw)' }">
      <Message v-if="detalleError" severity="error" :closable="false">{{ detalleError }}</Message>
      <template v-else-if="detalle">
        <p class="flex align-items-center gap-2 flex-wrap mt-0">
          <Tag :value="detalle.moneda === 'USD' ? 'Dólares' : 'Pesos'" severity="secondary" />
          <Tag v-if="detalle.tramo" :value="etiquetaTramo(detalle.tramo)" severity="info" />
          <span>Total: <b>{{ formatMoneda(detalle.total, detalle.moneda) }}</b></span>
          <FormulaInfo :formula="detalle.formula" />
        </p>
        <DataTable :value="detalle.componentes" :loading="detalleLoading" size="small" striped-rows scrollable>
          <template #empty><p class="text-center text-color-secondary">Sin componentes.</p></template>
          <Column header="Origen">
            <template #body="{ data: c }">{{ etiquetaOrigen(c.origen) }}</template>
          </Column>
          <Column header="Fecha">
            <template #body="{ data: c }">{{ formatFecha(c.fecha) }}</template>
          </Column>
          <Column header="Concepto" body-class="cell-wrap">
            <template #body="{ data: c }">
              {{ c.concepto }}
              <small v-if="c.caja" class="block text-color-secondary">{{ c.caja }}{{ c.tipoMovimiento ? ` · ${c.tipoMovimiento}` : '' }}</small>
              <small v-if="c.observacion" class="block text-color-secondary">{{ c.observacion }}</small>
              <small v-if="c.grupoCambioId" class="block text-color-secondary">Pata de un cambio de moneda: la otra pata está en la otra moneda.</small>
            </template>
          </Column>
          <Column header="Situación">
            <template #body="{ data: c }">
              <Tag :value="c.vencido ? 'Vencido' : c.esReal ? 'Real' : 'Previsto'" :severity="c.vencido ? 'danger' : c.esReal ? 'success' : 'info'" />
            </template>
          </Column>
          <Column header="Importe" body-class="cell-num">
            <template #body="{ data: c }"><b :class="{ 'flujo-negativo': c.importe < 0 }">{{ formatMoneda(c.importe, detalle.moneda) }}</b></template>
          </Column>
          <Column header="">
            <template #body="{ data: c }">
              <AppButton :label="etiquetaOrigenDestino(c)" size="small" text @click="irAOrigen(c)" />
            </template>
          </Column>
        </DataTable>
      </template>
    </Dialog>
  </section>
</template>

<style scoped>
.flujo-indicadores { margin-bottom: 14px; }
.flujo-moneda-titulo { font: 800 16px Manrope, sans-serif; margin: 6px 0 8px; color: #173f32; }
.flujo-cards { display: grid; grid-template-columns: repeat(6, minmax(0, 1fr)); gap: 10px; }
.flujo-cards .metric { padding: 12px 14px; }
.flujo-cards .metric strong { font-size: 19px; margin-top: 6px; }
.flujo-cards .metric strong.flujo-metric-small { font-size: 14px; }
.flujo-negativo { color: #a3362c !important; }
.flujo-vencidos { display: flex; justify-content: space-between; gap: 12px; flex-wrap: wrap; align-items: center; width: 100%; }
.flujo-gastos { display: flex; justify-content: space-between; gap: 12px; flex-wrap: wrap; padding: 10px 14px; margin-bottom: 10px; font-size: 13px; border-left: 4px solid #c9a227; }
.flujo-leyenda { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; margin-bottom: 8px; }
.flujo-chip { border-radius: 12px; padding: 3px 10px; font-size: 12px; font-weight: 700; border: 1px solid #dfe6dc; }
.flujo-tabla-panel { margin-bottom: 18px; }
.flujo-scroll { overflow: auto; max-height: 70vh; border: 1px solid #e0e8de; border-radius: 10px; background: #fff; }
.flujo-tabla { border-collapse: separate; border-spacing: 0; width: max-content; min-width: 100%; }
.flujo-tabla th, .flujo-tabla td { padding: 6px 10px; font-size: 12.5px; white-space: nowrap; border-bottom: 1px solid #edf1ec; }
.flujo-tabla thead th { position: sticky; top: 0; z-index: 2; background: #fafcf9; }
.flujo-tabla thead tr:nth-child(2) th { top: 29px; }
.flujo-tabla .flujo-grupo { text-align: center; border-bottom: 1px solid #dfe6dc; }
.flujo-tabla .flujo-fija { position: sticky; left: 0; z-index: 1; background: inherit; text-align: left; min-width: 92px; box-shadow: 1px 0 0 #dfe6dc; }
.flujo-tabla thead .flujo-fija { z-index: 3; background: #fafcf9; }
.flujo-tabla tbody tr { background: #fff; }
.flujo-tabla .cell-num { text-align: right; font-variant-numeric: tabular-nums; }
.flujo-fila-real { background: #f5f7f4 !important; color: #3e5249; }
.flujo-fila-hoy { background: #fff6d8 !important; font-weight: 700; }
.flujo-fila-hoy th, .flujo-fila-hoy td { border-top: 2px solid #c9a227; border-bottom: 2px solid #c9a227; }
.flujo-fila-previsto { background: #fff !important; }
.flujo-fila-previsto td.cell-num { font-style: italic; }
.flujo-hoy-tag { margin-left: 6px; background: #c9a227; color: #fff; border-radius: 6px; padding: 1px 5px; font-size: 10px; font-style: normal; }
.flujo-proyectada { color: #6f7f9a; }
.flujo-saldo { font-weight: 700; }
.flujo-celda { border: 0; background: transparent; font: inherit; color: inherit; cursor: pointer; padding: 0; text-decoration: underline dotted #9db5aa; }
.flujo-celda:hover { color: #285743; }
@media (max-width: 1200px) { .flujo-cards { grid-template-columns: repeat(3, minmax(0, 1fr)); } }
@media (max-width: 650px) {
  .flujo-cards { grid-template-columns: repeat(2, minmax(0, 1fr)); }
  .flujo-tabla th, .flujo-tabla td { padding: 5px 7px; font-size: 12px; }
  .flujo-scroll { max-height: none; }
}
</style>
