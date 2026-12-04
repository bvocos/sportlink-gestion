// Cobro dividido en varias cajas (entrega inicial, cobro de saldo, pago de cuota).
// Cada fila es una caja con su importe en USD; la última fila es el resto y se calcula sola.
import { cajaPorDefecto, redondear, type CuentaCaja } from '@/cuentasCaja'

export interface FilaPago {
  cuentaCajaId: string | null
  importeUsd: number
}

export const IMPORTES_SUPERAN_TOTAL = 'Los importes superan el total.'

const buscar = (cuentas: CuentaCaja[], id: string | null) => cuentas.find(x => x.id === id) ?? null
const suma = (filas: FilaPago[]) => redondear(filas.reduce((s, x) => s + (Number(x.importeUsd) || 0), 0))

/** Por defecto una fila: la caja predeterminada en dólares con el total. Con partes guardadas, esas partes. */
export function filasIniciales(total: number, cuentas: CuentaCaja[], partes?: { cuentaCajaId: string; importeUsd: number }[] | null): FilaPago[] {
  if (partes?.length) return ajustarResto(partes.map(x => ({ cuentaCajaId: x.cuentaCajaId, importeUsd: Number(x.importeUsd) })), total)
  return [{ cuentaCajaId: cajaPorDefecto(cuentas), importeUsd: redondear(Number(total) || 0) }]
}

/** La última fila es el resto: total menos las demás (con una sola fila, sigue al total). */
export function ajustarResto(filas: FilaPago[], total: number): FilaPago[] {
  if (!filas.length) return filas
  const otras = filas.slice(0, -1)
  const ultima = { ...filas[filas.length - 1]!, importeUsd: redondear((Number(total) || 0) - suma(otras)) }
  return [...otras.map(x => ({ ...x })), ultima]
}

/** Agrega una caja que no esté usada; la nueva fila se lleva la mitad del resto actual. */
export function agregarFila(filas: FilaPago[], cuentas: CuentaCaja[], total: number): FilaPago[] {
  const usadas = new Set(filas.map(x => x.cuentaCajaId))
  const libre = cuentas.find(x => x.activa !== false && !usadas.has(x.id))
  if (!libre) return filas
  const copia = filas.map(x => ({ ...x }))
  const ultima = copia[copia.length - 1]
  if (ultima) ultima.importeUsd = redondear(Math.floor((Number(ultima.importeUsd) || 0) * 50) / 100)
  return ajustarResto([...copia, { cuentaCajaId: libre.id, importeUsd: 0 }], total)
}

export function quitarFila(filas: FilaPago[], indice: number, total: number): FilaPago[] {
  if (filas.length <= 1) return filas
  return ajustarResto(filas.filter((_, i) => i !== indice), total)
}

/** Cajas que ya usan las otras filas (para deshabilitarlas en el selector de esta fila). */
export function cajasUsadas(filas: FilaPago[], indice: number) {
  return new Set(filas.filter((_, i) => i !== indice).map(x => x.cuentaCajaId).filter(Boolean) as string[])
}

export function resumenPago(filas: FilaPago[], total: number) {
  const asignado = suma(filas)
  const falta = redondear((Number(total) || 0) - asignado)
  const ultima = filas[filas.length - 1]
  const error = filas.length > 1 && (ultima?.importeUsd ?? 0) <= 0 ? IMPORTES_SUPERAN_TOTAL
    : filas.some(x => !x.cuentaCajaId) ? 'Elegí la caja de cada parte.'
    : null
  return { total: redondear(Number(total) || 0), asignado, falta, error }
}

/** La cotización (única por cobro) se pide si alguna parte es en pesos. */
export function requiereCotizacionPagos(filas: FilaPago[], cuentas: CuentaCaja[]) {
  return filas.some(x => buscar(cuentas, x.cuentaCajaId)?.moneda === 'ARS')
}

/** Efectivo → "Efectivo", Banco → "Transferencia", mezcla → "Efectivo + Transferencia". */
export function medioPagoSugerido(filas: FilaPago[], cuentas: CuentaCaja[]) {
  const tipos = new Set(filas.map(x => buscar(cuentas, x.cuentaCajaId)?.tipo).filter(Boolean))
  if (tipos.size > 1) return 'Efectivo + Transferencia'
  return tipos.has('Banco') ? 'Transferencia' : 'Efectivo'
}

export function pesosDeParte(importeUsd: number, cotizacion?: number | null) {
  return cotizacion && cotizacion > 0 ? redondear((Number(importeUsd) || 0) * cotizacion) : null
}

/** Lo que se manda al servidor: una parte por fila. */
export function pagosPayload(filas: FilaPago[]) {
  return filas.filter(x => x.cuentaCajaId).map(x => ({ cuentaCajaId: x.cuentaCajaId!, importeUsd: redondear(Number(x.importeUsd) || 0) }))
}

/** "Efectivo dólares USD 1.000,00 + Banco pesos ARS 2.500.000,00" para el detalle de cobros. */
export function textoPartes(partes: { cuentaNombre?: string | null; moneda: string; importeMoneda: number }[] | null | undefined) {
  if (!partes?.length) return ''
  return partes.map(x => `${x.cuentaNombre ?? 'Caja'} ${x.moneda} ${Number(x.importeMoneda).toLocaleString('es-AR', { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`).join(' + ')
}
