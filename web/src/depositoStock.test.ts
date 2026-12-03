import { describe, expect, it } from 'vitest'
import {
  avisoConversion, controlaStock, depositoPorDefecto, etiquetaDeposito, productosParaDeposito,
  puedeDesmarcarControl, requiereCodigoImportacion,
} from './depositoStock'

const real = { id: 'real', nombre: 'San Francisco', controlaStock: true, esPropio: true }
const otroReal = { id: 'otro', nombre: 'Galpón', controlaStock: true }
const ficticio = { id: 'fic', nombre: 'Showroom', controlaStock: false }

describe('depósitos sin control de stock', () => {
  it('elige por defecto el propio, después el primero que controla stock', () => {
    expect(depositoPorDefecto([ficticio, otroReal, real])).toBe('real')
    expect(depositoPorDefecto([ficticio, otroReal])).toBe('otro')
    expect(depositoPorDefecto([ficticio])).toBe('fic')
    expect(depositoPorDefecto([])).toBe('')
  })

  it('etiqueta los depósitos ficticios y trata el dato faltante como "controla stock"', () => {
    expect(etiquetaDeposito(ficticio)).toBe('Showroom · Sin control de stock')
    expect(etiquetaDeposito(real)).toBe('San Francisco')
    expect(controlaStock({})).toBe(true)
  })

  it('en un ficticio ofrece todos los productos activos de la sucursal', () => {
    const productos = [
      { id: 'a', depositoIds: ['real'], activo: true },
      { id: 'b', depositoId: 'otro', activo: true },
      { id: 'c', depositoIds: ['real'], activo: false },
    ]
    expect(productosParaDeposito(productos, 'fic', false).map(x => x.id)).toEqual(['a', 'b'])
    expect(productosParaDeposito(productos, 'real', true).map(x => x.id)).toEqual(['a', 'c'])
  })

  it('exige código de importación solo en depósitos que controlan stock', () => {
    const importado = { id: 'i', esImportado: true }
    expect(requiereCodigoImportacion(true, true, importado)).toBe(true)
    expect(requiereCodigoImportacion(false, true, importado)).toBe(false)
    expect(requiereCodigoImportacion(true, false, importado)).toBe(false)
    expect(requiereCodigoImportacion(true, true, { id: 'l', esImportado: true, controlPorLotes: true })).toBe(false)
  })

  it('no deja desmarcar el depósito propio de la sucursal', () => {
    expect(puedeDesmarcarControl(real)).toBe(false)
    expect(puedeDesmarcarControl(otroReal)).toBe(true)
  })

  it('avisa antes de convertir un depósito con historial', () => {
    expect(avisoConversion({ ventas: 0, movimientos: 0, saldoTotalM2: 0 })).toBeNull()
    expect(avisoConversion({ ventas: 3, movimientos: 1, saldoTotalM2: 12.5 }, v => String(v)))
      .toBe('Este depósito tiene 3 ventas, 1 movimiento y 12.5 m² de stock. Quedará congelado como historial. Las ventas nuevas no moverán stock.')
  })
})
