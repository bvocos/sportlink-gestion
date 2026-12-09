import { describe, expect, it } from 'vitest'
import {
  aPayload, aplicarPerfil, cambiarAccion, cambiarModulo, clavesVisibles, copiarDeUsuario, desdeGuardado, marcarTodo,
  resumenAccesos, textoModulos, type AccionCatalogo, type CatalogoPermisos,
} from './permisosUsuarios'

const accion = (modulo: string, clave: string, extra: Partial<AccionCatalogo> = {}): AccionCatalogo => ({
  clave, etiqueta: clave === 'ver' ? 'Acceso al módulo' : clave, descripcion: '', heredaDe: null, sensible: false, requiereFlagSucursal: null,
  requiere: clave === 'ver' ? [] : [`${modulo}.ver`], ...extra,
})

const catalogo: CatalogoPermisos = {
  grupos: ['Comercial', 'Finanzas'],
  modulos: [
    { clave: 'ventas', etiqueta: 'Ventas', descripcion: '', grupo: 'Comercial', orden: 20, requiereFlagSucursal: null,
      acciones: [accion('ventas', 'ver'), accion('ventas', 'crear'), accion('ventas', 'cancelar', { sensible: true, heredaDe: 'ventas.editar' }),
        accion('ventas', 'verMontos', { sensible: true })] },
    { clave: 'stock', etiqueta: 'Stock', descripcion: '', grupo: 'Comercial', orden: 30, requiereFlagSucursal: null,
      acciones: [accion('stock', 'ver'), accion('stock', 'crear')] },
    { clave: 'pedidos', etiqueta: 'Pedidos', descripcion: '', grupo: 'Comercial', orden: 50, requiereFlagSucursal: 'usaPedidos',
      acciones: [accion('pedidos', 'ver'), accion('pedidos', 'crear', { requiere: ['pedidos.ver', 'stock.ver'] })] },
    { clave: 'cuotas', etiqueta: 'Cuotas', descripcion: '', grupo: 'Comercial', orden: 90, requiereFlagSucursal: null,
      acciones: [accion('cuotas', 'ver'), accion('cuotas', 'registrarPago', { requiere: ['cuotas.ver', 'ventas.ver'] })] },
    { clave: 'caja', etiqueta: 'Caja', descripcion: '', grupo: 'Finanzas', orden: 110, requiereFlagSucursal: null,
      acciones: [accion('caja', 'ver'), accion('caja', 'transferir', { requiereFlagSucursal: 'usaCuentasCaja' })] },
  ],
  perfiles: [{ clave: 'vendedor', nombre: 'Vendedor', descripcion: '', permisos: ['ventas.ver', 'ventas.crear', 'stock.ver', 'pedidos.ver'] }],
}

const BA = { usaPedidos: true, usaCuentasCaja: false, usaImportaciones: false }
const SF = { usaPedidos: false, usaCuentasCaja: false, usaImportaciones: true }

describe('desdeGuardado', () => {
  it('lee el formato guardado y marca como nuevas las claves que no estaban', () => {
    const { valores, nuevas } = desdeGuardado(catalogo, {
      ventas: { ver: true, crear: true }, 'ventas.verMontos': true, stock: { ver: false, crear: true }, extra: { x: true },
    })
    expect(valores['ventas.ver']).toBe(true)
    expect(valores['ventas.verMontos']).toBe(true)
    expect(valores['stock.crear']).toBe(true)
    expect(valores['ventas.cancelar']).toBe(false)
    expect(nuevas).toContain('ventas.cancelar')
    expect(nuevas).toContain('pedidos.ver')
    expect(nuevas).not.toContain('ventas.crear')
    expect(nuevas).not.toContain('stock.ver')
    expect(Object.keys(valores)).not.toContain('extra.x')
  })

  it('un false guardado no es nuevo y un valor inválido sí', () => {
    const { nuevas, valores } = desdeGuardado(catalogo, { caja: { ver: false, transferir: 'si' } })
    expect(nuevas).not.toContain('caja.ver')
    expect(nuevas).toContain('caja.transferir')
    expect(valores['caja.transferir']).toBe(false)
  })

  it('sin permisos guardados no inventa claves nuevas', () => {
    expect(desdeGuardado(catalogo, null).nuevas).toEqual([])
  })
})

