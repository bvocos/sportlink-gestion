import { describe, expect, it } from 'vitest'
import {
  agruparColumnas, claseFila, columnasConDatos, equivalenteUsd, estadoVisible, etiquetaEstado, filtrarEnlaces, filtrarFormulas,
  formatCelda, formatDia, formatFecha, formatMoneda, formulaDeColumna, rangoPorDefecto, severidadEstado, tipoDeRubro, validarPartida,
  ETIQUETAS_RUBRO, RUBROS_CARGABLES, admiteComision, cotizacionCambio, monedaOpuesta, motivoNoUnir, textoComision, validarCambio, validarComision,
  efectoEnCaja, motivoNoRegistrarEnCaja, ofrecerRegistrarAhora, textoRegistrosFueraDeCaja, validarRegistroCaja,
  type ColumnaMeta, type FilaFlujo, type FormulaContable, type MonedaDia,
} from './contabilidad'
import { usaContabilidadActiva } from '@/sucursalConfig'

const columnas: ColumnaMeta[] = [
  { clave: 'Financiamiento', etiqueta: 'Financiamiento', grupo: 'Ingresos', formulaId: 'F-05', sentido: 'Ingreso', soloConProyectadas: false, soloReal: false },
  { clave: 'CobroVenta', etiqueta: 'Cobros de ventas', grupo: 'Ingresos', formulaId: 'F-18', sentido: 'Ingreso', soloConProyectadas: false, soloReal: false },
  { clave: 'GastoOperativo', etiqueta: 'Gastos operativos', grupo: 'Egresos', formulaId: 'F-05', sentido: 'Egreso', soloConProyectadas: false, soloReal: false },
  { clave: 'OtrosMovimientosCaja', etiqueta: 'Otros movimientos de Caja', grupo: 'Movimientos de Caja', formulaId: 'F-17', sentido: 'Mixto', soloConProyectadas: false, soloReal: true },
  { clave: 'saldoFinal', etiqueta: 'Saldo final', grupo: 'Saldos', formulaId: 'F-09', sentido: null, soloConProyectadas: false, soloReal: false },
]

const formulas: FormulaContable[] = [
  { id: 'F-05', nombre: 'Monto del día por rubro y moneda', explicacion: 'Suma por celda', expresion: 'Σ', fuentes: 'Partidas', ejemplo: '', equivalentePlanilla: 'Flujo diario', diferenciaConPlanilla: 'Gastos operativos!D en vez de H', deApoyo: false },
  { id: 'F-09', nombre: 'Saldo final', explicacion: 'Acumula', expresion: 'saldo anterior + neto', fuentes: 'Caja', ejemplo: '', equivalentePlanilla: 'Flujo diario', deApoyo: false },
]

function moneda(valores: Record<string, number>): MonedaDia {
  return {
    columnas: Object.fromEntries(Object.entries(valores).map(([k, v]) => [k, { importe: v, ids: [] }])),
    totalIngresosConfirmados: 0, totalEgresos: 0, netoDia: 0, saldoFinal: 0, saldoConProyectadas: 0, estado: 'Ok', estadoConProyectadas: 'Ok',
  }
}
const fila = (fecha: string, ars: Record<string, number>, usd: Record<string, number>): FilaFlujo =>
  ({ fecha, esHoy: false, esReal: false, tramo: 'Previsto', ars: moneda(ars), usd: moneda(usd) })

describe('formato argentino', () => {
  it('formatea cada moneda con su símbolo y signo', () => {
    expect(formatMoneda(340000, 'ARS')).toBe('$ 340.000,00')
    expect(formatMoneda(1087.4, 'USD')).toBe('US$ 1.087,40')
    expect(formatMoneda(-50, 'USD')).toBe('−US$ 50,00')
    expect(formatMoneda(null, 'ARS')).toBe('—')
    expect(formatCelda(0, 'ARS')).toBe('')
    expect(formatCelda(10, 'ARS')).toBe('$ 10,00')
  })
  it('formatea fechas y días', () => {
    expect(formatFecha('2026-12-15')).toBe('15/12/2026')
    expect(formatDia('2026-12-15')).toBe('mar 15/12')
    expect(formatFecha(null)).toBe('—')
  })
})

