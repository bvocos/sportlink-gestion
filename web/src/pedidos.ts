// Módulo de Pedidos: lógica pura (sin Vue ni HTTP) para el formulario, la recepción y el texto para compartir.

export type EstadoPedido = 'Abierto' | 'Enviado' | 'Recibido' | 'Cancelado'

export interface StockVariante { color: string | null; saldoM2: number }
export interface StockProducto {
  tipoCespedId: string
  nombre: string
  controlPorLotes: boolean
  colores: string[]
  stockActualM2: number
  variantes: StockVariante[]
}
export interface StockDeposito { id: string; nombre: string; controlaStock?: boolean; permiteRegistrarIngreso: boolean; productos: StockProducto[] }

export interface LineaPedido { tipoCespedId: string; producto?: string; color: string | null; cantidadM2: number | null; nota?: string | null }
export interface LineaDetalle {
  id?: string
  tipoCespedId: string
  producto: string
  color: string | null
  nota?: string | null
  cantidadPedidaM2: number
  cantidadRecibidaM2?: number | null
}
export interface PedidoParaCompartir { numero: number; fecha: string; proveedor: string; lineas: LineaDetalle[] }
/** Fila de la recepción: con lineaId es una línea del pedido; sin lineaId es algo que llegó y no estaba pedido. */
export interface LineaRecepcion {
  key: number
  lineaId?: string | null
  tipoCespedId: string
  producto: string
  color: string | null
  pedidoM2: number
  recibidoM2: number
  nota?: string | null
}

export const ESTADO_SEVERITY: Record<EstadoPedido, 'info' | 'warn' | 'success' | 'secondary'> = {
  Abierto: 'info', Enviado: 'warn', Recibido: 'success', Cancelado: 'secondary',
}

const numero = new Intl.NumberFormat('es-AR', { minimumFractionDigits: 0, maximumFractionDigits: 2 })
export const formatM2 = (value: number) => `${numero.format(round2(value))} m²`
export const round2 = (value: number) => Math.round((Number(value) || 0) * 100) / 100
const fechaAr = (iso: string) => { const [y, m, d] = iso.split('-'); return y && m && d ? `${d}/${m}/${y}` : iso }
export const numeroPedido = (n: number) => String(n).padStart(5, '0')

/** Clave de variante: producto + color sin distinguir mayúsculas (igual que el backend). */
export const claveVariante = (tipoCespedId: string, color: string | null | undefined) => `${tipoCespedId}|${(color ?? '').toUpperCase()}`

export interface TotalVariante { tipoCespedId: string; producto: string; color: string | null; totalM2: number; lineas: number }

/**
 * Totales por producto+color (sin distinguir mayúsculas), en orden de primera aparición y con el nombre/color tal como
 * se cargó la primera vez. Un pedido puede repetir una variante en varias líneas, cada una con su nota (para quién es).
 */
export function resumenPorVariante(lineas: LineaPedido[]): TotalVariante[] {
  const map = new Map<string, TotalVariante>()
  for (const linea of lineas) {
    if (!linea.tipoCespedId) continue
    const clave = claveVariante(linea.tipoCespedId, linea.color)
    const actual = map.get(clave) ?? { tipoCespedId: linea.tipoCespedId, producto: linea.producto ?? '', color: linea.color, totalM2: 0, lineas: 0 }
    actual.totalM2 = round2(actual.totalM2 + (Number(linea.cantidadM2) || 0))
    actual.lineas++
    map.set(clave, actual)
  }
  return [...map.values()]
}

export const hayVariantesRepetidas = (lineas: LineaPedido[]) => resumenPorVariante(lineas).some(x => x.lineas > 1)

export function totalM2(lineas: { cantidadM2: number | null }[]) {
  return round2(lineas.reduce((sum, linea) => sum + (Number(linea.cantidadM2) || 0), 0))
}

export function subtotalesPorProducto(lineas: LineaPedido[]) {
  const map = new Map<string, { producto: string; totalM2: number }>()
  for (const linea of lineas) {
    if (!linea.tipoCespedId) continue
    const actual = map.get(linea.tipoCespedId) ?? { producto: linea.producto ?? '', totalM2: 0 }
    actual.totalM2 = round2(actual.totalM2 + (Number(linea.cantidadM2) || 0))
    map.set(linea.tipoCespedId, actual)
  }
  return [...map.values()]
}

/** Productos que se pueden pedir: unión de los depósitos con control de stock, sin productos por lotes. */
export function productosPedibles(depositos: StockDeposito[]) {
  const map = new Map<string, StockProducto>()
  for (const deposito of depositos)
    for (const producto of deposito.productos)
      if (!producto.controlPorLotes && !map.has(producto.tipoCespedId)) map.set(producto.tipoCespedId, producto)
  return [...map.values()].sort((a, b) => a.nombre.localeCompare(b.nombre, 'es'))
}

/** Stock actual de la variante sumando los depósitos con control de stock de la sucursal. */
export function stockVariante(depositos: StockDeposito[], tipoCespedId: string, color: string | null) {
  let total = 0
  for (const deposito of depositos) {
    const producto = deposito.productos.find(x => x.tipoCespedId === tipoCespedId)
    if (!producto) continue
    if (!producto.colores.length) total += Number(producto.stockActualM2) || 0
    else total += producto.variantes.filter(v => (v.color ?? '').toUpperCase() === (color ?? '').toUpperCase())
      .reduce((sum, v) => sum + (Number(v.saldoM2) || 0), 0)
  }
  return round2(total)
}

