import { describe, expect, it } from 'vitest'
import {
  abrirRecontactosDesdeQuery, atajosProximoContacto, etiquetaSeguimiento, fechaCorta, filtrarPorSeguimiento, hoyArgentina,
  moverEstado, payloadContacto, puedeDesactivar, sumarUnAnio, telefonoParaCopiar, textoAtraso, validarContacto,
  type BloqueSeguimiento, type EstadoSeguimiento,
} from './seguimientoPresupuestos'
import { usaSeguimientoPresupuestosActivo } from './sucursalConfig'

const estado = (id: string, tipo: EstadoSeguimiento['tipo'], activo = true): EstadoSeguimiento =>
  ({ id, nombre: id, tipo, orden: 1, activo, esDelSistema: true, usado: false })
const estados = [estado('abierto', 'Abierto'), estado('ganado', 'Ganado'), estado('perdido', 'Perdido'), estado('viejo', 'Abierto', false)]

const bloque = (extra: Partial<BloqueSeguimiento>): BloqueSeguimiento =>
  ({ estado: 'Sin contactar', tipo: null, ultimoContactoFecha: null, contactos: 0, pendienteMotivo: null, atrasado: false, ...extra })

describe('fechas', () => {
  it('hoy en Argentina es UTC−3', () => {
    expect(hoyArgentina(new Date('2026-12-08T02:59:00Z'))).toBe('2026-12-07')
    expect(hoyArgentina(new Date('2026-12-08T03:00:00Z'))).toBe('2026-12-08')
  })
  it('un año después respeta el 29 de febrero', () => {
    expect(sumarUnAnio('2026-12-07')).toBe('2027-12-07')
    expect(sumarUnAnio('2028-02-29')).toBe('2029-02-28')
  })
  it('formatea dd/mm/aaaa y arma atajos', () => {
    expect(fechaCorta('2026-03-05')).toBe('05/03/2026')
    expect(atajosProximoContacto('2026-12-30').map(x => x.fecha)).toEqual(['2027-01-01', '2027-01-06', '2027-01-14'])
  })
})

describe('validarContacto', () => {
  const hoy = '2026-12-07'
  it('exige un estado activo', () => {
    expect(validarContacto({ estadoId: null, nota: '', proximoContacto: null }, estados, hoy).estadoId).toBeTruthy()
    expect(validarContacto({ estadoId: 'viejo', nota: '', proximoContacto: null }, estados, hoy).estadoId).toBeTruthy()
    expect(validarContacto({ estadoId: 'abierto', nota: '', proximoContacto: null }, estados, hoy)).toEqual({})
  })
  it('nota de hasta 500 caracteres', () => {
    expect(validarContacto({ estadoId: 'abierto', nota: 'x'.repeat(500), proximoContacto: null }, estados, hoy)).toEqual({})
    expect(validarContacto({ estadoId: 'abierto', nota: 'x'.repeat(501), proximoContacto: null }, estados, hoy).nota).toBeTruthy()
  })
  it('próximo contacto: solo abierto, desde mañana y hasta un año', () => {
    const v = (estadoId: string, proximoContacto: string) => validarContacto({ estadoId, nota: '', proximoContacto }, estados, hoy).proximoContacto
    expect(v('abierto', '2026-12-07')).toBeTruthy()
    expect(v('abierto', '2026-12-08')).toBeUndefined()
    expect(v('abierto', '2027-12-07')).toBeUndefined()
    expect(v('abierto', '2027-12-08')).toBeTruthy()
    expect(v('ganado', '2026-12-10')).toBeTruthy()
  })
  it('el payload descarta el próximo contacto si el estado cierra y recorta la nota', () => {
    expect(payloadContacto({ estadoId: 'perdido', nota: '  ', proximoContacto: '2026-12-10' }, estados))
      .toEqual({ estadoId: 'perdido', nota: null, proximoContacto: null })
    expect(payloadContacto({ estadoId: 'abierto', nota: ' hola ', proximoContacto: '2026-12-10' }, estados))
      .toEqual({ estadoId: 'abierto', nota: 'hola', proximoContacto: '2026-12-10' })
  })
})