describe('estados y tramos', () => {
  it('etiqueta y color de cada estado', () => {
    expect(etiquetaEstado('SinCaja')).toBe('SIN CAJA')
    expect(etiquetaEstado('Minimo')).toBe('MÍNIMO')
    expect(etiquetaEstado('Ok')).toBe('OK')
    expect(severidadEstado('SinCaja')).toBe('danger')
    expect(severidadEstado('Minimo')).toBe('warn')
    expect(severidadEstado('Ok')).toBe('success')
  })
  it('clase de fila según el corte en hoy', () => {
    expect(claseFila({ tramo: 'Real' })).toBe('flujo-fila-real')
    expect(claseFila({ tramo: 'Hoy' })).toBe('flujo-fila-hoy')
    expect(claseFila({ tramo: 'Previsto' })).toBe('flujo-fila-previsto')
  })
})

describe('armado de columnas', () => {
  it('agrupa solo las columnas de rubro, en orden', () => {
    expect(agruparColumnas(columnas).map(g => [g.grupo, g.columnas.map(c => c.clave)])).toEqual([
      ['Ingresos', ['Financiamiento', 'CobroVenta']],
      ['Egresos', ['GastoOperativo']],
      ['Movimientos de Caja', ['OtrosMovimientosCaja']],
    ])
  })
  it('deja las columnas con algún importe en cualquier moneda', () => {
    const filas = [fila('2026-12-15', { GastoOperativo: 340000 }, {}), fila('2026-12-16', {}, { CobroVenta: 10 })]
    expect(columnasConDatos(columnas, filas).map(c => c.clave)).toEqual(['CobroVenta', 'GastoOperativo'])
  })
})

describe('fórmulas visibles', () => {
  it('cada columna encuentra su fórmula', () => {
    expect(formulaDeColumna(formulas, columnas, 'GastoOperativo')?.nombre).toBe('Monto del día por rubro y moneda')
    expect(formulaDeColumna(formulas, columnas, 'saldoFinal')?.id).toBe('F-09')
    expect(formulaDeColumna(formulas, columnas, 'inexistente')).toBeNull()
  })
  it('el buscador ignora tildes y mayúsculas y busca en la planilla', () => {
    expect(filtrarFormulas(formulas, 'SALDO').map(f => f.id)).toEqual(['F-09'])
    expect(filtrarFormulas(formulas, 'gastos operativos!d').map(f => f.id)).toEqual(['F-05'])
    expect(filtrarFormulas(formulas, '')).toHaveLength(2)
    expect(filtrarEnlaces([{ columna: 'CobroVenta', etiqueta: 'Cobros de ventas', tramo: 'Previsto', fuente: 'Cuotas', filtro: 'Con saldo', formulaId: 'F-18', equivalentePlanilla: 'Flujo diario' }], 'cuotas')).toHaveLength(1)
  })
})

describe('partidas', () => {
  it('valida el formulario', () => {
    const vacio = validarPartida({ rubro: null, fecha: '', concepto: ' ', moneda: 'ARS', importe: 0, cotizacion: -1, detalle: '', nota: '' })
    expect(Object.keys(vacio).sort()).toEqual(['concepto', 'cotizacion', 'fecha', 'importe', 'rubro'])
    expect(validarPartida({ rubro: 'Impuesto', fecha: '2026-12-15', concepto: 'IIBB', moneda: 'ARS', importe: 10, cotizacion: null, detalle: '', nota: '' })).toEqual({})
  })
  it('tipo, equivalente USD y estado visible', () => {
    expect(tipoDeRubro('VentaProyectada')).toBe('Ingreso')
    expect(tipoDeRubro('SalidaBancaria')).toBe('Egreso')
    expect(equivalenteUsd(340000, 'ARS', 1250)).toBe(272)
    expect(equivalenteUsd(340000, 'ARS', null)).toBeNull()
    expect(equivalenteUsd(10, 'USD', null)).toBe(10)
    expect(estadoVisible({ estado: 'Pendiente', vencida: true })).toBe('Vencida')
    expect(estadoVisible({ estado: 'Realizada' })).toBe('Realizada')
  })
  it('rango por defecto: primer día del mes hasta hoy + 180', () => {
    expect(rangoPorDefecto('2026-12-21')).toEqual({ desde: '2026-12-01', hasta: '2027-06-19' })
  })
})

describe('flag de la sucursal', () => {
  it('usa la sucursal activa, o la del usuario, y por defecto está apagado', () => {
    expect(usaContabilidadActiva({ usaContabilidad: true }, null)).toBe(true)
    expect(usaContabilidadActiva({}, { usaContabilidad: true })).toBe(false)
    expect(usaContabilidadActiva(null, { usaContabilidad: true })).toBe(true)
    expect(usaContabilidadActiva(null, null)).toBe(false)
  })
})

