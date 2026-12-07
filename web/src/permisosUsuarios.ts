/**
 * Lógica pura de la sección "Permisos" de la pantalla de Usuarios.
 *
 * El catálogo viene de GET /api/permisos/catalogo. En el formulario los permisos se manejan como un mapa plano
 * "modulo.accion" → boolean; al guardar se arma el formato de siempre:
 *   { "ventas": { "ver": true, "crear": false, ... }, "ventas.verMontos": true, ... }
 */

export const VER_MONTOS = 'verMontos'

export interface AccionCatalogo {
  clave: string
  etiqueta: string
  descripcion: string
  requiere: string[]
  heredaDe: string | null
  sensible: boolean
  requiereFlagSucursal: string | null
}

export interface ModuloCatalogo {
  clave: string
  etiqueta: string
  descripcion: string
  grupo: string
  orden: number
  requiereFlagSucursal: string | null
  acciones: AccionCatalogo[]
}

export interface PerfilCatalogo {
  clave: string
  nombre: string
  descripcion: string
  permisos: string[]
}

export interface CatalogoPermisos {
  grupos: string[]
  modulos: ModuloCatalogo[]
  perfiles: PerfilCatalogo[]
}

/** Banderas de la sucursal del usuario. null = sin sucursal elegida: se muestra todo. */
export type FlagsSucursal = Record<string, boolean | undefined> | null

export type ValoresPermisos = Record<string, boolean>

export interface ResultadoCambio {
  valores: ValoresPermisos
  avisos: string[]
}

export const clave = (modulo: string, accion: string) => `${modulo}.${accion}`

export function clavesCatalogo(catalogo: CatalogoPermisos): string[] {
  return catalogo.modulos.flatMap(m => m.acciones.map(a => clave(m.clave, a.clave)))
}

function buscar(catalogo: CatalogoPermisos, key: string) {
  const [modulo, accion] = key.split('.')
  const m = catalogo.modulos.find(x => x.clave === modulo)
  const a = m?.acciones.find(x => x.clave === accion)
  return m && a ? { modulo: m, accion: a } : null
}

export function etiquetaDe(catalogo: CatalogoPermisos, key: string) {
  const encontrado = buscar(catalogo, key)
  return encontrado ? `${encontrado.modulo.etiqueta} → ${encontrado.accion.etiqueta}` : key
}

const flagActiva = (flag: string | null, flags: FlagsSucursal) => !flag || !flags || flags[flag] === true

export const moduloVisible = (modulo: ModuloCatalogo, flags: FlagsSucursal) => flagActiva(modulo.requiereFlagSucursal, flags)

export const accionVisible = (modulo: ModuloCatalogo, accion: AccionCatalogo, flags: FlagsSucursal) =>
  moduloVisible(modulo, flags) && flagActiva(accion.requiereFlagSucursal, flags)

export function clavesVisibles(catalogo: CatalogoPermisos, flags: FlagsSucursal): string[] {
  return catalogo.modulos.flatMap(m => m.acciones.filter(a => accionVisible(m, a, flags)).map(a => clave(m.clave, a.clave)))
}

/** Lee el valor guardado de una clave. undefined = la clave no está guardada. */
function leerGuardado(guardado: unknown, modulo: string, accion: string): boolean | undefined {
  if (!guardado || typeof guardado !== 'object' || Array.isArray(guardado)) return undefined
  const fuente = guardado as Record<string, unknown>
  if (accion === VER_MONTOS) {
    const valor = fuente[clave(modulo, VER_MONTOS)]
    return typeof valor === 'boolean' ? valor : undefined
  }
  const acciones = fuente[modulo]
  if (!acciones || typeof acciones !== 'object' || Array.isArray(acciones)) return undefined
  const valor = (acciones as Record<string, unknown>)[accion]
  return typeof valor === 'boolean' ? valor : undefined
}

/**
 * Convierte lo guardado en valores para todas las claves del catálogo.
 * Las claves que no estaban guardadas quedan en false y se informan como "nuevas" (sin revisar).
 */
