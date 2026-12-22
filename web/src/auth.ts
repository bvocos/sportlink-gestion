import { reactive } from 'vue'
import { http, onForbidden } from '@/shared/api/httpClient'
import { branchContext } from '@/branchContext'

export interface Session {
  id: string
  nombre: string
  usuario: string
  rol: string
  permisos: PermissionMatrix
  debeCambiarPassword: boolean
  sucursalId: string | null
  sucursalNombre: string | null
  usaImportaciones?: boolean
  usaCuentasCaja?: boolean
  usaPedidos?: boolean
  usaSeguimientoPresupuestos?: boolean
  usaContabilidad?: boolean
  /** Interruptor de entorno del importador de la planilla (solo develop). */
  importadorPlanillaHabilitado?: boolean
  /** Interruptor de entorno de la migración Gastos → Partidas (Fase 3b, solo develop). */
  migracionGastosHabilitada?: boolean
}

export type PermissionMatrix = Record<string, Record<string, boolean> | boolean>
export function canInMatrix(matrix: PermissionMatrix | string[] | undefined, module: string, action = 'ver') {
  if (Array.isArray(matrix)) return matrix.includes(module)
  const permissions = matrix?.[module]
  return typeof permissions === 'object' && permissions !== null && permissions[action] === true
}

const state = reactive<{ user: Session | null; checked: boolean }>({ user: null, checked: false })
let checkPromise: Promise<Session | null> | null = null

/** Cada cuánto se vuelve a pedir /auth/me mientras la pestaña está visible, y el mínimo entre dos refrescos. */
export const REFRESH_INTERVAL_MS = 60_000
export const REFRESH_MIN_GAP_MS = 10_000
let lastRefresh = 0
let refreshPromise: Promise<void> | null = null
let liveTimer: ReturnType<typeof setInterval> | null = null

const delay = (milliseconds: number) => new Promise(resolve => setTimeout(resolve, milliseconds))

async function waitForBackend() {
  let lastError: unknown
  for (let attempt = 0; attempt < 3; attempt++) {
    try {
      await http.get('/health', { timeout: 30000 })
      return
    } catch (error: any) {
      // Una respuesta HTTP confirma que la API ya está disponible.
      if (error?.response) return
      lastError = error
      if (attempt < 2) await delay(1500)
    }
  }
  throw lastError
}

export const auth = {
  state,
  async check() {
    if (checkPromise) return checkPromise
    checkPromise = (async () => {
      try { state.user = (await http.get('/auth/me', { headers: { 'Cache-Control': 'no-cache' } })).data }
      catch { state.user = null }
      state.checked = true
      return state.user
    })()
    try { return await checkPromise }
    finally { checkPromise = null }
  },
  async login(usuario: string, password: string) {
    if (checkPromise) await checkPromise
    await waitForBackend()
    // Azure puede iniciar desde cero luego de un período sin uso. El login tiene
    // un margen mayor que las operaciones normales para tolerar ese arranque.
    await http.post('/auth/login', { usuario, password }, { timeout: 60000 })
    branchContext.clear()
    state.user = (await http.get('/auth/me', { headers: { 'Cache-Control': 'no-cache' }, timeout: 30000 })).data
    state.checked = true
    return state.user
  },
  async changePassword(passwordActual: string, passwordNueva: string, confirmacion: string) {
    state.user = (await http.post('/auth/cambiar-password',
      { passwordActual, passwordNueva, confirmacion })).data
  },
  async logout() {
    await http.post('/auth/logout')
    state.user = null
    branchContext.clear()
  },
  can(module: string, action = 'ver') {
    return !!state.user &&
      (state.user.rol === 'Administrador' || canInMatrix(state.user.permisos, module, action))
  },
  /**
   * Vuelve a leer la sesión para aplicar cambios de permisos sin volver a ingresar.
   * Si la sesión ya no es válida (usuario desactivado o eliminado) lleva al login con un mensaje.
   */
  async refresh(force = false) {
    if (!state.user) return
    if (refreshPromise) return refreshPromise
    if (!force && Date.now() - lastRefresh < REFRESH_MIN_GAP_MS) return
    lastRefresh = Date.now()
    refreshPromise = (async () => {
      try {
        state.user = (await http.get('/auth/me', { headers: { 'Cache-Control': 'no-cache' } })).data
      } catch (error: any) {
        if (error?.response?.status === 401) {
          state.user = null
          if (typeof window !== 'undefined' && window.location.pathname !== '/login') window.location.assign('/login?expired=1')
        }
        // Sin conexión u otro error: se conserva la sesión actual y se reintenta en el próximo ciclo.
      }
    })()
    try { await refreshPromise }
    finally { refreshPromise = null }
  },
  /** Refresca al volver a la pestaña, cada minuto mientras está visible y ante un 403. */
  startLiveRefresh() {
    if (typeof window === 'undefined' || liveTimer) return
    document.addEventListener('visibilitychange', () => {
      if (document.visibilityState === 'visible') void auth.refresh()
    })
    liveTimer = setInterval(() => {
      if (document.visibilityState === 'visible') void auth.refresh()
    }, REFRESH_INTERVAL_MS)
    onForbidden(() => void auth.refresh())
  },
  canVerMontos(module: 'ventas' | 'cuotas') {
    return !!state.user && (state.user.rol === 'Administrador' || state.user.permisos?.[`${module}.verMontos`] === true)
  }
}
