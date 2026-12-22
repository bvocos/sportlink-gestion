import { http } from '@/shared/api/httpClient'
import type { ColumnaMeta, EnlaceContable, FormulaContable, Moneda, Rubro } from './contabilidad'
import type { ReporteImportacion } from './importador'

export interface CatalogoContable {
  formulas: FormulaContable[]
  enlaces: EnlaceContable[]
  columnas: ColumnaMeta[]
  indicadores: { clave: string; etiqueta: string; formulaId: string }[]
  rubros: { clave: Rubro; etiqueta: string; tipo: 'Ingreso' | 'Egreso' | 'Mixto'; cargable: boolean; admiteComision: boolean }[]
}

let catalogo: Promise<CatalogoContable> | null = null

/** El catálogo de fórmulas no cambia mientras corre la app: se pide una vez y se reutiliza en todas las pantallas. */
export function cargarCatalogo() {
  catalogo ??= http.get<CatalogoContable>('/contabilidad/formulas').then(r => r.data).catch(e => {
    catalogo = null
    throw e
  })
  return catalogo
}

// ── Cambio de moneda (Fase 3a, F-22) ─────────────────────────────────────────

export interface CambioMonedaBody {
  fecha: string
  concepto?: string | null
  nota?: string | null
  monedaSale: Moneda
  importeSale: number
  monedaEntra: Moneda
  importeEntra: number
}

/** Crea las dos patas (sale y entra) en una sola operación. */
export async function crearCambioMoneda(body: CambioMonedaBody) {
  const { data } = await http.post<{ grupoCambioId: string; cotizacion: number; sale: any; entra: any }>('/contabilidad/partidas/cambio-moneda', body)
  return data
}

/** Une dos partidas pendientes (monedas distintas, sentidos opuestos) como las patas de un cambio. */
export async function unirComoCambio(partidaIds: [string, string]) {
  const { data } = await http.post<{ grupoCambioId: string; cotizacion: number; partidas: any[] }>('/contabilidad/partidas/unir-cambio', { partidaIds })
  return data
}

// ── Importador de la planilla (Fase 2) ──────────────────────────────────────

/** Encabezado propio (lo exige el backend): un formulario de otro sitio no lo puede mandar. */
const CABECERAS_IMPORTADOR = { 'X-Requested-With': 'XMLHttpRequest' }
const TIMEOUT_IMPORTADOR = 120_000

function formulario(archivo: File, confirmo = false, fueraDeCaja = false) {
  const form = new FormData()
  form.append('archivo', archivo, archivo.name)
  if (confirmo) form.append('confirmo', 'true')
  // Fase 3b: "Guardar los hechos sin movimiento de Caja como registros fuera de Caja" (apagada por defecto).
  if (fueraDeCaja) form.append('fueraDeCaja', 'true')
  return form
}

/** Vista previa: no escribe nada. */
export async function analizarPlanilla(archivo: File, fueraDeCaja = false) {
  const { data } = await http.post<ReporteImportacion>('/contabilidad/importador/analizar', formulario(archivo, false, fueraDeCaja),
    { headers: CABECERAS_IMPORTADOR, timeout: TIMEOUT_IMPORTADOR })
  return data
}

/** El mismo análisis, en CSV (formato argentino). */
export async function descargarAnalisisCsv(archivo: File, fueraDeCaja = false) {
  const { data } = await http.post<Blob>('/contabilidad/importador/analizar', formulario(archivo, false, fueraDeCaja),
    { headers: CABECERAS_IMPORTADOR, timeout: TIMEOUT_IMPORTADOR, params: { formato: 'csv' }, responseType: 'blob' })
  return data
}

/** Importa todo o nada; devuelve el reporte con las partidas creadas y actualizadas. */
export async function importarPlanilla(archivo: File, fueraDeCaja = false) {
  const { data } = await http.post<ReporteImportacion>('/contabilidad/importador/importar', formulario(archivo, true, fueraDeCaja),
    { headers: CABECERAS_IMPORTADOR, timeout: TIMEOUT_IMPORTADOR })
  return data
}

/** Borra las partidas importadas de la planilla en la sucursal activa (desconciliándolas antes). */
export async function deshacerImportacion() {
  const { data } = await http.post<{ eliminadas: number; desconciliadas: number }>('/contabilidad/importador/deshacer', { confirmo: true },
    { timeout: TIMEOUT_IMPORTADOR })
  return data
}

// ── Registrar en Caja (Fase 3b) ─────────────────────────────────────────────

export interface RegistrarEnCajaBody {
  cuentaCajaId: string | null
  fecha: string
  cotizacion?: number | null
  confirmo: true
}

/** Crea el movimiento de Caja por el importe de la partida y la concilia con él (todo o nada). */
export async function registrarEnCaja(partidaId: string, body: RegistrarEnCajaBody) {
  const { data } = await http.post<{ partida: any; movimiento: any }>(`/contabilidad/partidas/${partidaId}/registrar-caja`, body)
  return data
}

// ── Gastos → Partidas (Fase 3b) ─────────────────────────────────────────────

export type ModoMigracionGastos = 'analizar' | 'aplicar' | 'deshacer'

export interface ReporteMigracionGastos {
  modo: ModoMigracionGastos
  aplicado: boolean
  aMigrar: { cantidad: number; total: number }
  yaMigrados: { cantidad: number; total: number }
  raros: { gastoId: string; fecha: string; importe: number; motivo: string }[]
  posiblesCoincidencias: number
  creadas: number
  eliminadas: number
  desconciliadas: number
}

/** "analizar" no escribe nada; "aplicar" y "deshacer" piden confirmación (la manda esta función). */
export async function migrarGastos(modo: ModoMigracionGastos) {
  const { data } = await http.post<ReporteMigracionGastos>('/contabilidad/gastos/migrar', { modo, confirmo: modo !== 'analizar' },
    { timeout: TIMEOUT_IMPORTADOR })
  return data
}
