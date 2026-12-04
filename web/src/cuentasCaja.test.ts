import { describe, expect, it } from 'vitest'
import {
  cajaPorDefecto, calcularTransferencia, etiquetaCaja, medioPagoPorCaja, opcionesCaja, opcionesMovimientoManual, opcionesTransferencia, puedeMoverCaja, requiereCotizacion,
  type CuentaCaja,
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

  it('solo el administrador mueve a mano cajas de banco', () => {
    expect(puedeMoverCaja(bancoArs, false)).toBe(false)
    expect(puedeMoverCaja(bancoArs, true)).toBe(true)
    expect(puedeMoverCaja(efectivoUsd, false)).toBe(true)
    expect(puedeMoverCaja(null, true)).toBe(false)
  })

  it('la transferencia ofrece las cajas de banco a cualquiera; ingresar/retirar las bloquea a no administradores', () => {
    const cuentas = [efectivoUsd, bancoArs, inactiva]
    const transferencia = opcionesTransferencia(cuentas)
    expect(transferencia.map(x => x.id)).toEqual(['eu', 'ba'])
    expect(transferencia.every(x => !('bloqueada' in x))).toBe(true)
    expect(opcionesMovimientoManual(cuentas, false).map(x => [x.id, x.bloqueada])).toEqual([['eu', false], ['ba', true]])
    expect(opcionesMovimientoManual(cuentas, true).every(x => !x.bloqueada)).toBe(true)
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
