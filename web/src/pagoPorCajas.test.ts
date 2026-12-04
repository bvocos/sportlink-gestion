import { describe, expect, it } from 'vitest'
import type { CuentaCaja } from './cuentasCaja'
import {
  IMPORTES_SUPERAN_TOTAL, agregarFila, ajustarResto, cajasUsadas, filasIniciales, medioPagoSugerido, pagosPayload,
  pesosDeParte, quitarFila, requiereCotizacionPagos, resumenPago, textoPartes,
} from './pagoPorCajas'

const cuentas: CuentaCaja[] = [
  { id: 'eu', nombre: 'Efectivo dólares', moneda: 'USD', tipo: 'Efectivo', esPredeterminada: true },
  { id: 'ea', nombre: 'Efectivo pesos', moneda: 'ARS', tipo: 'Efectivo', esPredeterminada: true },
  { id: 'ba', nombre: 'Banco pesos', moneda: 'ARS', tipo: 'Banco' },
]

describe('cobro dividido en cajas', () => {
  it('arranca con una fila en la predeterminada en dólares que sigue al total', () => {
    const filas = filasIniciales(3000, cuentas)
    expect(filas).toEqual([{ cuentaCajaId: 'eu', importeUsd: 3000 }])
    expect(ajustarResto(filas, 2500)).toEqual([{ cuentaCajaId: 'eu', importeUsd: 2500 }])
  })

  it('al dividir agrega una caja libre y la última fila es siempre el resto', () => {
    let filas = agregarFila(filasIniciales(3000, cuentas), cuentas, 3000)
    expect(filas).toEqual([{ cuentaCajaId: 'eu', importeUsd: 1500 }, { cuentaCajaId: 'ea', importeUsd: 1500 }])
    filas[0]!.importeUsd = 1000
    filas = ajustarResto(filas, 3000)
    expect(filas[1]!.importeUsd).toBe(2000)
    expect(resumenPago(filas, 3000)).toEqual({ total: 3000, asignado: 3000, falta: 0, error: null })
    filas = agregarFila(filas, cuentas, 3000)
    expect(filas.map(x => x.cuentaCajaId)).toEqual(['eu', 'ea', 'ba'])
    expect(filas.reduce((s, x) => s + x.importeUsd, 0)).toBe(3000)
    // No hay más cajas libres.
    expect(agregarFila(filas, cuentas, 3000)).toBe(filas)
  })

  it('deshabilita las cajas usadas por otras filas', () => {
    const filas = [{ cuentaCajaId: 'eu', importeUsd: 1 }, { cuentaCajaId: 'ba', importeUsd: 2 }]
    expect([...cajasUsadas(filas, 0)]).toEqual(['ba'])
    expect([...cajasUsadas(filas, 1)]).toEqual(['eu'])
  })

  it('marca error si los importes superan el total y permite quitar filas', () => {
    let filas = ajustarResto([{ cuentaCajaId: 'eu', importeUsd: 3500 }, { cuentaCajaId: 'ba', importeUsd: 0 }], 3000)
    expect(filas[1]!.importeUsd).toBe(-500)
    expect(resumenPago(filas, 3000).error).toBe(IMPORTES_SUPERAN_TOTAL)
    filas = quitarFila(filas, 1, 3000)
    expect(filas).toEqual([{ cuentaCajaId: 'eu', importeUsd: 3000 }])
    expect(resumenPago(ajustarResto([{ cuentaCajaId: 'eu', importeUsd: 1000 }, { cuentaCajaId: 'ba', importeUsd: 0 }], 1500), 1500))
      .toEqual({ total: 1500, asignado: 1500, falta: 0, error: null })
  })

  it('pide cotización solo si hay pesos y calcula los pesos de cada parte', () => {
    expect(requiereCotizacionPagos([{ cuentaCajaId: 'eu', importeUsd: 1 }], cuentas)).toBe(false)
    expect(requiereCotizacionPagos([{ cuentaCajaId: 'eu', importeUsd: 1 }, { cuentaCajaId: 'ba', importeUsd: 1 }], cuentas)).toBe(true)
    expect(pesosDeParte(2000, 1250)).toBe(2_500_000)
    expect(pesosDeParte(2000, null)).toBeNull()
  })

  it('sugiere el medio de pago según los tipos de caja', () => {
    expect(medioPagoSugerido([{ cuentaCajaId: 'eu', importeUsd: 1 }], cuentas)).toBe('Efectivo')
    expect(medioPagoSugerido([{ cuentaCajaId: 'ba', importeUsd: 1 }], cuentas)).toBe('Transferencia')
    expect(medioPagoSugerido([{ cuentaCajaId: 'eu', importeUsd: 1 }, { cuentaCajaId: 'ba', importeUsd: 1 }], cuentas)).toBe('Efectivo + Transferencia')
  })

  it('arma el pedido y el texto de las partes', () => {
    expect(pagosPayload([{ cuentaCajaId: 'eu', importeUsd: 1000 }, { cuentaCajaId: 'ba', importeUsd: 2000 }]))
      .toEqual([{ cuentaCajaId: 'eu', importeUsd: 1000 }, { cuentaCajaId: 'ba', importeUsd: 2000 }])
    expect(filasIniciales(3000, cuentas, [{ cuentaCajaId: 'eu', importeUsd: 1000 }, { cuentaCajaId: 'ba', importeUsd: 2000 }]))
      .toEqual([{ cuentaCajaId: 'eu', importeUsd: 1000 }, { cuentaCajaId: 'ba', importeUsd: 2000 }])
    expect(textoPartes([{ cuentaNombre: 'Efectivo dólares', moneda: 'USD', importeMoneda: 1000 }, { cuentaNombre: 'Banco pesos', moneda: 'ARS', importeMoneda: 2500000 }]))
      .toBe('Efectivo dólares USD 1.000,00 + Banco pesos ARS 2.500.000,00')
  })
})
