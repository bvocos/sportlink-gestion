export function usaImportacionesActivas(
  active: { usaImportaciones?: boolean } | null | undefined,
  user: { usaImportaciones?: boolean } | null | undefined,
) {
  return active?.usaImportaciones ?? user?.usaImportaciones ?? true
}

/** Pedidos: solo si la sucursal activa (o la del usuario) lo tiene habilitado. Por defecto, deshabilitado. */
export function usaPedidosActivos(
  active: { usaPedidos?: boolean } | null | undefined,
  user: { usaPedidos?: boolean } | null | undefined,
) {
  return active ? active.usaPedidos === true : user?.usaPedidos === true
}

/** Seguimiento de presupuestos (recontactos): solo si la sucursal activa (o la del usuario) lo tiene habilitado. */
export function usaSeguimientoPresupuestosActivo(
  active: { usaSeguimientoPresupuestos?: boolean } | null | undefined,
  user: { usaSeguimientoPresupuestos?: boolean } | null | undefined,
) {
  return active ? active.usaSeguimientoPresupuestos === true : user?.usaSeguimientoPresupuestos === true
}

export function requiereVariante(colores: string[] | null | undefined, usaImportaciones: boolean) {
  return !usaImportaciones && Boolean(colores?.length)
}

/** Contabilidad (partidas y flujo diario): solo si la sucursal activa (o la del usuario) lo tiene habilitado. Por defecto, deshabilitado. */
export function usaContabilidadActiva(
  active: { usaContabilidad?: boolean } | null | undefined,
  user: { usaContabilidad?: boolean } | null | undefined,
) {
  return active ? active.usaContabilidad === true : user?.usaContabilidad === true
}

/**
 * Fase 3b: con Contabilidad activa, los gastos se cargan en Contabilidad → Partidas. El menú "Gastos" se oculta y /gastos
 * lleva a Partidas con el filtro de gastos (el backend rechaza altas, ediciones y bajas en /api/gastos; la lista sigue).
 */
export function gastosEnContabilidad(
  active: { usaContabilidad?: boolean } | null | undefined,
  user: { usaContabilidad?: boolean } | null | undefined,
) {
  return usaContabilidadActiva(active, user)
}

/** A dónde lleva /gastos cuando los gastos se cargan en Contabilidad. */
export const RUTA_GASTOS_EN_CONTABILIDAD = { path: '/contabilidad/partidas', query: { rubro: 'GastoOperativo' } } as const
