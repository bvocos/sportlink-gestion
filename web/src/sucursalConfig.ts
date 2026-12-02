export function usaImportacionesActivas(
  active: { usaImportaciones?: boolean } | null | undefined,
  user: { usaImportaciones?: boolean } | null | undefined,
) {
  return active?.usaImportaciones ?? user?.usaImportaciones ?? true
}

export function requiereVariante(colores: string[] | null | undefined, usaImportaciones: boolean) {
  return !usaImportaciones && Boolean(colores?.length)
}
