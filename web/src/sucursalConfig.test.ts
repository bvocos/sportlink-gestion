import { describe, expect, it } from 'vitest'
import { requiereVariante, usaImportacionesActivas } from './sucursalConfig'

describe('configuración operativa por sucursal', () => {
  it('prioriza la sucursal activa del administrador', () => {
    expect(usaImportacionesActivas({ usaImportaciones: false }, { usaImportaciones: true })).toBe(false)
  })

  it('usa la sucursal asignada del usuario y conserva compatibilidad por defecto', () => {
    expect(usaImportacionesActivas(null, { usaImportaciones: false })).toBe(false)
    expect(usaImportacionesActivas(null, null)).toBe(true)
  })

  it('exige variante sólo en una sucursal sin importaciones y con colores', () => {
    expect(requiereVariante(['Azul', 'Verde'], false)).toBe(true)
    expect(requiereVariante([], false)).toBe(false)
    expect(requiereVariante(['Azul'], true)).toBe(false)
  })
})