export function desdeGuardado(catalogo: CatalogoPermisos, guardado: unknown): { valores: ValoresPermisos; nuevas: string[] } {
  const valores: ValoresPermisos = {}
  const nuevas: string[] = []
  const esObjeto = !!guardado && typeof guardado === 'object' && !Array.isArray(guardado)
  for (const m of catalogo.modulos)
    for (const a of m.acciones) {
      const valor = leerGuardado(guardado, m.clave, a.clave)
      valores[clave(m.clave, a.clave)] = valor === true
      if (esObjeto && valor === undefined) nuevas.push(clave(m.clave, a.clave))
    }
  return { valores, nuevas }
}

/** Formato a enviar: todas las claves del catálogo (y solo esas); las ocultas conservan su valor. */
export function aPayload(catalogo: CatalogoPermisos, valores: ValoresPermisos): Record<string, unknown> {
  const payload: Record<string, unknown> = {}
  for (const m of catalogo.modulos) {
    const acciones: Record<string, boolean> = {}
    for (const a of m.acciones) {
      const valor = valores[clave(m.clave, a.clave)] === true
      if (a.clave === VER_MONTOS) payload[clave(m.clave, VER_MONTOS)] = valor
      else acciones[a.clave] = valor
    }
    payload[m.clave] = acciones
  }
  return payload
}

/** Claves que dependen (directa o indirectamente) de la dada. */
function dependientes(catalogo: CatalogoPermisos, key: string): string[] {
  const resultado: string[] = []
  const pendientes = [key]
  while (pendientes.length) {
    const actual = pendientes.shift()!
    for (const m of catalogo.modulos)
      for (const a of m.acciones) {
        const k = clave(m.clave, a.clave)
        if (a.requiere.includes(actual) && !resultado.includes(k) && k !== key) {
          resultado.push(k)
          pendientes.push(k)
        }
      }
  }
  return resultado
}

/** Claves requeridas (en cascada) por la dada. */
function requeridas(catalogo: CatalogoPermisos, key: string): string[] {
  const resultado: string[] = []
  const pendientes = [...(buscar(catalogo, key)?.accion.requiere ?? [])]
  while (pendientes.length) {
    const actual = pendientes.shift()!
    if (resultado.includes(actual) || actual === key) continue
    resultado.push(actual)
    pendientes.push(...(buscar(catalogo, actual)?.accion.requiere ?? []))
  }
  return resultado
}

/**
 * Activa o desactiva una acción respetando las dependencias:
 * - al activar, se activan también las acciones que requiere;
 * - al desactivar, se quitan las acciones visibles que dependen de ella (las ocultas por la sucursal no se tocan).
 */
export function cambiarAccion(catalogo: CatalogoPermisos, valores: ValoresPermisos, key: string, activo: boolean,
  flags: FlagsSucursal = null): ResultadoCambio {
  const nuevos = { ...valores, [key]: activo }
  const avisos: string[] = []
  if (activo) {
    for (const requerida of requeridas(catalogo, key))
      if (!nuevos[requerida]) {
        nuevos[requerida] = true
        avisos.push(`Se activó también "${etiquetaDe(catalogo, requerida)}" porque "${etiquetaDe(catalogo, key)}" lo necesita.`)
      }
  } else {
    const visibles = new Set(clavesVisibles(catalogo, flags))
    for (const dependiente of dependientes(catalogo, key))
      if (nuevos[dependiente] && visibles.has(dependiente)) {
        nuevos[dependiente] = false
        avisos.push(`Se quitó también "${etiquetaDe(catalogo, dependiente)}" porque necesita "${etiquetaDe(catalogo, key)}".`)
      }
  }
  return { valores: nuevos, avisos }
}