describe('aPayload', () => {
  it('envía todas las claves del catálogo, verMontos como clave plana y nada más', () => {
    const { valores } = desdeGuardado(catalogo, { ventas: { ver: true }, 'ventas.verMontos': true, otro: { ver: true } })
    const payload = aPayload(catalogo, valores)
    expect(payload).toEqual({
      ventas: { ver: true, crear: false, cancelar: false }, 'ventas.verMontos': true,
      stock: { ver: false, crear: false }, pedidos: { ver: false, crear: false },
      cuotas: { ver: false, registrarPago: false }, caja: { ver: false, transferir: false },
    })
  })

  it('las claves ocultas por la sucursal conservan su valor', () => {
    const { valores } = desdeGuardado(catalogo, { pedidos: { ver: true, crear: true }, stock: { ver: true } })
    const resultado = marcarTodo(catalogo, valores, false, SF)
    expect(aPayload(catalogo, resultado).pedidos).toEqual({ ver: true, crear: true })
    expect(aPayload(catalogo, resultado).stock).toEqual({ ver: false, crear: false })
  })
})

describe('visibilidad por sucursal', () => {
  it('oculta módulos y acciones según las banderas; sin sucursal muestra todo', () => {
    expect(clavesVisibles(catalogo, SF)).not.toContain('pedidos.ver')
    expect(clavesVisibles(catalogo, BA)).toContain('pedidos.crear')
    expect(clavesVisibles(catalogo, BA)).not.toContain('caja.transferir')
    expect(clavesVisibles(catalogo, { ...BA, usaCuentasCaja: true })).toContain('caja.transferir')
    expect(clavesVisibles(catalogo, null)).toHaveLength(12)
  })
})

describe('caja.ingresarBanco', () => {
  // Como lo manda el backend: requiere caja.crear y solo aplica con varias cajas.
  const conBanco: CatalogoPermisos = {
    grupos: ['Finanzas'],
    modulos: [{ clave: 'caja', etiqueta: 'Caja', descripcion: '', grupo: 'Finanzas', orden: 110, requiereFlagSucursal: null,
      acciones: [accion('caja', 'ver'), accion('caja', 'crear'),
        accion('caja', 'ingresarBanco', { requiere: ['caja.ver', 'caja.crear'], heredaDe: 'caja.crear', requiereFlagSucursal: 'usaCuentasCaja' })] }],
    perfiles: [],
  }

  it('se ve solo en sucursales con varias cajas', () => {
    expect(clavesVisibles(conBanco, BA)).not.toContain('caja.ingresarBanco')
    expect(clavesVisibles(conBanco, { ...BA, usaCuentasCaja: true })).toContain('caja.ingresarBanco')
  })

  it('activarlo activa caja.crear; quitar caja.crear lo quita', () => {
    const flags = { ...BA, usaCuentasCaja: true }
    const on = cambiarAccion(conBanco, desdeGuardado(conBanco, {}).valores, 'caja.ingresarBanco', true, flags)
    expect(on.valores['caja.crear']).toBe(true)
    expect(on.valores['caja.ver']).toBe(true)
    const off = cambiarAccion(conBanco, on.valores, 'caja.crear', false, flags)
    expect(off.valores['caja.ingresarBanco']).toBe(false)
  })
})