describe('Fase 3a: comisión de cobro (F-21)', () => {
  it('solo en cobros y ventas proyectadas, no negativa, con venta y sin superarla', () => {
    expect(admiteComision('CobroVenta')).toBe(true)
    expect(admiteComision('VentaProyectada')).toBe(true)
    expect(admiteComision('GastoOperativo')).toBe(false)
    expect(validarComision('CobroVenta', 6_100, 850)).toEqual({})
    expect(validarComision('CobroVenta', null, null)).toEqual({})
    expect(validarComision('GastoOperativo', 100, 10)).toHaveProperty('importeVenta')
    expect(validarComision('GastoOperativo', null, 10)).toHaveProperty('comision')
    expect(validarComision('CobroVenta', 100, -1)).toHaveProperty('comision')
    expect(validarComision('CobroVenta', -1, null)).toHaveProperty('importeVenta')
    expect(validarComision('CobroVenta', null, 5)).toHaveProperty('importeVenta')
    expect(validarComision('CobroVenta', 100, 101)).toHaveProperty('comision')
  })

  it('el formulario de partida incluye la validación de la comisión', () => {
    const base = { rubro: 'Impuesto' as const, fecha: '2026-12-15', concepto: 'IIBB', moneda: 'USD' as const, importe: 10, cotizacion: null, detalle: '', nota: '' }
    expect(validarPartida({ ...base, importeVenta: 100, comision: 10 })).toHaveProperty('importeVenta')
    expect(validarPartida({ ...base, rubro: 'CobroVenta', importeVenta: 6_100, comision: 850 })).toEqual({})
  })

  it('texto para la lista: venta, cobrado y comisión', () => {
    expect(textoComision({ importeVenta: 6_100, comision: 850, importe: 850, moneda: 'USD' })).toBe('venta US$ 6.100,00 · cobrado US$ 850,00 · comisión US$ 850,00')
    expect(textoComision({ importe: 850, moneda: 'USD' })).toBe('')
  })
})

describe('Fase 3a: cambio de moneda (F-22)', () => {
  it('es un rubro con etiqueta, sin tipo fijo, que no se carga como partida suelta', () => {
    expect(ETIQUETAS_RUBRO.CambioMoneda).toBe('Cambio de moneda')
    expect(tipoDeRubro('CambioMoneda')).toBeNull()
    expect(RUBROS_CARGABLES).not.toContain('CambioMoneda')
    expect(RUBROS_CARGABLES).toHaveLength(8)
  })

  it('cotización implícita en pesos por dólar, sea cual sea la moneda que sale', () => {
    expect(cotizacionCambio('USD', 14_000, 22_050_000)).toBe(1_575)
    expect(cotizacionCambio('ARS', 500_000, 333.33)).toBe(1_500.015)
    expect(cotizacionCambio('USD', null, 100)).toBeNull()
    expect(cotizacionCambio('USD', 100, 0)).toBeNull()
    expect(monedaOpuesta('USD')).toBe('ARS')
    expect(monedaOpuesta('ARS')).toBe('USD')
  })

  it('valida fecha, importes positivos con dos decimales y largos', () => {
    const ok = { fecha: '2026-12-30', concepto: '', nota: '', monedaSale: 'USD' as const, importeSale: 14_000, importeEntra: 22_050_000 }
    expect(validarCambio(ok)).toEqual({})
    const mal = validarCambio({ ...ok, fecha: '', importeSale: 0, importeEntra: 1.234, concepto: 'x'.repeat(201) })
    expect(Object.keys(mal).sort()).toEqual(['concepto', 'fecha', 'importeEntra', 'importeSale'])
  })

  it('unir: dos pendientes, monedas distintas y sentidos opuestos', () => {
    const p = (id: string, moneda: string, tipo: string, extra: object = {}) => ({ id, rubro: 'Financiamiento', tipo, moneda, estado: 'Pendiente', ...extra })
    expect(motivoNoUnir([p('a', 'ARS', 'Ingreso'), p('b', 'USD', 'Egreso')])).toBeNull()
    expect(motivoNoUnir([p('a', 'ARS', 'Ingreso')])).toMatch(/exactamente dos/)
    expect(motivoNoUnir([p('a', 'ARS', 'Ingreso'), p('a', 'USD', 'Egreso')])).toMatch(/distintas/)
    expect(motivoNoUnir([p('a', 'ARS', 'Ingreso'), p('b', 'ARS', 'Egreso')])).toMatch(/pesos y otra en dólares/)
    expect(motivoNoUnir([p('a', 'ARS', 'Ingreso'), p('b', 'USD', 'Ingreso')])).toMatch(/ingreso y la otra egreso/)
    expect(motivoNoUnir([p('a', 'ARS', 'Ingreso', { estado: 'Realizada' }), p('b', 'USD', 'Egreso')])).toMatch(/pendientes/)
    expect(motivoNoUnir([p('a', 'ARS', 'Ingreso', { movimientoCajaId: 'm' }), p('b', 'USD', 'Egreso')])).toMatch(/pendientes/)
    expect(motivoNoUnir([p('a', 'ARS', 'Ingreso', { rubro: 'CambioMoneda' }), p('b', 'USD', 'Egreso')])).toMatch(/ya es parte/)
  })
})

