<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import Checkbox from 'primevue/checkbox'
import Column from 'primevue/column'
import DataTable from 'primevue/datatable'
import InputText from 'primevue/inputtext'
import Message from 'primevue/message'
import Panel from 'primevue/panel'
import Select from 'primevue/select'
import Tag from 'primevue/tag'
import AppButton from '@/shared/components/AppButton.vue'
import { faDownload, faRotate, faTrash } from '@/shared/icons'
import { auth } from '@/auth'
import { apiErrorMessage } from '@/shared/api/httpClient'
import { downloadBlob } from '@/shared/csv'
import { isoDate } from '@/shared/dateFilters'
import { confirmAction, notify } from '@/shared/uiFeedback'
import { ETIQUETAS_RUBRO, formatFecha, formatMoneda, type Moneda, type Rubro } from '@/contabilidad/contabilidad'
import { analizarPlanilla, deshacerImportacion, descargarAnalisisCsv, importarPlanilla, unirComoCambio } from '@/contabilidad/api'
import {
  DESTINOS, ETIQUETAS_DESTINO, LISTAS, cambiosAlImportar, cantidad, contarLista, filtrarFilas, hojasConDiferencia,
  mensajeConfirmacion, parUnible, severidadDestino, validarArchivo, variacion,
  type Destino, type EfectoMoneda, type Lista, type ParCambio, type ReporteImportacion,
} from '@/contabilidad/importador'

const puedeImportar = computed(() => auth.can('contabilidad', 'importar'))
const archivo = ref<File | null>(null)
const inputArchivo = ref<HTMLInputElement | null>(null)
const reporte = ref<ReporteImportacion | null>(null)
const resultado = ref<ReporteImportacion | null>(null)
const analizando = ref(false)
const importando = ref(false)
const descargando = ref(false)
const deshaciendo = ref(false)
const error = ref('')
// Fase 3b: guardar los hechos sin movimiento de Caja como registros fuera de Caja (F-19). Apagada por defecto.
const fueraDeCaja = ref(false)
// Cambiar la opción invalida el análisis: lo que se importa tiene que ser exactamente lo que se vio.
watch(fueraDeCaja, () => { reporte.value = null; resultado.value = null })
const totalesFueraDeCaja = computed(() => reporte.value?.fueraDeCaja ?? [])

const filtro = ref<{ hoja: string | null; destino: Destino | null; lista: Lista | null; texto: string }>({ hoja: null, destino: null, lista: null, texto: '' })
const filasFiltradas = computed(() => reporte.value ? filtrarFilas(reporte.value.filas, filtro.value) : [])
const opcionesHoja = computed(() => (reporte.value?.hojas ?? []).filter(h => h.importable).map(h => ({ value: h.nombre, label: h.nombre })))
// Pares de cambio: se unen a mano, uno por uno y con confirmación (nunca automático, F-22).
const puedeUnir = computed(() => auth.can('contabilidad', 'editar'))
const uniendo = ref<string | null>(null)
const unidos = ref<Set<string>>(new Set())
const clavePar = (p: ParCambio) => `${p.partidaFinanciamientoId}|${p.partidaSalidaId}`

async function unirPar(p: ParCambio) {
  if (!parUnible(p)) return
  if (!await confirmAction({
    title: 'Unir como cambio de moneda',
    message: `Financiamiento fila ${p.filaFinanciamiento} (entran ${formatMoneda(p.ars, 'ARS')}) y Salidas bancarias fila ${p.filaSalidaBancaria} (salen ${formatMoneda(p.usd, 'USD')}) pasan a ser las dos patas de un cambio de moneda del ${formatFecha(p.fecha)}. Las partidas conservan su fecha, moneda e importe. ¿Unir?`,
    confirmText: 'Unir',
  })) return
  uniendo.value = clavePar(p)
  try {
    const r = await unirComoCambio([p.partidaFinanciamientoId!, p.partidaSalidaId!])
    unidos.value = new Set([...unidos.value, clavePar(p)])
    notify(`Unidas como cambio de moneda (cotización ${formatMoneda(r.cotizacion, 'ARS')}).`, 'success')
  } catch (e: any) {
    notify(apiErrorMessage(e, 'No se pudieron unir.'))
  } finally {
    uniendo.value = null
  }
}

