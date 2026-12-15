import { describe, expect, it } from 'vitest'
import {
  cajaPorDefecto, calcularTransferencia, etiquetaCaja, medioPagoPorCaja, opcionesCaja, opcionesMovimientoManual, opcionesTransferencia, puedeMoverCaja, requiereCotizacion,
  motivoBancoBloqueado, SIN_PERMISO_INGRESO_BANCO, SIN_PERMISO_RETIRO_BANCO, equivalenteUsdCaja, LEYENDA_TOTAL_CAJAS, type CuentaCaja,
} from './cuentasCaja'

const efectivoUsd: CuentaCaja = { id: 'eu', nombre: 'Efectivo dólares', moneda: 'USD', tipo: 'Efectivo', esPredeterminada: true }
const efectivoArs: CuentaCaja = { id: 'ea', nombre: 'Efectivo pesos', moneda: 'ARS', tipo: 'Efectivo', esPredeterminada: true }
const bancoArs: CuentaCaja = { id: 'ba', nombre: 'Banco pesos', moneda: 'ARS', tipo: 'Banco' }
const inactiva: CuentaCaja = { id: 'x', nombre: 'Vieja', moneda: 'USD', tipo: 'Efectivo', activa: false }

describe('cajas por cuenta', () => {
  it('ofrece solo las cajas activas, con nombre y moneda', () => {
    const opciones = opcionesCaja([bancoArs, efectivoUsd, inactiva])
    expect(opciones.map(x => x.id)).toEqual(['ba', 'eu'])
    expect(opciones[0]!.etiqueta).toBe('Banco pesos (ARS)')
    expect(etiquetaCaja(efectivoUsd)).toBe('Efectivo dólares (USD)')
  })

  it('elige por defecto la predeterminada en dólares', () => {
    expect(cajaPorDefecto([bancoArs, efectivoArs, efectivoUsd])).toBe('eu')
    expect(cajaPorDefecto([bancoArs, efectivoArs, efectivoUsd], 'ARS')).toBe('ea')
    expect(cajaPorDefecto([bancoArs])).toBe('ba')
    expect(cajaPorDefecto([])).toBeNull()
  })

  it('pide cotización solo en cajas en pesos', () => {
    expect(requiereCotizacion(bancoArs)).toBe(true)
    expect(requiereCotizacion(efectivoUsd)).toBe(false)
    expect(requiereCotizacion(null)).toBe(false)
  })

  it('precarga el medio de pago según el tipo de caja', () => {
    expect(medioPagoPorCaja(bancoArs)).toBe('Transferencia')
    expect(medioPagoPorCaja(efectivoUsd)).toBe('Efectivo')
  })

  it('banco: ingresar y retirar con el permiso o siendo administrador', () => {
    expect(puedeMoverCaja(bancoArs, false, false)).toBe(false)
    expect(puedeMoverCaja(bancoArs, false, true)).toBe(true)
    expect(puedeMoverCaja(bancoArs, true, false)).toBe(true)
    // Efectivo: siempre (alcanza caja.crear).
    expect(puedeMoverCaja(efectivoUsd, false, false)).toBe(true)
    expect(puedeMoverCaja(null, true, true)).toBe(false)
  })

  it('el mensaje de bloqueo depende del tipo de movimiento', () => {
    expect(motivoBancoBloqueado('Retiro')).toBe(SIN_PERMISO_RETIRO_BANCO)
    expect(motivoBancoBloqueado('Ingreso')).toBe(SIN_PERMISO_INGRESO_BANCO)
  })

  it('la transferencia ofrece las cajas de banco a cualquiera; ingresar/retirar las bloquea sin el permiso', () => {
    const cuentas = [efectivoUsd, bancoArs, inactiva]
    const transferencia = opcionesTransferencia(cuentas)
    expect(transferencia.map(x => x.id)).toEqual(['eu', 'ba'])
    expect(transferencia.every(x => !('bloqueada' in x))).toBe(true)
    const bloqueo = (admin: boolean, permiso: boolean) =>
      opcionesMovimientoManual(cuentas, admin, permiso).map(x => [x.id, x.bloqueada])
    expect(bloqueo(false, false)).toEqual([['eu', false], ['ba', true]])
    expect(bloqueo(false, true)).toEqual([['eu', false], ['ba', false]])
    expect(bloqueo(true, false)).toEqual([['eu', false], ['ba', false]])
  })

  it('calcula lo que se acredita en una transferencia', () => {
    expect(calcularTransferencia('USD', 'USD', 100)).toEqual({ montoUsd: 100, acreditado: 100 })
    expect(calcularTransferencia('USD', 'ARS', 50, 1000)).toEqual({ montoUsd: 50, acreditado: 50000 })
    expect(calcularTransferencia('ARS', 'USD', 20000, 1000)).toEqual({ montoUsd: 20, acreditado: 20 })
    expect(calcularTransferencia('ARS', 'ARS', 10000, 1000)).toEqual({ montoUsd: 10, acreditado: 10000 })
    expect(calcularTransferencia('ARS', 'USD', 1001, 200)).toEqual({ montoUsd: 5.01, acreditado: 5.01 })
    expect(calcularTransferencia('USD', 'ARS', 10, null)).toBeNull()
  })
})

describe('total de cajas en USD', () => {
  it('muestra la línea ≈ USD solo en las cajas en pesos', () => {
    expect(equivalenteUsdCaja({ ...bancoArs, saldoUsdEquivalente: 500 })).toBe('≈ USD 500,00')
    expect(equivalenteUsdCaja({ ...efectivoArs, saldoUsdEquivalente: 1234.5 })).toBe('≈ USD 1.234,50')
    expect(equivalenteUsdCaja(efectivoArs)).toBe('≈ USD 0,00')
    expect(equivalenteUsdCaja({ ...efectivoUsd, saldoUsdEquivalente: 3400 })).toBeNull()
  })

  it('explica cómo se arma el total', () => {
    expect(LEYENDA_TOTAL_CAJAS).toBe('Cajas en dólares + cajas en pesos a su costo promedio')
  })
})

describe('CajaView', () => {
  it('usa la leyenda nueva y la línea ≈ USD en los recuadros de caja', async () => {
    const { readFileSync } = await import('node:fs')
    const vista = readFileSync(new URL('./views/CajaView.vue', import.meta.url), 'utf8')
    const conCuentas = vista.slice(vista.indexOf('caja-total-row'), vista.indexOf('<div v-else class="summary-metrics">'))
    expect(conCuentas).toContain('{{ LEYENDA_TOTAL_CAJAS }}')
    expect(conCuentas).not.toContain('Calculado desde el historial')
    expect(conCuentas).toContain('equivalenteUsdCaja(cuenta)')
    // Sin varias cajas (Buenos Aires) el texto sigue como antes.
    expect(vista.slice(vista.indexOf('<div v-else class="summary-metrics">'))).toContain('Calculado desde el historial')
  })
})