describe('listado', () => {
  const items = [
    { id: 'anterior', seguimiento: null },
    { id: 'nuevo', seguimiento: bloque({}) },
    { id: 'pendiente', seguimiento: bloque({ pendienteMotivo: '7' }) },
    { id: 'atrasado', seguimiento: bloque({ pendienteMotivo: '20', atrasado: true, estado: 'No contestó', tipo: 'Abierto', contactos: 1 }) },
    { id: 'ganado', seguimiento: bloque({ estado: 'Compró', tipo: 'Ganado', contactos: 1 }) },
    { id: 'perdido', seguimiento: bloque({ estado: 'No está interesado', tipo: 'Perdido', contactos: 2 }) },
  ]
  const ids = (f: Parameters<typeof filtrarPorSeguimiento>[1]) => filtrarPorSeguimiento(items, f).map(x => x.id)
  it('filtra por seguimiento', () => {
    expect(ids('todos')).toHaveLength(6)
    expect(ids('pendientes')).toEqual(['pendiente', 'atrasado'])
    expect(ids('atrasados')).toEqual(['atrasado'])
    expect(ids('sinContactar')).toEqual(['nuevo', 'pendiente'])
    expect(ids('abiertos')).toEqual(['atrasado'])
    expect(ids('ganados')).toEqual(['ganado'])
    expect(ids('perdidos')).toEqual(['perdido'])
  })
  it('etiqueta por estado y urgencia', () => {
    expect(etiquetaSeguimiento(null)).toBeNull()
    expect(etiquetaSeguimiento(items[1]!.seguimiento)?.severidad).toBe('info')
    expect(etiquetaSeguimiento(items[2]!.seguimiento)?.severidad).toBe('warn')
    expect(etiquetaSeguimiento(items[3]!.seguimiento)).toMatchObject({ texto: 'No contestó', severidad: 'danger' })
    expect(etiquetaSeguimiento(items[3]!.seguimiento)?.detalle).toContain('20 días')
    expect(etiquetaSeguimiento(items[4]!.seguimiento)?.severidad).toBe('success')
  })
  it('textos de atraso', () => {
    expect(textoAtraso(0)).toBe('Vence hoy')
    expect(textoAtraso(1)).toBe('1 día de atraso')
    expect(textoAtraso(5)).toBe('5 días de atraso')
  })
})

describe('estados', () => {
  it('no deja desactivar el último Ganado ni el último Perdido activos', () => {
    expect(puedeDesactivar(estados, estados[1]!)).toBe(false)
    expect(puedeDesactivar(estados, estados[2]!)).toBe(false)
    expect(puedeDesactivar(estados, estados[0]!)).toBe(true)
    expect(puedeDesactivar([...estados, estado('ganado2', 'Ganado')], estados[1]!)).toBe(true)
  })
  it('mueve un estado dentro de los límites', () => {
    expect(moverEstado(estados, 'ganado', -1)).toEqual(['ganado', 'abierto', 'perdido', 'viejo'])
    expect(moverEstado(estados, 'abierto', -1)).toEqual(['abierto', 'ganado', 'perdido', 'viejo'])
  })
})

describe('varios', () => {
  it('teléfono para copiar', () => {
    expect(telefonoParaCopiar('+54 (351) 555-1234')).toBe('+543515551234')
    expect(telefonoParaCopiar(null)).toBe('')
  })
  it('deep link ?recontactos=1', () => {
    expect(abrirRecontactosDesdeQuery({ recontactos: '1' })).toBe(true)
    expect(abrirRecontactosDesdeQuery({})).toBe(false)
  })
  it('la bandera sale de la sucursal activa o, sin ella, del usuario', () => {
    expect(usaSeguimientoPresupuestosActivo({ usaSeguimientoPresupuestos: true }, null)).toBe(true)
    expect(usaSeguimientoPresupuestosActivo({}, { usaSeguimientoPresupuestos: true })).toBe(false)
    expect(usaSeguimientoPresupuestosActivo(null, { usaSeguimientoPresupuestos: true })).toBe(true)
    expect(usaSeguimientoPresupuestosActivo(null, null)).toBe(false)
  })
})
