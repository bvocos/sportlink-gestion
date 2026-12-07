import { describe, expect, it } from 'vitest'
import {
  calcularDiferencias, cuerpoRecepcion, lineasDuplicadas, precargarRecepcion, productosPedibles, resumenDiferencias,
  stockVariante, subtotalesPorProducto, textoParaCopiar, tieneMasDeDosDecimales, totalM2, type StockDeposito,
} from './pedidos'

const depositos: StockDeposito[] = [
  { id: 'd1', nombre: 'Central', permiteRegistrarIngreso: true, productos: [
    { tipoCespedId: 'p1', nombre: 'Padelgrass', controlPorLotes: false, colores: ['Verde', 'Azul'], stockActualM2: 150, variantes: [{ color: 'Verde', saldoM2: 100 }, { color: 'Azul', saldoM2: 50 }] },
    { tipoCespedId: 'p2', nombre: 'Básico', controlPorLotes: false, colores: [], stockActualM2: 20, variantes: [{ color: null, saldoM2: 20 }] },
    { tipoCespedId: 'p3', nombre: 'Con rollos', controlPorLotes: true, colores: [], stockActualM2: 0, variantes: [] },
  ] },
  { id: 'd2', nombre: 'Depósito 2', permiteRegistrarIngreso: true, productos: [
    { tipoCespedId: 'p1', nombre: 'Padelgrass', controlPorLotes: false, colores: ['Verde', 'Azul'], stockActualM2: 10, variantes: [{ color: 'verde', saldoM2: 10 }] },
  ] },
]

describe('pedidos: formulario', () => {
  it('detecta producto+color repetido sin distinguir mayúsculas', () => {
    const duplicadas = lineasDuplicadas([
      { tipoCespedId: 'p1', color: 'Verde' }, { tipoCespedId: 'p1', color: 'Azul' }, { tipoCespedId: 'p1', color: 'VERDE' },
      { tipoCespedId: 'p2', color: null }, { tipoCespedId: '', color: null }, { tipoCespedId: 'p2', color: null },
    ])
    expect([...duplicadas.entries()]).toEqual([[2, 0], [5, 3]])
  })
  it('suma totales y subtotales por producto', () => {
    const lineas = [
      { tipoCespedId: 'p1', producto: 'Padelgrass', color: 'Verde', cantidadM2: 100.25 },
      { tipoCespedId: 'p1', producto: 'Padelgrass', color: 'Azul', cantidadM2: 50 },
      { tipoCespedId: 'p2', producto: 'Básico', color: null, cantidadM2: 20 },
    ]
    expect(totalM2(lineas)).toBe(170.25)
    expect(subtotalesPorProducto(lineas)).toEqual([{ producto: 'Padelgrass', totalM2: 150.25 }, { producto: 'Básico', totalM2: 20 }])
  })
  it('lista productos pedibles sin lotes y suma el stock por color entre depósitos', () => {
    expect(productosPedibles(depositos).map(x => x.tipoCespedId)).toEqual(['p2', 'p1'])
    expect(stockVariante(depositos, 'p1', 'Verde')).toBe(110)
    expect(stockVariante(depositos, 'p1', 'Azul')).toBe(50)
    expect(stockVariante(depositos, 'p1', 'Negro')).toBe(0)
    expect(stockVariante(depositos, 'p2', null)).toBe(20)
  })
  it('valida hasta 2 decimales', () => {
    expect(tieneMasDeDosDecimales(1.25)).toBe(false)
    expect(tieneMasDeDosDecimales(0.1 + 0.2)).toBe(false)
    expect(tieneMasDeDosDecimales(1.255)).toBe(true)
  })
})

describe('pedidos: compartir', () => {
  it('arma el texto para WhatsApp o mail', () => {
    const texto = textoParaCopiar({ numero: 7, fecha: '2026-12-07', proveedor: 'Sportlink', lineas: [
      { tipoCespedId: 'p1', producto: 'Padelgrass', color: 'Verde', cantidadPedidaM2: 100.5, nota: 'para Sky Curt' },
      { tipoCespedId: 'p2', producto: 'Básico', color: null, cantidadPedidaM2: 20 },
      { tipoCespedId: 'p1', producto: 'Padelgrass', color: 'Negro', cantidadPedidaM2: 0, cantidadRecibidaM2: 5 },
    ] })
    expect(texto).toBe([
      'Pedido N° 7 – 07/12/2026 – Sportlink',
      '- Padelgrass Verde: 100,5 m² (para Sky Curt)',
      '- Básico: 20 m²',
      'Total: 120,5 m²',
    ].join('\n'))
  })
})

describe('pedidos: recepción', () => {
  const detalle = [
    { tipoCespedId: 'p1', producto: 'Padelgrass', color: 'Verde', cantidadPedidaM2: 100, nota: 'Sky' },
    { tipoCespedId: 'p1', producto: 'Padelgrass', color: 'Azul', cantidadPedidaM2: 50 },
    { tipoCespedId: 'p2', producto: 'Básico', color: null, cantidadPedidaM2: 30 },
  ]
  it('precarga lo pedido como recibido', () => {
    const lineas = precargarRecepcion(detalle)
    expect(lineas.map(x => [x.producto, x.color, x.pedidoM2, x.recibidoM2])).toEqual([
      ['Padelgrass', 'Verde', 100, 100], ['Padelgrass', 'Azul', 50, 50], ['Básico', null, 30, 30]])
    expect(calcularDiferencias(lineas).every(x => x.tipo === 'igual')).toBe(true)
    expect(resumenDiferencias(calcularDiferencias(lineas))).toEqual([])
  })
  it('calcula faltantes, sobrantes y productos no pedidos, sumando renglones repetidos', () => {
    const lineas = precargarRecepcion(detalle)
    lineas[0]!.recibidoM2 = 80
    lineas[1]!.recibidoM2 = 0
    lineas.push({ key: 9, tipoCespedId: 'p1', producto: 'Padelgrass', color: 'verde', pedidoM2: 0, recibidoM2: 30 })
    lineas.push({ key: 10, tipoCespedId: 'p1', producto: 'Padelgrass', color: 'Negro', pedidoM2: 0, recibidoM2: 12.5 })
    lineas[2]!.recibidoM2 = 25
    const diferencias = calcularDiferencias(lineas)
    expect(diferencias.map(x => [x.color, x.diferenciaM2, x.tipo])).toEqual([
      ['Verde', 10, 'sobrante'], ['Azul', -50, 'faltante'], [null, -5, 'faltante'], ['Negro', 12.5, 'sobrante']])
    expect(resumenDiferencias(diferencias)).toEqual([
      'Faltan 50 m² de Padelgrass Azul', 'Faltan 5 m² de Básico',
      'Sobran 10 m² de Padelgrass Verde', 'Sobran 12,5 m² de Padelgrass Negro (no estaba pedido)'])
    expect(cuerpoRecepcion(lineas)).toEqual([
      { tipoCespedId: 'p1', color: 'Verde', cantidadM2: 80 }, { tipoCespedId: 'p2', color: null, cantidadM2: 25 },
      { tipoCespedId: 'p1', color: 'verde', cantidadM2: 30 }, { tipoCespedId: 'p1', color: 'Negro', cantidadM2: 12.5 }])
  })
})