const opcionesDestino = DESTINOS.map(d => ({ value: d, label: ETIQUETAS_DESTINO[d] }))
const opcionesLista = computed(() => (Object.keys(LISTAS) as Lista[]).map(l => ({
  value: l, label: `${LISTAS[l]} (${reporte.value ? contarLista(reporte.value.filas, l) : 0})`,
})))
const cambios = computed(() => reporte.value ? cambiosAlImportar(reporte.value) : null)
const conDiferencia = computed(() => reporte.value ? hojasConDiferencia(reporte.value.hojas) : [])

function elegir(event: Event) {
  const f = (event.target as HTMLInputElement).files?.[0] ?? null
  archivo.value = f
  reporte.value = null
  resultado.value = null
  error.value = f ? validarArchivo(f) ?? '' : ''
}

function limpiarFiltros() {
  filtro.value = { hoja: null, destino: null, lista: null, texto: '' }
}

async function analizar() {
  const problema = validarArchivo(archivo.value)
  if (problema) { error.value = problema; return }
  analizando.value = true
  error.value = ''
  resultado.value = null
  try {
    reporte.value = await analizarPlanilla(archivo.value!, fueraDeCaja.value)
    limpiarFiltros()
  } catch (e: any) {
    reporte.value = null
    error.value = apiErrorMessage(e, 'No se pudo analizar la planilla.')
  } finally {
    analizando.value = false
  }
}

async function descargarCsv() {
  if (!archivo.value) return
  descargando.value = true
  try {
    downloadBlob(await descargarAnalisisCsv(archivo.value, fueraDeCaja.value), `analisis-planilla-${isoDate()}.csv`)
  } catch (e: any) {
    notify(apiErrorMessage(e, 'No se pudo descargar el CSV.'))
  } finally {
    descargando.value = false
  }
}

async function importar() {
  if (!archivo.value || !reporte.value) return
  if (!await confirmAction({ title: 'Importar planilla', message: mensajeConfirmacion(reporte.value), confirmText: 'Importar' })) return
  importando.value = true
  try {
    resultado.value = await importarPlanilla(archivo.value, fueraDeCaja.value)
    reporte.value = resultado.value
    notify(`Importación lista: ${resultado.value.creadas.length} partidas creadas y ${resultado.value.actualizadas.length} actualizadas.`, 'success')
  } catch (e: any) {
    notify(apiErrorMessage(e, 'No se pudo importar: no se escribió nada.'))
  } finally {
    importando.value = false
  }
}

async function deshacer() {
  if (!await confirmAction({
    title: 'Deshacer importación',
    message: 'Se borran todas las partidas importadas desde la planilla en esta sucursal (las conciliadas se desvinculan antes). Las partidas cargadas a mano, Caja, ventas, cuotas y gastos no se tocan. ¿Deshacer?',
    confirmText: 'Deshacer importación',
    danger: true,
  })) return
  deshaciendo.value = true
  try {
    const r = await deshacerImportacion()
    notify(`Se borraron ${r.eliminadas} partidas importadas (${r.desconciliadas} estaban conciliadas).`, 'success')
    reporte.value = null
    resultado.value = null
  } catch (e: any) {
    notify(apiErrorMessage(e, 'No se pudo deshacer la importación.'))
  } finally {
    deshaciendo.value = false
  }
}

