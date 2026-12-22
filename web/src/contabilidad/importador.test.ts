import { describe, expect, it } from 'vitest'
import {
  cambiosAlImportar, contarLista, filtrarFilas, hojasConDiferencia, importadorVisible, mensajeConfirmacion, severidadDestino,
  parUnible, validarArchivo, variacion, type FilaReporte, type HojaReporte, type ReporteImportacion,
} from './importador'

function fila(parcial: Partial<FilaReporte>): FilaReporte {
  return {
    hoja: 'Gastos operativos', fila: 4, clave: 'planilla:Gastos operativos:4', destino: 'NuevaPendiente', rubro: 'GastoOperativo',
    moneda: 'ARS', importe: 100, fecha: '2026-12-10', concepto: 'Pago', detalle: null, estadoPlanilla: 'Pendiente', motivo: null,
    revisar: false, partidaId: null, movimientoCajaId: null, ventaId: null, cuotaId: null, cuotaNumero: null, clienteId: null,
    ...parcial,
  }
}

const filas = [
  fila({}),
  fila({ fila: 5, destino: 'SinMovimiento', concepto: 'Flete', motivo: 'No hay movimiento de Caja' }),
  fila({ fila: 6, destino: 'Ambigua', concepto: 'Cuota cta cte' }),
  fila({ hoja: 'Deudores', fila: 4, destino: 'NuevaPendiente', rubro: 'CobroVenta', concepto: 'ANDRÉS PÉREZ', revisar: true }),
  fila({ hoja: 'Deudores', fila: 5, destino: 'CubiertaPorCuota', rubro: 'CobroVenta', concepto: 'ANDRÉS PÉREZ', cuotaNumero: 2 }),
  fila({ hoja: 'Deudores', fila: 6, destino: 'Protegida', rubro: 'CobroVenta', concepto: 'Otro' }),
]

describe('filtros del reporte', () => {
  it('filtra por hoja, destino, lista y texto (sin tildes)', () => {
    expect(filtrarFilas(filas, { hoja: 'Deudores' })).toHaveLength(3)
    expect(filtrarFilas(filas, { destino: 'NuevaPendiente' })).toHaveLength(2)
    expect(filtrarFilas(filas, { lista: 'sinMovimiento' }).map(f => f.fila)).toEqual([5])
    expect(filtrarFilas(filas, { lista: 'ambiguas' }).map(f => f.fila)).toEqual([6])
    expect(filtrarFilas(filas, { lista: 'revisar' }).map(f => f.hoja)).toEqual(['Deudores'])
    expect(filtrarFilas(filas, { lista: 'protegidas' })).toHaveLength(1)
    expect(filtrarFilas(filas, { texto: 'andres perez' })).toHaveLength(2)
    expect(filtrarFilas(filas, { texto: 'caja' }).map(f => f.fila)).toEqual([5])
    expect(filtrarFilas(filas, { hoja: 'Deudores', destino: 'NuevaPendiente', texto: 'pérez' })).toHaveLength(1)
    expect(filtrarFilas(filas, {})).toHaveLength(filas.length)
  })

  it('cuenta las listas para decidir', () => {
    expect(contarLista(filas, 'sinMovimiento')).toBe(1)
    expect(contarLista(filas, 'revisar')).toBe(1)
  })
})

describe('confirmación', () => {
  const reporte = (resumen: Record<string, number>) => ({ resumen }) as unknown as ReporteImportacion

  it('repite los números del análisis', () => {
    const r = reporte({ NuevaPendiente: 3, Conciliada: 1, Anulada: 0, Actualizada: 2, SinMovimiento: 4, Ambigua: 1, Omitida: 0 })
    expect(cambiosAlImportar(r)).toEqual({ nuevasPendientes: 3, conciliadas: 1, anuladas: 0, actualizadas: 2, fueraDeCaja: 0, total: 6 })
    const m = mensajeConfirmacion(r)
    expect(m).toContain('6 partidas')
    expect(m).toContain('3 pendientes nuevas')
    expect(m).toContain('1 conciliada con Caja')
    expect(m).toContain('2 actualizadas')
    expect(m).not.toContain('anulada')
    expect(m).toContain('5 filas')
    expect(m).toContain('Todo o nada')
  })

  it('avisa cuando no cambia nada', () => {
    expect(mensajeConfirmacion(reporte({ YaImportada: 10 }))).toContain('no cambia nada')
  })
})

