import { reactive } from 'vue'

const STORAGE_KEY = 'active-sucursal'
const storage = typeof window === 'undefined' ? null : window.localStorage
export type ActiveSucursal = { id: string; nombre: string; usaImportaciones: boolean; usaCuentasCaja?: boolean; usaPedidos?: boolean; usaSeguimientoPresupuestos?: boolean; usaContabilidad?: boolean }
const saved = JSON.parse(storage?.getItem(STORAGE_KEY) || 'null') as ActiveSucursal | null

const state = reactive<{ active: ActiveSucursal | null; version: number }>({ active: saved, version: 0 })

export const branchContext = {
  state,
  select(sucursal: { id: string; nombre: string; usaImportaciones?: boolean; usaCuentasCaja?: boolean; usaPedidos?: boolean; usaSeguimientoPresupuestos?: boolean; usaContabilidad?: boolean }) {
    state.active = {
      id: sucursal.id, nombre: sucursal.nombre, usaImportaciones: sucursal.usaImportaciones !== false,
      usaCuentasCaja: sucursal.usaCuentasCaja === true,
      usaPedidos: sucursal.usaPedidos === true,
      usaSeguimientoPresupuestos: sucursal.usaSeguimientoPresupuestos === true,
      usaContabilidad: sucursal.usaContabilidad === true,
    }
    storage?.setItem(STORAGE_KEY, JSON.stringify(state.active))
  },
  clear() {
    state.active = null
    storage?.removeItem(STORAGE_KEY)
  },
  notifyChanged() {
    state.version++
  },
}

export function activeSucursalId() {
  return branchContext.state.active?.id ?? null
}
