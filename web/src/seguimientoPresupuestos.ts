/**
 * Seguimiento de presupuestos (recontactos a los 7 y 20 días): lógica pura de la pantalla.
 * La regla de quién está pendiente vive en el backend (SeguimientoRules); acá solo se muestra y se valida.
 */

export type TipoEstado = 'Abierto' | 'Ganado' | 'Perdido'
export type MotivoClave = '7' | '20' | 'reprogramado'

export interface EstadoSeguimiento {
  id: string
  nombre: string
  tipo: TipoEstado
  orden: number
  activo: boolean
  esDelSistema: boolean
  usado: boolean
}

/** Bloque "seguimiento" que trae cada fila del listado de presupuestos (null: anterior al inicio del seguimiento). */
export interface BloqueSeguimiento {
  estado: string
  tipo: TipoEstado | null
  ultimoContactoFecha: string | null
  contactos: number
  pendienteMotivo: MotivoClave | null
  atrasado: boolean
}

export interface Recontacto {
  presupuesto: {
    id: string; numero: number; fecha: string; cliente: string; telefono: string | null; correo: string | null
    totalContado: number; totalFinanciado: number
  }
  motivo: MotivoClave
  motivoTexto: string
  vencimiento: string
  atraso: number
  atrasado: boolean
  contactos: number
  ultimoContacto: { estado: string; tipo: TipoEstado; fecha: string; nota: string | null } | null
  ventaSugerida: { id: string; fecha: string; nota: string } | null
}

export type FiltroSeguimiento = 'todos' | 'pendientes' | 'atrasados' | 'sinContactar' | 'abiertos' | 'ganados' | 'perdidos'

export const FILTROS_SEGUIMIENTO: { value: FiltroSeguimiento; label: string }[] = [
  { value: 'todos', label: 'Todos' },
  { value: 'pendientes', label: 'Para recontactar' },
  { value: 'atrasados', label: 'Atrasados' },
  { value: 'sinContactar', label: 'Sin contactar' },
  { value: 'abiertos', label: 'En seguimiento' },
  { value: 'ganados', label: 'Compraron' },
  { value: 'perdidos', label: 'Perdidos' },
]

export const MAX_NOTA = 500

/** Fecha de hoy en Argentina (UTC−3, sin horario de verano) como yyyy-mm-dd. */
export function hoyArgentina(ahora: Date = new Date()) {
  return new Date(ahora.getTime() - 3 * 60 * 60 * 1000).toISOString().slice(0, 10)
}

export function sumarDias(iso: string, dias: number) {
  const d = new Date(iso + 'T00:00:00Z')
  d.setUTCDate(d.getUTCDate() + dias)
  return d.toISOString().slice(0, 10)
}

export function sumarUnAnio(iso: string) {
  const d = new Date(iso + 'T00:00:00Z')
  const mes = d.getUTCMonth()
  d.setUTCFullYear(d.getUTCFullYear() + 1)
  if (d.getUTCMonth() !== mes) d.setUTCDate(0) // 29/02 → 28/02
  return d.toISOString().slice(0, 10)
}

export function fechaCorta(iso: string | null | undefined) {
  if (!iso) return ''
  const [y, m, d] = iso.slice(0, 10).split('-')
  return `${d}/${m}/${y}`
}

export function filtrarPorSeguimiento<T extends { seguimiento?: BloqueSeguimiento | null }>(items: T[], filtro: FiltroSeguimiento): T[] {
  if (filtro === 'todos') return items
  return items.filter(({ seguimiento: s }) => {
    if (!s) return false
    switch (filtro) {
      case 'pendientes': return s.pendienteMotivo !== null
      case 'atrasados': return s.pendienteMotivo !== null && s.atrasado
      case 'sinContactar': return s.contactos === 0
      case 'abiertos': return s.tipo === 'Abierto'
      case 'ganados': return s.tipo === 'Ganado'
      case 'perdidos': return s.tipo === 'Perdido'
    }
  })
}

export type Severidad = 'success' | 'danger' | 'warn' | 'info' | 'secondary' | 'contrast'

/** Etiqueta de la columna "Seguimiento" del listado. */
export function etiquetaSeguimiento(s: BloqueSeguimiento | null | undefined): { texto: string; severidad: Severidad; detalle: string } | null {
  if (!s) return null
  const severidad: Severidad = s.tipo === 'Ganado' ? 'success' : s.tipo === 'Perdido' ? 'secondary'
    : s.pendienteMotivo && s.atrasado ? 'danger' : s.pendienteMotivo ? 'warn' : 'info'
  const partes: string[] = []
  if (s.pendienteMotivo) partes.push(`Recontactar (${textoMotivo(s.pendienteMotivo)})${s.atrasado ? ', atrasado' : ''}`)
  if (s.ultimoContactoFecha) partes.push(`Último contacto: ${fechaCorta(s.ultimoContactoFecha)}`)
  return { texto: s.estado, severidad, detalle: partes.join(' · ') }
}