/** Texto plano para WhatsApp o mail. */
export function textoParaCopiar(pedido: PedidoParaCompartir) {
  const lineas = pedido.lineas.filter(x => x.cantidadPedidaM2 > 0)
  const renglones = lineas.map(linea => {
    const variante = linea.color ? ` ${linea.color}` : ''
    const nota = linea.nota ? ` (${linea.nota})` : ''
    return `- ${linea.producto}${variante}: ${formatM2(linea.cantidadPedidaM2)}${nota}`
  })
  const comoPedido = lineas.map(x => ({ tipoCespedId: x.tipoCespedId, producto: x.producto, color: x.color, cantidadM2: x.cantidadPedidaM2 }))
  // Con variantes repetidas (una línea por destinatario) se agrega el total por producto y color.
  const resumen = hayVariantesRepetidas(comoPedido)
    ? ['Resumen:', ...resumenPorVariante(comoPedido).map(x => `- ${x.producto}${x.color ? ` ${x.color}` : ''}: ${formatM2(x.totalM2)}`)]
    : []
  return [`Pedido N° ${pedido.numero} – ${fechaAr(pedido.fecha)} – ${pedido.proveedor}`, ...renglones, ...resumen, `Total: ${formatM2(totalM2(comoPedido))}`].join('\n')
}

/** Recepción precargada con lo pedido: una fila por línea del pedido (con su id y su nota). */
export function precargarRecepcion(lineas: LineaDetalle[]): LineaRecepcion[] {
  return lineas.filter(x => x.cantidadPedidaM2 > 0).map((linea, index) => ({
    key: index, lineaId: linea.id ?? null, tipoCespedId: linea.tipoCespedId, producto: linea.producto, color: linea.color,
    pedidoM2: round2(linea.cantidadPedidaM2), recibidoM2: round2(linea.cantidadPedidaM2), nota: linea.nota ?? null,
  }))
}

export type TipoDiferencia = 'igual' | 'faltante' | 'sobrante'
export interface Diferencia {
  lineaId: string | null
  tipoCespedId: string
  producto: string
  color: string | null
  nota: string | null
  pedidoM2: number
  recibidoM2: number
  diferenciaM2: number
  tipo: TipoDiferencia
}

export const tipoDiferencia = (pedido: number, recibido: number): TipoDiferencia =>
  round2(recibido) === round2(pedido) ? 'igual' : round2(recibido) < round2(pedido) ? 'faltante' : 'sobrante'

/**
 * Diferencias por fila (como el backend): no se agrupa por variante, así dos líneas del mismo producto y color con
 * distinta nota se controlan por separado. Las filas agregadas en la recepción tienen pedido 0 ("no estaba pedido").
 */
export function calcularDiferencias(lineas: LineaRecepcion[]): Diferencia[] {
  return lineas.filter(x => x.tipoCespedId).map(linea => {
    const pedidoM2 = linea.lineaId ? round2(linea.pedidoM2) : 0
    const recibidoM2 = round2(linea.recibidoM2)
    return {
      lineaId: linea.lineaId ?? null, tipoCespedId: linea.tipoCespedId, producto: linea.producto, color: linea.color, nota: linea.nota ?? null,
      pedidoM2, recibidoM2, diferenciaM2: round2(recibidoM2 - pedidoM2), tipo: tipoDiferencia(pedidoM2, recibidoM2),
    }
  })
}

/** Resumen para confirmar ("Faltan X m² de… (nota)", "Sobran Y m² de…"); vacío si todo coincide. */
export function resumenDiferencias(diferencias: Diferencia[]) {
  const nombre = (d: Diferencia) => `${d.color ? `${d.producto} ${d.color}` : d.producto}${d.nota ? ` (${d.nota})` : ''}`
  const faltan = diferencias.filter(d => d.tipo === 'faltante').map(d => `Faltan ${formatM2(-d.diferenciaM2)} de ${nombre(d)}`)
  const sobran = diferencias.filter(d => d.tipo === 'sobrante').map(d => `Sobran ${formatM2(d.diferenciaM2)} de ${nombre(d)}${d.lineaId ? '' : ' (no estaba pedido)'}`)
  return [...faltan, ...sobran]
}

/**
 * Cuerpo de la recepción para el backend. Las líneas del pedido viajan siempre con su pedidoLineaId (en 0 si no
 * llegaron); las filas agregadas sin id solo si tienen cantidad.
 */
export function cuerpoRecepcion(lineas: LineaRecepcion[]) {
  return lineas.filter(x => x.tipoCespedId && (x.lineaId || Number(x.recibidoM2) > 0))
    .map(x => ({ pedidoLineaId: x.lineaId || null, tipoCespedId: x.tipoCespedId, color: x.color || null, cantidadM2: round2(x.recibidoM2) }))
}

/** Hay algo para ingresar al stock (al menos una fila con cantidad). */
export const hayCantidadRecibida = (lineas: LineaRecepcion[]) => lineas.some(x => x.tipoCespedId && Number(x.recibidoM2) > 0)

export const tieneMasDeDosDecimales = (value: number) => Math.abs(Math.round(value * 100) - value * 100) > 1e-6