describe('registros fuera de Caja y Registrar en Caja (Fase 3b)', () => {
  it('el contador del flujo', () => {
    expect(textoRegistrosFueraDeCaja({ cantidad: 3, usd: 350, ars: 70_000 })).toBe('Registros fuera de Caja: 3 (USD 350,00 / ARS 70.000,00)')
    expect(textoRegistrosFueraDeCaja({ cantidad: 0, usd: 0, ars: 0 })).toBe('Registros fuera de Caja: 0 (USD 0,00 / ARS 0,00)')
  })

  it('se registran en Caja las pendientes y los registros; nunca cambios, anuladas ni conciliadas (como el backend)', () => {
    const p = (x: Partial<{ rubro: string; estado: string; movimientoCajaId: string | null; fueraDeCaja: boolean }>) =>
      ({ rubro: 'GastoOperativo', estado: 'Pendiente', movimientoCajaId: null, fueraDeCaja: false, ...x })
    expect(motivoNoRegistrarEnCaja(p({}))).toBeNull()
    expect(motivoNoRegistrarEnCaja(p({ estado: 'Realizada', fueraDeCaja: true }))).toBeNull()
    expect(motivoNoRegistrarEnCaja(p({ rubro: 'CambioMoneda' }))).toContain('Transferir')
    expect(motivoNoRegistrarEnCaja(p({ estado: 'Anulada' }))).toContain('anulada')
    expect(motivoNoRegistrarEnCaja(p({ estado: 'Realizada', movimientoCajaId: 'm' }))).toContain('conciliada')
    expect(motivoNoRegistrarEnCaja(p({ estado: 'Realizada' }))).toContain('pendientes')
  })

  it('después de guardar se ofrece solo para egresos pendientes con fecha de hoy o anterior', () => {
    const base = { rubro: 'GastoOperativo', estado: 'Pendiente', tipo: 'Egreso', fecha: '2026-12-15' }
    expect(ofrecerRegistrarAhora(base, '2026-12-15')).toBe(true)
    expect(ofrecerRegistrarAhora({ ...base, fecha: '2026-12-01' }, '2026-12-15')).toBe(true)
    expect(ofrecerRegistrarAhora({ ...base, fecha: '2026-12-16' }, '2026-12-15')).toBe(false)
    expect(ofrecerRegistrarAhora({ ...base, tipo: 'Ingreso', rubro: 'CobroVenta' }, '2026-12-15')).toBe(false)
  })

  it('valida caja, fecha real no futura y cotización en pesos', () => {
    expect(validarRegistroCaja({ cuentaCajaId: 'c', fecha: '2026-12-15', cotizacion: null }, '2026-12-15', 'USD')).toEqual({})
    const e = validarRegistroCaja({ cuentaCajaId: null, fecha: '2026-12-16', cotizacion: null }, '2026-12-15', 'ARS')
    expect(Object.keys(e).sort()).toEqual(['cotizacion', 'cuentaCajaId', 'fecha'])
    expect(validarRegistroCaja({ cuentaCajaId: 'c', fecha: '', cotizacion: 1_250 }, '2026-12-15', 'ARS')).toHaveProperty('fecha')
  })

  it('la confirmación dice qué pasa con el saldo de la caja', () => {
    expect(efectoEnCaja({ tipo: 'Egreso', importe: 450, moneda: 'USD' }, 'Efectivo dólares'))
      .toBe('Se retiran US$ 450,00 de Efectivo dólares: el saldo de esa caja baja US$ 450,00.')
    expect(efectoEnCaja({ tipo: 'Ingreso', importe: 1_250_000, moneda: 'ARS' }, 'Banco pesos'))
      .toBe('Se ingresan $ 1.250.000,00 en Banco pesos: el saldo de esa caja sube $ 1.250.000,00.')
  })
})
