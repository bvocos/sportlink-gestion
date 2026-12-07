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

export interface LineaPedido { tipoCespedId: string; producto?: string; color: string | null; cantidadM2: number; nota?: string | null }
export interface LineaDetalle {
  tipoCespedId: string
  producto: string
  color: string | null
  nota?: string | null
  cantidadPedidaM2: number
  cantidadRecibidaM2?: number | null
}
export interface PedidoParaCompartir { numero: number; fecha: string; proveedor: string; lineas: LineaDetalle[] }
export interface LineaRecepcion { key: number; tipoCespedId: string; producto: string; color: string | null; pedidoM2: number; recibidoM2: number; nota?: string | null }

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

/** Índices de líneas que repiten producto+color de una línea anterior. */
export function lineasDuplicadas(lineas: Pick<LineaPedido, 'tipoCespedId' | 'color'>[]) {
  const vistas = new Map<string, number>()
  const duplicadas = new Map<number, number>()
  lineas.forEach((linea, index) => {
    if (!linea.tipoCespedId) return
    const clave = claveVariante(linea.tipoCespedId, linea.color)
    const anterior = vistas.get(clave)
    if (anterior === undefined) vistas.set(clave, index)
    else duplicadas.set(index, anterior)
  })
  return duplicadas
}

export function totalM2(lineas: { cantidadM2: number }[]) {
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
  const total = totalM2(lineas.map(x => ({ cantidadM2: x.cantidadPedidaM2 })))
  return [`Pedido N° ${pedido.numero} – ${fechaAr(pedido.fecha)} – ${pedido.proveedor}`, ...renglones, `Total: ${formatM2(total)}`].join('\n')
}

/** Recepción precargada con lo pedido (solo líneas con cantidad pedida). */
export function precargarRecepcion(lineas: LineaDetalle[]): LineaRecepcion[] {
  return lineas.filter(x => x.cantidadPedidaM2 > 0).map((linea, index) => ({
    key: index, tipoCespedId: linea.tipoCespedId, producto: linea.producto, color: linea.color,
    pedidoM2: round2(linea.cantidadPedidaM2), recibidoM2: round2(linea.cantidadPedidaM2), nota: linea.nota ?? null,
  }))
}

export type TipoDiferencia = 'igual' | 'faltante' | 'sobrante'
export interface Diferencia { tipoCespedId: string; producto: string; color: string | null; pedidoM2: number; recibidoM2: number; diferenciaM2: number; tipo: TipoDiferencia }

export const tipoDiferencia = (pedido: number, recibido: number): TipoDiferencia =>
  round2(recibido) === round2(pedido) ? 'igual' : round2(recibido) < round2(pedido) ? 'faltante' : 'sobrante'

/**
 * Diferencias por variante entre lo pedido y lo recibido. Suma las líneas repetidas de la recepción (como el backend)
 * y agrega lo recibido que no estaba en el pedido.
 */
export function calcularDiferencias(lineas: LineaRecepcion[]): Diferencia[] {
  const map = new Map<string, Diferencia>()
  for (const linea of lineas) {
    if (!linea.tipoCespedId) continue
    const clave = claveVariante(linea.tipoCespedId, linea.color)
    const actual = map.get(clave) ?? { tipoCespedId: linea.tipoCespedId, producto: linea.producto, color: linea.color, pedidoM2: 0, recibidoM2: 0, diferenciaM2: 0, tipo: 'igual' as TipoDiferencia }
    actual.pedidoM2 = round2(actual.pedidoM2 + (Number(linea.pedidoM2) || 0))
    actual.recibidoM2 = round2(actual.recibidoM2 + (Number(linea.recibidoM2) || 0))
    map.set(clave, actual)
  }
  return [...map.values()].map(x => ({ ...x, diferenciaM2: round2(x.recibidoM2 - x.pedidoM2), tipo: tipoDiferencia(x.pedidoM2, x.recibidoM2) }))
}

/** Resumen para confirmar ("Faltan X m² de…, sobran Y m² de…"); vacío si todo coincide. */
export function resumenDiferencias(diferencias: Diferencia[]) {
  const nombre = (d: Diferencia) => d.color ? `${d.producto} ${d.color}` : d.producto
  const faltan = diferencias.filter(d => d.tipo === 'faltante').map(d => `Faltan ${formatM2(-d.diferenciaM2)} de ${nombre(d)}`)
  const sobran = diferencias.filter(d => d.tipo === 'sobrante').map(d => `Sobran ${formatM2(d.diferenciaM2)} de ${nombre(d)}${d.pedidoM2 === 0 ? ' (no estaba pedido)' : ''}`)
  return [...faltan, ...sobran]
}

/** Cuerpo de la recepción para el backend: omite las líneas en 0 (lo que no llegó). */
export function cuerpoRecepcion(lineas: LineaRecepcion[]) {
  return lineas.filter(x => x.tipoCespedId && Number(x.recibidoM2) > 0)
    .map(x => ({ tipoCespedId: x.tipoCespedId, color: x.color || null, cantidadM2: round2(x.recibidoM2) }))
}

export const tieneMasDeDosDecimales = (value: number) => Math.abs(Math.round(value * 100) - value * 100) > 1e-6
