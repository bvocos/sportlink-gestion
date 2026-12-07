// Textos del PDF de presupuesto configurables por sucursal (Sucursales → Textos del presupuesto).
// Los textos estándar deben coincidir con PresupuestoPdf (backend); se muestran como ayuda en el formulario.
export type PresupuestoTextoCampo =
  | 'presupuestoTextoFinanciacion'
  | 'presupuestoTextoEntrega'
  | 'presupuestoTextoGarantia'
  | 'presupuestoTextoValidez'

export interface PresupuestoTextoDef {
  campo: PresupuestoTextoCampo
  etiqueta: string
  nombre: string
  max: number
  estandar: string
  ayuda: string
}

export const presupuestoTextos: PresupuestoTextoDef[] = [
  {
    campo: 'presupuestoTextoFinanciacion', etiqueta: 'Financiación', nombre: 'de financiación', max: 400,
    estandar: 'El saldo a financiar se puede dividir en hasta 6 cuotas mediante cheque, cuotas mensuales en dólares o pesos con cotización al día del pago, link de pago o tarjeta de crédito.',
    ayuda: 'Primer párrafo del bloque “Financiación y aclaraciones”.'
  },
  {
    campo: 'presupuestoTextoEntrega', etiqueta: 'Entrega', nombre: 'de entrega', max: 200,
    estandar: 'Entrega en 15 días o en el acto, según disponibilidad de stock.',
    ayuda: 'Línea de entrega (el PDF agrega la viñeta).'
  },
  {
    campo: 'presupuestoTextoGarantia', etiqueta: 'Garantía', nombre: 'de garantía', max: 200,
    estandar: 'Garantía del producto: 5 años.',
    ayuda: 'Línea de garantía (el PDF agrega la viñeta).'
  },
  {
    campo: 'presupuestoTextoValidez', etiqueta: 'Validez', nombre: 'de validez', max: 100,
    estandar: '24 horas desde la emisión',
    ayuda: 'Completa “Validez: …” en el encabezado del presupuesto.'
  }
]

/** Igual que el backend: texto plano en una línea, espacios repetidos y saltos de línea pasan a un espacio. */
export function normalizePresupuestoTexto(value: string | null | undefined) {
  return (value ?? '').replace(/\s+/g, ' ').trim()
}

export function validatePresupuestoTextos(form: Partial<Record<PresupuestoTextoCampo, string | null>>) {
  const errors: Record<string, string> = {}
  for (const t of presupuestoTextos) {
    if (normalizePresupuestoTexto(form[t.campo]).length > t.max)
      errors[t.campo] = `El texto ${t.nombre} admite hasta ${t.max} caracteres.`
  }
  return errors
}