export function textoMotivo(motivo: MotivoClave) {
  return motivo === '7' ? '7 días' : motivo === '20' ? '20 días' : 'Reprogramado'
}

export function textoAtraso(atraso: number) {
  if (atraso <= 0) return 'Vence hoy'
  return atraso === 1 ? '1 día de atraso' : `${atraso} días de atraso`
}

export type ChipRecontacto = 'todos' | MotivoClave
export const CHIPS_RECONTACTO: { value: ChipRecontacto; label: string; conteo: 'todos' | 'siete' | 'veinte' | 'reprogramados' }[] = [
  { value: 'todos', label: 'Todos', conteo: 'todos' },
  { value: '7', label: '7 días', conteo: 'siete' },
  { value: '20', label: '20 días', conteo: 'veinte' },
  { value: 'reprogramado', label: 'Reprogramados', conteo: 'reprogramados' },
]

export interface ContactoForm {
  estadoId: string | null
  nota: string
  proximoContacto: string | null
}

/** Misma validación que el backend: estado activo, nota hasta 500 y próximo contacto solo si sigue abierto (mañana a 1 año). */
export function validarContacto(form: ContactoForm, estados: EstadoSeguimiento[], hoy: string): Record<string, string> {
  const errores: Record<string, string> = {}
  const estado = estados.find(x => x.id === form.estadoId)
  if (!estado || !estado.activo) errores.estadoId = 'Elegí un estado de seguimiento.'
  if (form.nota.trim().length > MAX_NOTA) errores.nota = `La nota admite hasta ${MAX_NOTA} caracteres.`
  if (form.proximoContacto && estado) {
    if (estado.tipo !== 'Abierto') errores.proximoContacto = 'El próximo contacto solo se usa cuando el seguimiento sigue abierto.'
    else if (form.proximoContacto <= hoy) errores.proximoContacto = 'El próximo contacto tiene que ser a partir de mañana.'
    else if (form.proximoContacto > sumarUnAnio(hoy)) errores.proximoContacto = 'El próximo contacto puede ser como máximo dentro de un año.'
  }
  return errores
}

export function payloadContacto(form: ContactoForm, estados: EstadoSeguimiento[]) {
  const estado = estados.find(x => x.id === form.estadoId)
  return {
    estadoId: form.estadoId,
    nota: form.nota.trim() || null,
    proximoContacto: estado?.tipo === 'Abierto' && form.proximoContacto ? form.proximoContacto : null,
  }
}

/** Atajos para reprogramar: en 2 días, en una semana, en 15 días. */
export function atajosProximoContacto(hoy: string) {
  return [
    { label: 'En 2 días', fecha: sumarDias(hoy, 2) },
    { label: 'En 1 semana', fecha: sumarDias(hoy, 7) },
    { label: 'En 15 días', fecha: sumarDias(hoy, 15) },
  ]
}

/** Teléfono listo para pegar: sin espacios, guiones ni paréntesis (conserva el +). */
export function telefonoParaCopiar(telefono: string | null | undefined) {
  return (telefono ?? '').replace(/[^\d+]/g, '')
}

/** Mueve un estado una posición (para reordenar) y devuelve los ids en el orden nuevo. */
export function moverEstado(estados: EstadoSeguimiento[], id: string, delta: -1 | 1) {
  const ids = estados.map(x => x.id)
  const i = ids.indexOf(id)
  const j = i + delta
  if (i < 0 || j < 0 || j >= ids.length) return ids
  ;[ids[i], ids[j]] = [ids[j]!, ids[i]!]
  return ids
}

/** No se puede desactivar el último estado activo de tipo Ganado ni el último de tipo Perdido. */
export function puedeDesactivar(estados: EstadoSeguimiento[], estado: EstadoSeguimiento) {
  if (!estado.activo || estado.tipo === 'Abierto') return true
  return estados.some(x => x.id !== estado.id && x.activo && x.tipo === estado.tipo)
}

/** ?recontactos=1 abre el panel de recontactos al entrar a Presupuestos. */
export function abrirRecontactosDesdeQuery(query: Record<string, unknown>) {
  const valor = Array.isArray(query.recontactos) ? query.recontactos[0] : query.recontactos
  return valor === '1' || valor === 'true'
}