/** Interruptor "Acceso al módulo": al quitarlo se quitan todas las acciones del módulo (y lo que dependa de ellas). */
export function cambiarModulo(catalogo: CatalogoPermisos, valores: ValoresPermisos, modulo: string, activo: boolean,
  flags: FlagsSucursal = null): ResultadoCambio {
  if (activo) return cambiarAccion(catalogo, valores, clave(modulo, 'ver'), true, flags)
  const propias = (catalogo.modulos.find(x => x.clave === modulo)?.acciones ?? []).map(a => clave(modulo, a.clave))
  const nuevos = { ...valores }
  for (const key of propias) nuevos[key] = false
  const visibles = new Set(clavesVisibles(catalogo, flags))
  const avisos: string[] = []
  // Solo se avisa por las acciones de otros módulos que se quitan.
  for (const key of propias)
    for (const dependiente of dependientes(catalogo, key))
      if (!propias.includes(dependiente) && nuevos[dependiente] && visibles.has(dependiente)) {
        nuevos[dependiente] = false
        avisos.push(`Se quitó también "${etiquetaDe(catalogo, dependiente)}" porque necesita "${etiquetaDe(catalogo, key)}".`)
      }
  return { valores: nuevos, avisos }
}

/** Marca o quita todas las acciones visibles de un módulo (o de todos). Las ocultas conservan su valor. */
export function marcarTodo(catalogo: CatalogoPermisos, valores: ValoresPermisos, activo: boolean, flags: FlagsSucursal,
  modulo?: string): ValoresPermisos {
  const nuevos = { ...valores }
  for (const key of clavesVisibles(catalogo, flags))
    if (!modulo || key.startsWith(`${modulo}.`)) nuevos[key] = activo
  if (activo) for (const key of Object.keys(nuevos).filter(k => nuevos[k])) for (const r of requeridas(catalogo, key)) nuevos[r] = true
  return nuevos
}

/** Aplica un perfil rápido: reemplaza las claves visibles; las ocultas por la sucursal conservan su valor. */
export function aplicarPerfil(catalogo: CatalogoPermisos, valores: ValoresPermisos, perfil: PerfilCatalogo,
  flags: FlagsSucursal): ValoresPermisos {
  const nuevos = { ...valores }
  for (const key of clavesVisibles(catalogo, flags)) nuevos[key] = perfil.permisos.includes(key)
  return nuevos
}

/** Copia los permisos guardados de otro usuario en las claves visibles. */
export function copiarDeUsuario(catalogo: CatalogoPermisos, valores: ValoresPermisos, guardadoOtro: unknown,
  flags: FlagsSucursal): ValoresPermisos {
  const otro = desdeGuardado(catalogo, guardadoOtro).valores
  const nuevos = { ...valores }
  for (const key of clavesVisibles(catalogo, flags)) nuevos[key] = otro[key] === true
  return nuevos
}

export const accesoModulo = (valores: ValoresPermisos, modulo: string) => valores[clave(modulo, 'ver')] === true

/** Resumen para la columna "Accesos" del listado. */
export function resumenAccesos(catalogo: CatalogoPermisos, guardado: unknown, flags: FlagsSucursal) {
  const { valores, nuevas } = desdeGuardado(catalogo, guardado)
  const visibles = new Set(clavesVisibles(catalogo, flags))
  const modulos = [...catalogo.modulos].sort((a, b) => a.orden - b.orden)
    .filter(m => moduloVisible(m, flags) && accesoModulo(valores, m.clave))
  const sensibles = catalogo.modulos.flatMap(m => m.acciones.filter(a => a.sensible).map(a => clave(m.clave, a.clave)))
    .filter(k => visibles.has(k) && valores[k]).length
  return {
    modulos: modulos.map(m => m.etiqueta),
    sensibles,
    nuevasSinRevisar: nuevas.filter(k => visibles.has(k)).length,
  }
}

export function textoModulos(nombres: string[], maximo = 3) {
  if (!nombres.length) return 'Sin accesos'
  if (nombres.length <= maximo) return nombres.join(', ')
  return `${nombres.slice(0, maximo).join(', ')} y ${nombres.length - maximo} más`
}
