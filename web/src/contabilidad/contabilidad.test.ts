import { describe, expect, it } from 'vitest'
import {
  agruparColumnas, claseFila, columnasConDatos, equivalenteUsd, estadoVisible, etiquetaEstado, filtrarEnlaces, filtrarFormulas,
  formatCelda, formatDia, formatFecha, formatMoneda, formulaDeColumna, rangoPorDefecto, severidadEstado, tipoDeRubro, validarPartida,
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
