import { beforeEach, describe, expect, it, vi } from 'vitest'

const mocks = vi.hoisted(() => ({ get: vi.fn() }))
vi.mock('@/shared/api/httpClient', () => ({ http: { get: mocks.get } }))

describe('cargarCatalogo', () => {
  beforeEach(() => {
    vi.resetModules()
    mocks.get.mockReset()
  })

  it('pide el catálogo una sola vez y lo reutiliza', async () => {
    mocks.get.mockResolvedValue({ data: { formulas: [{ id: 'F-01' }], enlaces: [], columnas: [], indicadores: [], rubros: [] } })
    const { cargarCatalogo } = await import('./api')
    const [a, b] = await Promise.all([cargarCatalogo(), cargarCatalogo()])
    expect(a).toBe(b)
    expect(await cargarCatalogo()).toBe(a)
    expect(mocks.get).toHaveBeenCalledTimes(1)
    expect(mocks.get).toHaveBeenCalledWith('/contabilidad/formulas')
  })

  it('si falla, el próximo intento vuelve a pedirlo', async () => {
    mocks.get.mockRejectedValueOnce(new Error('sin red'))
      .mockResolvedValueOnce({ data: { formulas: [], enlaces: [], columnas: [], indicadores: [], rubros: [] } })
    const { cargarCatalogo } = await import('./api')
    await expect(cargarCatalogo()).rejects.toThrow('sin red')
    await expect(cargarCatalogo()).resolves.toMatchObject({ formulas: [] })
    expect(mocks.get).toHaveBeenCalledTimes(2)
  })
})
