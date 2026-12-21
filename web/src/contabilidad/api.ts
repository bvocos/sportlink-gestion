import { http } from '@/shared/api/httpClient'
import type { ColumnaMeta, EnlaceContable, FormulaContable, Rubro } from './contabilidad'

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
