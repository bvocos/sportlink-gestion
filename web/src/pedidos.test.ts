import { describe, expect, it } from 'vitest'
import {
  calcularDiferencias, cuerpoRecepcion, hayCantidadRecibida, hayVariantesRepetidas, precargarRecepcion, productosPedibles, resumenDiferencias,
  resumenPorVariante, stockVariante, subtotalesPorProducto, textoParaCopiar, tieneMasDeDosDecimales, totalM2, type StockDeposito,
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
  it('resume por producto+color sin distinguir mayúsculas, en orden de aparición', () => {
    const lineas = [
      { tipoCespedId: 'p1', producto: 'Padelgrass', color: 'Verde', cantidadM2: 100 },
      { tipoCespedId: 'p2', producto: 'Básico', color: null, cantidadM2: 20 },
      { tipoCespedId: 'p1', producto: 'Padelgrass', color: 'VERDE', cantidadM2: 50.5 },
      { tipoCespedId: '', producto: '', color: null, cantidadM2: 9 },
      { tipoCespedId: 'p1', producto: 'Padelgrass', color: 'Azul', cantidadM2: null },
    ]
    expect(resumenPorVariante(lineas)).toEqual([
      { tipoCespedId: 'p1', producto: 'Padelgrass', color: 'Verde', totalM2: 150.5, lineas: 2 },
      { tipoCespedId: 'p2', producto: 'Básico', color: null, totalM2: 20, lineas: 1 },
      { tipoCespedId: 'p1', producto: 'Padelgrass', color: 'Azul', totalM2: 0, lineas: 1 },
    ])
    expect(hayVariantesRepetidas(lineas)).toBe(true)
    expect(hayVariantesRepetidas(lineas.slice(0, 2))).toBe(false)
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
  it('arma el texto para WhatsApp o mail (sin repetidos: sin resumen)', () => {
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
  it('con variantes repetidas agrega el resumen por producto y color antes del total', () => {
    const texto = textoParaCopiar({ numero: 8, fecha: '2026-12-07', proveedor: 'Sportlink', lineas: [
      { tipoCespedId: 'p1', producto: 'Pasto Sky Curt', color: 'Verde', cantidadPedidaM2: 100, nota: 'para Sky Curt' },
      { tipoCespedId: 'p2', producto: 'Básico', color: null, cantidadPedidaM2: 20 },
      { tipoCespedId: 'p1', producto: 'Pasto Sky Curt', color: 'Verde', cantidadPedidaM2: 50, nota: 'para Pérez' },
    ] })
    expect(texto).toBe([
      'Pedido N° 8 – 07/12/2026 – Sportlink',
      '- Pasto Sky Curt Verde: 100 m² (para Sky Curt)',
      '- Básico: 20 m²',
      '- Pasto Sky Curt Verde: 50 m² (para Pérez)',
      'Resumen:',
      '- Pasto Sky Curt Verde: 150 m²',
      '- Básico: 20 m²',
      'Total: 170 m²',
    ].join('\n'))
  })
})

describe('pedidos: recepción', () => {
  const detalle = [
    { id: 'l1', tipoCespedId: 'p1', producto: 'Padelgrass', color: 'Verde', cantidadPedidaM2: 100, nota: 'para Sky Curt' },
    { id: 'l2', tipoCespedId: 'p1', producto: 'Padelgrass', color: 'Verde', cantidadPedidaM2: 50, nota: 'para Pérez' },
    { id: 'l3', tipoCespedId: 'p2', producto: 'Básico', color: null, cantidadPedidaM2: 30 },
    { id: 'l4', tipoCespedId: 'p1', producto: 'Padelgrass', color: 'Negro', cantidadPedidaM2: 0, cantidadRecibidaM2: 5 },
  ]
  it('precarga una fila por línea pedida, con su id y su nota', () => {
    const lineas = precargarRecepcion(detalle)
    expect(lineas.map(x => [x.lineaId, x.color, x.nota, x.pedidoM2, x.recibidoM2])).toEqual([
      ['l1', 'Verde', 'para Sky Curt', 100, 100], ['l2', 'Verde', 'para Pérez', 50, 50], ['l3', null, null, 30, 30]])
    expect(calcularDiferencias(lineas).every(x => x.tipo === 'igual')).toBe(true)
    expect(resumenDiferencias(calcularDiferencias(lineas))).toEqual([])
  })
  it('calcula las diferencias por línea aunque se repita la variante, con la nota en el resumen', () => {
    const lineas = precargarRecepcion(detalle)
    lineas[0]!.recibidoM2 = 80
    lineas[2]!.recibidoM2 = 0
    lineas.push({ key: 9, lineaId: null, tipoCespedId: 'p1', producto: 'Padelgrass', color: 'Verde', pedidoM2: 0, recibidoM2: 7 })
    lineas.push({ key: 10, lineaId: null, tipoCespedId: 'p1', producto: 'Padelgrass', color: 'Azul', pedidoM2: 0, recibidoM2: 12.5 })
    const diferencias = calcularDiferencias(lineas)
    expect(diferencias.map(x => [x.lineaId, x.diferenciaM2, x.tipo])).toEqual([
      ['l1', -20, 'faltante'], ['l2', 0, 'igual'], ['l3', -30, 'faltante'], [null, 7, 'sobrante'], [null, 12.5, 'sobrante']])
    expect(resumenDiferencias(diferencias)).toEqual([
      'Faltan 20 m² de Padelgrass Verde (para Sky Curt)', 'Faltan 30 m² de Básico',
      'Sobran 7 m² de Padelgrass Verde (no estaba pedido)', 'Sobran 12,5 m² de Padelgrass Azul (no estaba pedido)'])
  })
  it('distingue en el resumen dos faltantes de la misma variante por su nota', () => {
    const lineas = precargarRecepcion(detalle)
    lineas[0]!.recibidoM2 = 90; lineas[1]!.recibidoM2 = 40
    expect(resumenDiferencias(calcularDiferencias(lineas))).toEqual([
      'Faltan 10 m² de Padelgrass Verde (para Sky Curt)', 'Faltan 10 m² de Padelgrass Verde (para Pérez)'])
  })
  it('arma el cuerpo con pedidoLineaId: líneas del pedido siempre, agregadas solo con cantidad', () => {
    const lineas = precargarRecepcion(detalle)
    lineas[1]!.recibidoM2 = 0
    lineas.push({ key: 9, lineaId: null, tipoCespedId: 'p1', producto: 'Padelgrass', color: 'Verde', pedidoM2: 0, recibidoM2: 7 })
    lineas.push({ key: 10, lineaId: null, tipoCespedId: 'p2', producto: 'Básico', color: '', pedidoM2: 0, recibidoM2: 0 })
    expect(cuerpoRecepcion(lineas)).toEqual([
      { pedidoLineaId: 'l1', tipoCespedId: 'p1', color: 'Verde', cantidadM2: 100 },
      { pedidoLineaId: 'l2', tipoCespedId: 'p1', color: 'Verde', cantidadM2: 0 },
      { pedidoLineaId: 'l3', tipoCespedId: 'p2', color: null, cantidadM2: 30 },
      { pedidoLineaId: null, tipoCespedId: 'p1', color: 'Verde', cantidadM2: 7 }])
    expect(hayCantidadRecibida(lineas)).toBe(true)
    expect(hayCantidadRecibida(lineas.map(x => ({ ...x, recibidoM2: 0 })))).toBe(false)
  })
})
