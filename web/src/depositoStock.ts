// Depósitos que no controlan stock ("ficticios"): reglas de la pantalla de ventas y de administración.
// La configuración es por depósito (controlaStock), nunca por nombre de sucursal.

export interface DepositoStock {
  id: string
  nombre: string
  controlaStock?: boolean
  esPropio?: boolean
  activo?: boolean
}

export interface ProductoVenta {
  id: string
  activo?: boolean
  esImportado?: boolean
  controlPorLotes?: boolean
  depositoId?: string
  depositoIds?: string[]
}

export interface ResumenDeposito {
  ventas: number
  movimientos: number
  saldoTotalM2: number
}

export const SIN_CONTROL_DE_STOCK = 'Sin control de stock'

/** Un depósito sin el dato (respuestas viejas) se considera que controla stock. */
export function controlaStock(deposito?: Pick<DepositoStock, 'controlaStock'> | null): boolean {
  return deposito?.controlaStock !== false
}

/** Depósito por defecto de una venta: el propio de la sucursal, si no el primero que controla stock, si no el primero. */
export function depositoPorDefecto(depositos: DepositoStock[]): string {
  return (depositos.find(x => x.esPropio && controlaStock(x))
    ?? depositos.find(x => controlaStock(x))
    ?? depositos[0])?.id ?? ''
}

export function etiquetaDeposito(deposito: DepositoStock): string {
  return controlaStock(deposito) ? deposito.nombre : `${deposito.nombre} · ${SIN_CONTROL_DE_STOCK}`
}

/**
 * Productos que se pueden vender desde el depósito: si controla stock, los asignados a ese depósito;
 * si no, todos los productos activos de la sucursal.
 */
export function productosParaDeposito<T extends ProductoVenta>(productos: T[], depositoId: string, controla: boolean): T[] {
  if (!controla) return productos.filter(x => x.activo !== false)
  return productos.filter(x => (x.depositoIds?.length ? x.depositoIds : [x.depositoId]).includes(depositoId))
}

/** El código de importación es obligatorio solo en depósitos que controlan stock (los lotes traen el suyo). */
export function requiereCodigoImportacion(controla: boolean, usaImportaciones: boolean, producto?: ProductoVenta | null): boolean {
  return controla && usaImportaciones && !!producto?.esImportado && !producto?.controlPorLotes
}

/** El depósito propio de la sucursal siempre controla stock. */
export function puedeDesmarcarControl(deposito?: DepositoStock | null): boolean {
  return !deposito?.esPropio
}

/** Aviso antes de pasar un depósito con historial a "sin control de stock"; null si no tiene historial. */
export function avisoConversion(resumen: ResumenDeposito, formatoM2 = (v: number) => v.toLocaleString('es-AR')): string | null {
  if (!resumen.ventas && !resumen.movimientos && !resumen.saldoTotalM2) return null
  return `Este depósito tiene ${resumen.ventas} ${resumen.ventas === 1 ? 'venta' : 'ventas'}, `
    + `${resumen.movimientos} ${resumen.movimientos === 1 ? 'movimiento' : 'movimientos'} y `
    + `${formatoM2(resumen.saldoTotalM2)} m² de stock. Quedará congelado como historial. `
    + 'Las ventas nuevas no moverán stock.'
}