describe('totales y efecto', () => {
  it('lista solo las hojas importables con diferencia', () => {
    const h = (nombre: string, importable: boolean, dArs: number, dUsd: number): HojaReporte => ({
      nombre, importable, motivos: [], filasLeidas: 1, filasVacias: 0, conteos: {},
      ars: importable ? { calculado: 0, planilla: 0, diferencia: dArs } : null,
      usd: importable ? { calculado: 0, planilla: 0, diferencia: dUsd } : null,
    })
    expect(hojasConDiferencia([h('A', true, 0, 0), h('B', true, 0, 20_842), h('C', false, 0, 0), h('D', true, -1, 0)]).map(x => x.nombre)).toEqual(['B', 'D'])
  })

  it('variación del saldo', () => {
    expect(variacion(-680_000, -775_000)).toBe(-95_000)
    expect(variacion(null, 1)).toBeNull()
  })

  it('severidad por destino', () => {
    expect(severidadDestino('Omitida')).toBe('danger')
    expect(severidadDestino('SinMovimiento')).toBe('warn')
    expect(severidadDestino('Conciliada')).toBe('success')
    expect(severidadDestino('YaImportada')).toBe('secondary')
  })
})

describe('acceso y archivo', () => {
  it('la entrada pide interruptor, flag y permiso', () => {
    expect(importadorVisible({ habilitado: true, usaContabilidad: true, puedeImportar: true })).toBe(true)
    expect(importadorVisible({ habilitado: undefined, usaContabilidad: true, puedeImportar: true })).toBe(false)
    expect(importadorVisible({ habilitado: true, usaContabilidad: false, puedeImportar: true })).toBe(false)
    expect(importadorVisible({ habilitado: true, usaContabilidad: true, puedeImportar: false })).toBe(false)
  })

  it('valida tipo y tamaño antes de subir', () => {
    expect(validarArchivo(null)).toBeTruthy()
    expect(validarArchivo({ name: 'planilla.XLSX', size: 1_000 })).toBeNull()
    expect(validarArchivo({ name: 'planilla.csv', size: 1_000 })).toContain('.xlsx')
    expect(validarArchivo({ name: 'planilla.xlsx', size: 0 })).toContain('vacío')
    expect(validarArchivo({ name: 'planilla.xlsx', size: 11 * 1024 * 1024 })).toContain('10 MB')
  })
})

describe('importe de entrada informativo', () => {
  it('el filtro de texto encuentra la diferencia entre venta y cobrado', () => {
    const conDiferencia = fila({ fila: 9, hoja: 'Ventas confirmadas', importe: 11_512, importeEntrada: 27_104, observacion: 'venta USD 27.104, cobrado USD 11.512' })
    expect(filtrarFilas([...filas, conDiferencia], { texto: 'cobrado usd 11.512' }).map(f => f.fila)).toEqual([9])
    expect(filtrarFilas(filas, { texto: 'cobrado' })).toHaveLength(0)
  })
})

describe('pares de cambio (Fase 3a)', () => {
  it('se pueden unir solo si las dos partidas ya existen', () => {
    const par = { fecha: '2026-12-10', filaFinanciamiento: 4, filaSalidaBancaria: 7, ars: 22_050_000, usd: 14_000, cotizacion: 1_575 }
    expect(parUnible(par)).toBe(false)
    expect(parUnible({ ...par, partidaFinanciamientoId: 'a', partidaSalidaId: null })).toBe(false)
    expect(parUnible({ ...par, partidaFinanciamientoId: 'a', partidaSalidaId: 'b' })).toBe(true)
  })
})

describe('registros fuera de Caja (Fase 3b)', () => {
  const reporte = (resumen: Record<string, number>) => ({ resumen }) as unknown as ReporteImportacion

  it('cuentan como lo que se escribe y se nombran en la confirmación', () => {
    const r = reporte({ NuevaPendiente: 1, FueraDeCaja: 2, Ambigua: 1 })
    expect(cambiosAlImportar(r)).toMatchObject({ fueraDeCaja: 2, total: 3 })
    const m = mensajeConfirmacion(r)
    expect(m).toContain('2 registros fuera de Caja (no suman al flujo)')
    expect(m).toContain('3 partidas')
    expect(m).toContain('1 fila')
  })

  it('tienen su lista para revisar', () => {
    const filas = [fila({ destino: 'FueraDeCaja' }), fila({ destino: 'SinMovimiento' })]
    expect(contarLista(filas, 'fueraDeCaja')).toBe(1)
    expect(filtrarFilas(filas, { lista: 'fueraDeCaja' }).map(f => f.destino)).toEqual(['FueraDeCaja'])
  })
})