function filaEfecto(moneda: Moneda, antes: EfectoMoneda, despues: EfectoMoneda) {
  return [
    { indicador: 'Saldo hoy', antes: formatMoneda(antes.saldoHoy, moneda), despues: formatMoneda(despues.saldoHoy, moneda), cambio: variacion(antes.saldoHoy, despues.saldoHoy) },
    {
      indicador: 'Saldo mínimo',
      antes: `${formatMoneda(antes.saldoMinimo, moneda)} (${formatFecha(antes.fechaSaldoMinimo)})`,
      despues: `${formatMoneda(despues.saldoMinimo, moneda)} (${formatFecha(despues.fechaSaldoMinimo)})`,
      cambio: variacion(antes.saldoMinimo, despues.saldoMinimo),
    },
    { indicador: 'Días SIN CAJA', antes: String(antes.diasSinCaja), despues: String(despues.diasSinCaja), cambio: despues.diasSinCaja - antes.diasSinCaja },
    {
      indicador: 'Vencidos',
      antes: `${antes.vencidosCantidad} · +${formatMoneda(antes.vencidosIngresos, moneda)} / −${formatMoneda(antes.vencidosEgresos, moneda)}`,
      despues: `${despues.vencidosCantidad} · +${formatMoneda(despues.vencidosIngresos, moneda)} / −${formatMoneda(despues.vencidosEgresos, moneda)}`,
      cambio: despues.vencidosCantidad - antes.vencidosCantidad,
    },
  ].map(x => ({ ...x, moneda }))
}
const efecto = computed(() => {
  const e = reporte.value?.efecto
  return e ? [...filaEfecto('ARS', e.arsAntes, e.arsDespues), ...filaEfecto('USD', e.usdAntes, e.usdDespues)] : []
})
</script>

