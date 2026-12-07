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

export function requiereVariante(colores: string[] | null | undefined, usaImportaciones: boolean) {
  return !usaImportaciones && Boolean(colores?.length)
}