describe('dependencias', () => {
  it('activar una acción activa en cascada lo que requiere, con aviso', () => {
    const { valores } = desdeGuardado(catalogo, {})
    const r = cambiarAccion(catalogo, valores, 'pedidos.crear', true, BA)
    expect(r.valores['pedidos.ver']).toBe(true)
    expect(r.valores['stock.ver']).toBe(true)
    expect(r.avisos).toHaveLength(2)
    expect(r.avisos[0]).toContain('Pedidos → Acceso al módulo')
  })

  it('quitar una acción quita lo que depende de ella, solo si está visible', () => {
    const { valores } = desdeGuardado(catalogo, {
      stock: { ver: true }, pedidos: { ver: true, crear: true }, ventas: { ver: true }, cuotas: { ver: true, registrarPago: true },
    })
    const enBA = cambiarAccion(catalogo, valores, 'stock.ver', false, BA)
    expect(enBA.valores['pedidos.crear']).toBe(false)
    expect(enBA.avisos.some(x => x.includes('Pedidos → crear'))).toBe(true)

    const enSF = cambiarAccion(catalogo, valores, 'stock.ver', false, SF)
    expect(enSF.valores['pedidos.crear']).toBe(true)
    expect(enSF.avisos).toEqual([])

    const sinVentas = cambiarAccion(catalogo, valores, 'ventas.ver', false, BA)
    expect(sinVentas.valores['cuotas.registrarPago']).toBe(false)
    expect(sinVentas.valores['cuotas.ver']).toBe(true)
  })

  it('quitar el acceso al módulo quita todas sus acciones y avisa solo por otros módulos', () => {
    const { valores } = desdeGuardado(catalogo, {
      ventas: { ver: true, crear: true, cancelar: true }, 'ventas.verMontos': true, cuotas: { ver: true, registrarPago: true },
    })
    const r = cambiarModulo(catalogo, valores, 'ventas', false, BA)
    expect(['ventas.ver', 'ventas.crear', 'ventas.cancelar', 'ventas.verMontos'].every(k => r.valores[k] === false)).toBe(true)
    expect(r.valores['cuotas.registrarPago']).toBe(false)
    expect(r.avisos).toHaveLength(1)
    expect(r.avisos[0]).toContain('Cuotas → registrarPago')
  })

  it('dar acceso al módulo solo activa "ver"', () => {
    const r = cambiarModulo(catalogo, desdeGuardado(catalogo, {}).valores, 'ventas', true, BA)
    expect(r.valores['ventas.ver']).toBe(true)
    expect(r.valores['ventas.crear']).toBe(false)
  })
})

describe('acciones masivas', () => {
  it('marcar todo en un módulo marca solo ese módulo y sus requisitos', () => {
    const r = marcarTodo(catalogo, desdeGuardado(catalogo, {}).valores, true, BA, 'pedidos')
    expect(r['pedidos.crear']).toBe(true)
    expect(r['stock.ver']).toBe(true)
    expect(r['ventas.ver']).toBe(false)
  })

  it('aplicar un perfil reemplaza lo visible y no toca lo oculto', () => {
    const { valores } = desdeGuardado(catalogo, { caja: { ver: true, transferir: true }, pedidos: { ver: false } })
    const r = aplicarPerfil(catalogo, valores, catalogo.perfiles[0]!, SF)
    expect(r['ventas.crear']).toBe(true)
    expect(r['caja.ver']).toBe(false)
    expect(r['caja.transferir']).toBe(true) // oculta (sin cuentas de caja): conserva
    expect(r['pedidos.ver']).toBe(false) // oculta en San Francisco: conserva
  })

  it('copiar de otro usuario copia lo visible', () => {
    const { valores } = desdeGuardado(catalogo, { ventas: { ver: true, crear: true } })
    const r = copiarDeUsuario(catalogo, valores, { stock: { ver: true }, pedidos: { ver: true } }, SF)
    expect(r['ventas.crear']).toBe(false)
    expect(r['stock.ver']).toBe(true)
    expect(r['pedidos.ver']).toBe(false)
  })
})

describe('resumen del listado', () => {
  it('muestra módulos visibles, sensibles y permisos nuevos sin revisar', () => {
    const guardado = { ventas: { ver: true, crear: true, cancelar: true }, 'ventas.verMontos': true, stock: { ver: true, crear: false },
      pedidos: { ver: true, crear: false }, cuotas: { ver: false, registrarPago: false }, caja: { ver: false } }
    expect(resumenAccesos(catalogo, guardado, SF)).toEqual({ modulos: ['Ventas', 'Stock'], sensibles: 2, nuevasSinRevisar: 0 })
    expect(resumenAccesos(catalogo, guardado, { ...SF, usaCuentasCaja: true }).nuevasSinRevisar).toBe(1)
  })

  it('arma un texto corto con los módulos', () => {
    expect(textoModulos([])).toBe('Sin accesos')
    expect(textoModulos(['Ventas', 'Stock'])).toBe('Ventas, Stock')
    expect(textoModulos(['A', 'B', 'C', 'D', 'E'])).toBe('A, B, C y 2 más')
  })
})
