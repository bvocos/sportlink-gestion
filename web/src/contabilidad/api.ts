import { http } from '@/shared/api/httpClient'
import type { ColumnaMeta, EnlaceContable, FormulaContable, Rubro } from './contabilidad'
import type { ReporteImportacion } from './importador'

export interface CatalogoContable {
  formulas: FormulaContable[]
  enlaces: EnlaceContable[]
  columnas: ColumnaMeta[]
  indicadores: { clave: string; etiqueta: string; formulaId: string }[]
  rubros: { clave: Rubro; etiqueta: string; tipo: 'Ingreso' | 'Egreso' }[]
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

// ── Importador de la planilla (Fase 2) ──────────────────────────────────────

/** Encabezado propio (lo exige el backend): un formulario de otro sitio no lo puede mandar. */
const CABECERAS_IMPORTADOR = { 'X-Requested-With': 'XMLHttpRequest' }
const TIMEOUT_IMPORTADOR = 120_000

function formulario(archivo: File, confirmo = false) {
  const form = new FormData()
  form.append('archivo', archivo, archivo.name)
  if (confirmo) form.append('confirmo', 'true')
  return form
}

/** Vista previa: no escribe nada. */
export async function analizarPlanilla(archivo: File) {
  const { data } = await http.post<ReporteImportacion>('/contabilidad/importador/analizar', formulario(archivo),
    { headers: CABECERAS_IMPORTADOR, timeout: TIMEOUT_IMPORTADOR })
  return data
}

/** El mismo análisis, en CSV (formato argentino). */
export async function descargarAnalisisCsv(archivo: File) {
  const { data } = await http.post<Blob>('/contabilidad/importador/analizar', formulario(archivo),
    { headers: CABECERAS_IMPORTADOR, timeout: TIMEOUT_IMPORTADOR, params: { formato: 'csv' }, responseType: 'blob' })
  return data
}

/** Importa todo o nada; devuelve el reporte con las partidas creadas y actualizadas. */
export async function importarPlanilla(archivo: File) {
  const { data } = await http.post<ReporteImportacion>('/contabilidad/importador/importar', formulario(archivo, true),
    { headers: CABECERAS_IMPORTADOR, timeout: TIMEOUT_IMPORTADOR })
  return data
}

/** Borra las partidas importadas de la planilla en la sucursal activa (desconciliándolas antes). */
export async function deshacerImportacion() {
  const { data } = await http.post<{ eliminadas: number; desconciliadas: number }>('/contabilidad/importador/deshacer', { confirmo: true },
    { timeout: TIMEOUT_IMPORTADOR })
  return data
}