<template>
  <section class="page compact-page">
    <div class="page-toolbar flex justify-content-between align-items-center flex-wrap gap-2">
      <p class="page-desc text-color-secondary m-0">
        Carga la planilla “Flujo de Fondos” como partidas de esta sucursal. Analizar no escribe nada; importar es todo o nada
        y se puede repetir sin duplicar. Nunca toca Caja, ventas, cuotas ni gastos.
      </p>
      <AppButton label="Deshacer importación" :icon="faTrash" size="small" severity="danger" outlined :loading="deshaciendo"
        :no-permission="!puedeImportar" @click="deshacer" />
    </div>

    <Panel class="filter-panel filter-panel-inline">
      <div class="flex align-items-center flex-wrap gap-2">
        <input ref="inputArchivo" type="file" accept=".xlsx,application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
          class="importar-archivo" aria-label="Planilla .xlsx" @change="elegir">
        <AppButton label="Analizar" :icon="faRotate" size="small" :loading="analizando" :disabled="!archivo || !!validarArchivo(archivo)"
          :no-permission="!puedeImportar" @click="analizar" />
        <AppButton label="Descargar CSV" :icon="faDownload" size="small" severity="secondary" :loading="descargando" :disabled="!reporte"
          :no-permission="!puedeImportar" @click="descargarCsv" />
        <AppButton label="Importar" icon="pi pi-check" size="small" :loading="importando" :disabled="!reporte || reporte.aplicado"
          :no-permission="!puedeImportar" @click="importar" />
      </div>
      <label class="flex align-items-center gap-2 text-sm mt-2">
        <Checkbox v-model="fueraDeCaja" binary input-id="importar-fuera-de-caja" />
        Guardar los hechos sin movimiento de Caja como registros fuera de Caja
      </label>
      <small class="block text-color-secondary">
        Apagada: esas filas no se importan (como siempre). Prendida: quedan como partidas realizadas fuera de Caja (F-19), que no suman al flujo ni a ningún
        saldo y no crean movimientos de Caja. Las ambiguas y las anuladas no cambian. Si después aparece el movimiento, la próxima importación la concilia.
      </small>
    </Panel>

    <Message v-if="error" severity="error" class="mb-3" :closable="false">{{ error }}</Message>
    <Message v-if="resultado" severity="success" class="mb-3" :closable="false">
      Importado “{{ resultado.archivo }}”: {{ resultado.creadas.length }} partidas creadas y {{ resultado.actualizadas.length }} actualizadas.
      Quedó registrado en la auditoría.
    </Message>

    <template v-if="reporte">
      <div class="summary-metrics">
        <article class="card metric"><small>Se escriben</small><strong>{{ cambios?.total ?? 0 }}</strong>
          <em>{{ cambios?.nuevasPendientes }} nuevas · {{ cambios?.conciliadas }} conciliadas · {{ cambios?.actualizadas }} actualizadas · {{ cambios?.anuladas }} anuladas<template v-if="cambios?.fueraDeCaja"> · {{ cambios.fueraDeCaja }} fuera de Caja</template></em></article>
        <article class="card metric"><small>Ya importadas / no se tocan</small><strong>{{ cantidad(reporte, 'YaImportada') }} / {{ cantidad(reporte, 'Protegida') }}</strong>
          <em>{{ reporte.yaNoEstanEnLaPlanilla.length }} importadas ya no están en la planilla</em></article>
        <article class="card metric"><small>Cubiertas por cuota o cobro</small><strong>{{ cantidad(reporte, 'CubiertaPorCuota') + cantidad(reporte, 'CubiertaPorCobro') }}</strong>
          <em>no se crean: ya suman en el flujo</em></article>
        <article class="card metric"><small>Para decidir</small><strong>{{ cantidad(reporte, 'SinMovimiento') + cantidad(reporte, 'Ambigua') + (reporte.resumen.Revisar ?? 0) }}</strong>
          <em>{{ cantidad(reporte, 'SinMovimiento') }} sin Caja · {{ cantidad(reporte, 'Ambigua') }} ambiguas · {{ reporte.resumen.Revisar ?? 0 }} sin cuota ni venta</em></article>
        <article class="card metric"><small>Omitidas por error</small><strong>{{ cantidad(reporte, 'Omitida') }}</strong>
          <em>{{ reporte.defectos.length }} defectos de la planilla</em></article>
      </div>

      <Message v-if="conDiferencia.length" severity="warn" class="mb-3" :closable="false">
        Los totales recalculados no coinciden con la planilla en: {{ conDiferencia.map(h => h.nombre).join(', ') }}. Mirá “Hojas”.
      </Message>

      <Panel header="Efecto en el flujo" toggleable class="mb-3">
        <p class="text-color-secondary mt-0">Rango por defecto del flujo: {{ formatFecha(reporte.efecto.desde) }} al {{ formatFecha(reporte.efecto.hasta) }}.
          {{ reporte.aplicado ? 'Antes y después de importar.' : 'Si se importa así.' }}</p>
        <DataTable :value="efecto" size="small" striped-rows>
          <Column field="moneda" header="Moneda" />
          <Column field="indicador" header="Indicador" />
          <Column field="antes" header="Antes" />
          <Column field="despues" header="Después" />
          <Column header="Cambio">
            <template #body="{ data }">
              <span :class="{ 'text-red-600': data.cambio < 0, 'text-green-600': data.cambio > 0 }">{{ data.cambio ?? '—' }}</span>
            </template>
          </Column>
        </DataTable>
      </Panel>

      <Panel header="Hojas" toggleable class="mb-3">
        <DataTable :value="reporte.hojas" size="small" striped-rows>
          <Column field="nombre" header="Hoja" />
          <Column header="Estado">
            <template #body="{ data }">
              <Tag v-if="data.importable" value="Se importa" severity="success" />
              <span v-else class="text-color-secondary">{{ data.motivos.join(' ') }}</span>
            </template>
          </Column>
          <Column header="Filas">
            <template #body="{ data }">{{ data.importable ? `${data.filasLeidas} leídas · ${data.filasVacias} vacías` : '' }}</template>
          </Column>
          <Column header="Destinos">
            <template #body="{ data }">
              <span v-for="d in DESTINOS.filter(x => data.conteos[x])" :key="d" class="mr-2">{{ ETIQUETAS_DESTINO[d] }}: {{ data.conteos[d] }}</span>
            </template>
          </Column>
          <Column header="Control ARS (importado / planilla / dif.)">
            <template #body="{ data }">
              <template v-if="data.ars">{{ formatMoneda(data.ars.calculado, 'ARS') }} / {{ formatMoneda(data.ars.planilla, 'ARS') }} /
                <strong :class="{ 'text-red-600': data.ars.diferencia }">{{ formatMoneda(data.ars.diferencia, 'ARS') }}</strong></template>
              <div v-if="data.ars && data.ars.entrada != null && data.ars.entrada !== data.ars.calculado" class="text-xs text-color-secondary">Entrada (informativo): {{ formatMoneda(data.ars.entrada, 'ARS') }}</div>
            </template>
          </Column>
          <Column header="Control USD (importado / planilla / dif.)">
            <template #body="{ data }">
              <template v-if="data.usd">{{ formatMoneda(data.usd.calculado, 'USD') }} / {{ formatMoneda(data.usd.planilla, 'USD') }} /
                <strong :class="{ 'text-red-600': data.usd.diferencia }">{{ formatMoneda(data.usd.diferencia, 'USD') }}</strong></template>
              <div v-if="data.usd && data.usd.entrada != null && data.usd.entrada !== data.usd.calculado" class="text-xs text-color-secondary">Entrada (informativo): {{ formatMoneda(data.usd.entrada, 'USD') }}</div>
            </template>
          </Column>
        </DataTable>
      </Panel>

      <Panel header="Filas" class="mb-3">
        <div class="grid formgrid p-fluid filter-form filter-form-inline">
          <div class="field col-12 md:col-3">
            <label for="imp-hoja">Hoja</label>
            <Select id="imp-hoja" v-model="filtro.hoja" :options="opcionesHoja" option-label="label" option-value="value" show-clear placeholder="Todas" />
          </div>
          <div class="field col-12 md:col-3">
            <label for="imp-destino">Destino</label>
            <Select id="imp-destino" v-model="filtro.destino" :options="opcionesDestino" option-label="label" option-value="value" show-clear placeholder="Todos" />
          </div>
          <div class="field col-12 md:col-3">
            <label for="imp-lista">Para decidir</label>
            <Select id="imp-lista" v-model="filtro.lista" :options="opcionesLista" option-label="label" option-value="value" show-clear placeholder="Todas" />
          </div>
          <div class="field col-12 md:col-3">
            <label for="imp-buscar">Buscar</label>
            <InputText id="imp-buscar" v-model="filtro.texto" type="search" placeholder="Concepto, detalle o motivo" />
          </div>
        </div>
        <DataTable :value="filasFiltradas" size="small" striped-rows paginator :rows="25" :rows-per-page-options="[25, 50, 100]"
          data-key="clave" sort-field="hoja" :sort-order="1">
          <Column field="hoja" header="Hoja" sortable />
          <Column field="fila" header="Fila" sortable />
          <Column header="Destino" sortable sort-field="destino">
            <template #body="{ data }">
              <Tag :value="ETIQUETAS_DESTINO[data.destino as Destino]" :severity="severidadDestino(data.destino)" />
              <Tag v-if="data.revisar" value="Revisar" severity="warn" class="ml-1" />
            </template>
          </Column>
          <Column header="Rubro"><template #body="{ data }">{{ ETIQUETAS_RUBRO[data.rubro as keyof typeof ETIQUETAS_RUBRO] }}</template></Column>
          <Column header="Fecha" sortable sort-field="fecha"><template #body="{ data }">{{ formatFecha(data.fecha) }}</template></Column>
          <Column header="Importe" class="text-right">
            <template #body="{ data }">
              {{ data.moneda ? formatMoneda(data.importe, data.moneda) : '' }}
              <div v-if="data.observacion" class="text-xs text-color-secondary">{{ data.observacion }}</div>
            </template>
          </Column>
          <Column field="concepto" header="Concepto" />
          <Column field="estadoPlanilla" header="Estado en la planilla" />
          <Column field="motivo" header="Motivo" />
        </DataTable>
      </Panel>

      <Panel v-if="reporte.defectos.length" :header="`Defectos de la planilla (${reporte.defectos.length})`" toggleable collapsed class="mb-3">
        <DataTable :value="reporte.defectos" size="small" striped-rows paginator :rows="25">
          <Column field="hoja" header="Hoja" sortable />
          <Column field="fila" header="Fila" sortable />
          <Column field="columna" header="Columna" />
          <Column field="tipo" header="Tipo" sortable />
          <Column field="mensaje" header="Detalle" />
        </DataTable>
      </Panel>

      <Panel v-if="reporte.paresCambio.length" :header="`Posibles cambios de moneda (${reporte.paresCambio.length})`" toggleable collapsed class="mb-3">
        <p class="text-color-secondary mt-0">
          Pesos que entran por Financiamiento y dólares que salen por Salidas bancarias el mismo día. Es una sugerencia: no se une nada solo.
          Si las dos partidas ya están importadas, podés unirlas como un cambio de moneda (F-22).
        </p>
        <DataTable :value="reporte.paresCambio" size="small" striped-rows>
          <Column header="Fecha"><template #body="{ data }">{{ formatFecha(data.fecha) }}</template></Column>
          <Column field="filaFinanciamiento" header="Fila Financiamiento" />
          <Column field="filaSalidaBancaria" header="Fila Salidas bancarias" />
          <Column header="ARS"><template #body="{ data }">{{ formatMoneda(data.ars, 'ARS') }}</template></Column>
          <Column header="USD"><template #body="{ data }">{{ formatMoneda(data.usd, 'USD') }}</template></Column>
          <Column field="cotizacion" header="TC" />
          <Column header="">
            <template #body="{ data }">
              <Tag v-if="unidos.has(clavePar(data))" value="Unidas" severity="success" />
              <AppButton v-else-if="puedeUnir" label="Unir como cambio" size="small" text :disabled="!parUnible(data) || !!uniendo"
                :loading="uniendo === clavePar(data)" :title="parUnible(data) ? '' : 'Importá la planilla primero: las dos partidas tienen que existir.'" @click="unirPar(data)" />
            </template>
          </Column>
        </DataTable>
      </Panel>

      <Panel v-if="totalesFueraDeCaja.length" :header="`Registros fuera de Caja (${totalesFueraDeCaja.reduce((s, t) => s + t.cantidad, 0)})`" toggleable class="mb-3">
        <p class="text-color-secondary mt-0">
          Hechos de la planilla sin movimiento de Caja que quedan como registros fuera de Caja (F-19): no suman al flujo ni a ningún saldo.
        </p>
        <DataTable :value="totalesFueraDeCaja" size="small" striped-rows>
          <Column field="hoja" header="Hoja" />
          <Column header="Rubro"><template #body="{ data }">{{ ETIQUETAS_RUBRO[data.rubro as Rubro] ?? data.rubro }}</template></Column>
          <Column field="moneda" header="Moneda" />
          <Column field="cantidad" header="Cantidad" />
          <Column header="Total" body-class="cell-num"><template #body="{ data }">{{ formatMoneda(data.total, data.moneda) }}</template></Column>
        </DataTable>
      </Panel>

      <Panel v-if="reporte.comisiones.length" :header="`Comisiones (${reporte.comisiones.length})`" toggleable collapsed class="mb-3">
        <p class="text-color-secondary mt-0">
          Importe de venta − importe pagado al proveedor, en dólares, como la planilla. Se guardan en la partida del cobro como dato informativo:
          no cambian el flujo (F-21).
        </p>
        <DataTable :value="reporte.comisiones" size="small" striped-rows>
          <Column field="hoja" header="Hoja" />
          <Column field="fila" header="Fila" />
          <Column field="concepto" header="Concepto" />
          <Column header="Importe de venta"><template #body="{ data }">{{ data.importeVenta != null ? formatMoneda(data.importeVenta, 'USD') : '—' }}</template></Column>
          <Column header="Comisión"><template #body="{ data }">{{ formatMoneda(data.importe, 'USD') }}</template></Column>
          <Column header="">
            <template #body="{ data }">
              <Tag :value="data.guardada ? 'Guardada' : 'Sin partida'" :severity="data.guardada ? 'success' : 'secondary'"
                :title="data.guardada ? 'Está en la partida del cobro' : 'La fila no tiene partida (o todavía no se importó): la comisión no queda guardada.'" />
            </template>
          </Column>
        </DataTable>
      </Panel>
    </template>
  </section>
</template>

<style scoped>
.importar-archivo {
  max-width: 22rem;
}
</style>
