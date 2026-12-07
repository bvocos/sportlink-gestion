import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const mocks = vi.hoisted(() => ({ get: vi.fn(), post: vi.fn(), onForbidden: vi.fn() }))

vi.mock('@/shared/api/httpClient', () => ({
  http: { get: mocks.get, post: mocks.post },
  onForbidden: mocks.onForbidden,
}))

import { auth, REFRESH_INTERVAL_MS, REFRESH_MIN_GAP_MS, type Session } from './auth'

const session = (permisos: Session['permisos']): Session => ({
  id: '1', nombre: 'Lucía', usuario: 'lucia', rol: 'Usuario', permisos, debeCambiarPassword: false,
  sucursalId: 's1', sucursalNombre: 'Buenos Aires',
})

describe('auth.refresh (permisos en vivo)', () => {
  const assign = vi.fn()
  let now = 1_000_000

  beforeEach(() => {
    mocks.get.mockReset()
    assign.mockReset()
    now += 10 * REFRESH_MIN_GAP_MS
    vi.spyOn(Date, 'now').mockImplementation(() => now)
    vi.stubGlobal('window', { location: { pathname: '/ventas', assign } })
    auth.state.user = session({ ventas: { ver: true, crear: false } })
  })
  afterEach(() => {
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
  })

  it('aplica los permisos nuevos sin volver a ingresar', async () => {
    mocks.get.mockResolvedValueOnce({ data: session({ ventas: { ver: true, crear: true } }) })
    expect(auth.can('ventas', 'crear')).toBe(false)

    await auth.refresh()

    expect(mocks.get).toHaveBeenCalledWith('/auth/me', { headers: { 'Cache-Control': 'no-cache' } })
    expect(auth.can('ventas', 'crear')).toBe(true)
  })

  it('no repite el pedido dentro del intervalo mínimo (sin bucles ante varios 403)', async () => {
    mocks.get.mockResolvedValue({ data: session({ ventas: { ver: true } }) })
    await auth.refresh()
    await auth.refresh()
    now += REFRESH_MIN_GAP_MS - 1
    await auth.refresh()
    expect(mocks.get).toHaveBeenCalledTimes(1)

    now += 2
    await auth.refresh()
    expect(mocks.get).toHaveBeenCalledTimes(2)
    expect(REFRESH_INTERVAL_MS).toBeGreaterThan(REFRESH_MIN_GAP_MS)
  })

  it('pedidos simultáneos comparten la misma consulta', async () => {
    let resolver!: (value: unknown) => void
    mocks.get.mockReturnValueOnce(new Promise(resolve => { resolver = resolve }))
    const a = auth.refresh(true), b = auth.refresh(true)
    resolver({ data: session({}) })
    await Promise.all([a, b])
    expect(mocks.get).toHaveBeenCalledTimes(1)
  })

  it('con 401 (usuario desactivado o eliminado) lleva al login con mensaje', async () => {
    mocks.get.mockRejectedValueOnce({ response: { status: 401 } })
    await auth.refresh()
    expect(auth.state.user).toBeNull()
    expect(assign).toHaveBeenCalledWith('/login?expired=1')
  })

  it('sin conexión conserva la sesión actual', async () => {
    mocks.get.mockRejectedValueOnce(new Error('network'))
    await auth.refresh()
    expect(auth.state.user?.usuario).toBe('lucia')
    expect(assign).not.toHaveBeenCalled()
  })

  it('sin sesión no consulta', async () => {
    auth.state.user = null
    await auth.refresh(true)
    expect(mocks.get).not.toHaveBeenCalled()
  })
})
