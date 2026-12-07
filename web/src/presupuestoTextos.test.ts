import { describe, expect, it } from 'vitest'
import { normalizePresupuestoTexto, presupuestoTextos, validatePresupuestoTextos } from './presupuestoTextos'

describe('textos del presupuesto por sucursal', () => {
  it('normaliza saltos de línea y espacios como el backend', () => {
    expect(normalizePresupuestoTexto('  Entrega\r\na   coordinar. ')).toBe('Entrega a coordinar.')
    expect(normalizePresupuestoTexto(null)).toBe('')
  })
  it('acepta textos vacíos o hasta el máximo y rechaza los más largos', () => {
    expect(validatePresupuestoTextos({})).toEqual({})
    const ok = Object.fromEntries(presupuestoTextos.map(t => [t.campo, 'x'.repeat(t.max)]))
    expect(validatePresupuestoTextos(ok)).toEqual({})
    const errors = validatePresupuestoTextos({ presupuestoTextoEntrega: 'x'.repeat(201), presupuestoTextoValidez: 'x'.repeat(101) })
    expect(errors.presupuestoTextoEntrega).toBe('El texto de entrega admite hasta 200 caracteres.')
    expect(errors.presupuestoTextoValidez).toBe('El texto de validez admite hasta 100 caracteres.')
    expect(errors.presupuestoTextoFinanciacion).toBeUndefined()
  })
  it('cuenta el texto ya normalizado (saltos de línea no suman de más)', () => {
    expect(validatePresupuestoTextos({ presupuestoTextoValidez: 'x'.repeat(100) + '\n\n   ' })).toEqual({})
  })
})
