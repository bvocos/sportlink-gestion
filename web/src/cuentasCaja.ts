// Cajas por cuenta: cada caja tiene una moneda fija (elegir la caja define la moneda).
// Solo las sucursales con "varias cajas" las muestran; el resto sigue con "Cobrado en: Dólares | Pesos".
import { ref } from 'vue'
import { http } from '@/shared/api/httpClient'
import type { MonedaCaja } from '@/monedaCaja'

export type TipoCuentaCaja = 'Efectivo' | 'Banco'

export interface CuentaCaja {
  id: string
  nombre: string
  moneda: MonedaCaja
  tipo: TipoCuentaCaja
  activa?: boolean
  esPredeterminada?: boolean
  saldo?: number
  saldoUsdEquivalente?: number
}

export type TipoMovimientoManual = 'Ingreso' | 'Retiro'

export const SIN_PERMISO_RETIRO_BANCO = 'No tenés permiso para retirar dinero de cajas de banco.'
export const SIN_PERMISO_INGRESO_BANCO = 'No tenés permiso para ingresar dinero en cajas de banco.'

export function nombreMoneda(moneda: MonedaCaja) {
  return moneda === 'ARS' ? 'Pesos' : 'Dólares'
}

/** "Banco pesos (ARS)": nombre y moneda, para los selectores. */
export function etiquetaCaja(cuenta: Pick<CuentaCaja, 'nombre' | 'moneda'>) {
  return `${cuenta.nombre} (${cuenta.moneda})`
}

/** Solo las cajas activas se ofrecen para elegir. */
export function opcionesCaja(cuentas: CuentaCaja[]) {
  return cuentas.filter(x => x.activa !== false).map(x => ({ ...x, etiqueta: etiquetaCaja(x) }))
}

/** Caja por defecto: la predeterminada en dólares (si no hay, la primera en dólares o la primera). */
export function cajaPorDefecto(cuentas: CuentaCaja[], moneda: MonedaCaja = 'USD') {
  const activas = cuentas.filter(x => x.activa !== false)
  return (activas.find(x => x.esPredeterminada && x.moneda === moneda)
    ?? activas.find(x => x.moneda === moneda)
    ?? activas[0])?.id ?? null
}

/** La cotización se pide solo si la caja es en pesos. */
export function requiereCotizacion(cuenta?: Pick<CuentaCaja, 'moneda'> | null) {
  return cuenta?.moneda === 'ARS'
}

/** Precarga editable del medio de pago según el tipo de caja. */
export function medioPagoPorCaja(cuenta?: Pick<CuentaCaja, 'tipo'> | null) {
  return cuenta?.tipo === 'Banco' ? 'Transferencia' : 'Efectivo'
}

/**
 * Ingresar / Retirar dinero a mano (misma regla que el servidor; las transferencias y los cobros no pasan por acá).
 * Efectivo: cualquiera con caja.crear. Banco (ingresos y retiros): con caja.moverBanco o siendo administrador.
 */
export function puedeMoverCaja(cuenta: Pick<CuentaCaja, 'tipo'> | null | undefined, esAdministrador: boolean,
  puedeMoverBanco: boolean) {
  return !!cuenta && (cuenta.tipo !== 'Banco' || esAdministrador || puedeMoverBanco)
}

/** Motivo por el que las cajas de banco quedan bloqueadas, según el movimiento elegido. */
export function motivoBancoBloqueado(tipo: TipoMovimientoManual) {
  return tipo === 'Retiro' ? SIN_PERMISO_RETIRO_BANCO : SIN_PERMISO_INGRESO_BANCO
}

/** Ingresar / Retirar dinero: sin permiso, las cajas de banco quedan bloqueadas. */
export function opcionesMovimientoManual(cuentas: CuentaCaja[], esAdministrador: boolean, puedeMoverBanco: boolean) {
  return opcionesCaja(cuentas).map(x => ({ ...x, bloqueada: !puedeMoverCaja(x, esAdministrador, puedeMoverBanco) }))
}

/** Transferir entre cajas: todas las cajas activas, también las de banco, para cualquiera con permiso de caja. */
export function opcionesTransferencia(cuentas: CuentaCaja[]) {
  return opcionesCaja(cuentas)
}

// Dos decimales con el punto medio hacia arriba (como el servidor), sin el error de coma flotante de valor * 100.
export const redondear = (valor: number) => Math.sign(valor) * Math.round(Number((Math.abs(valor) * 100).toFixed(6))) / 100

/**
 * Transferencia entre cajas (mismo cálculo que el servidor): importe en la moneda de origen.
 * Devuelve el equivalente USD de ambas patas y lo que se acredita en el destino; null si falta la cotización.
 */
export function calcularTransferencia(origen: MonedaCaja, destino: MonedaCaja, importe: number, cotizacion?: number | null) {
  const monto = Number(importe) || 0
  if (origen === 'USD' && destino === 'USD') return { montoUsd: redondear(monto), acreditado: redondear(monto) }
  if (!(cotizacion && cotizacion > 0)) return null
  if (origen === 'USD') return { montoUsd: redondear(monto), acreditado: redondear(monto * cotizacion) }
  const usd = redondear(monto / cotizacion)
  return { montoUsd: usd, acreditado: destino === 'USD' ? usd : redondear(monto) }
}

/** Cajas que se pueden elegir al cobrar en la sucursal activa y si la sucursal trabaja con varias cajas. */
export function useCuentasCaja() {
  const usaCuentasCaja = ref(false)
  const cuentas = ref<CuentaCaja[]>([])
  async function cargar() {
    try {
      const data = (await http.get('/caja/cuentas/disponibles')).data
      usaCuentasCaja.value = data?.usaCuentasCaja === true
      cuentas.value = data?.cuentas ?? []
    } catch {
      // Sin cajas cargadas, la pantalla sigue con el selector de moneda de siempre.
      usaCuentasCaja.value = false
      cuentas.value = []
    }
  }
  const buscar = (id?: string | null) => cuentas.value.find(x => x.id === id) ?? null
  return { usaCuentasCaja, cuentas, cargar, buscar }
}

/** Leyenda del total con varias cajas: cómo se arma el equivalente en USD. */
export const LEYENDA_TOTAL_CAJAS = 'Cajas en dólares + cajas en pesos a su costo promedio'

/** Línea "≈ USD x" debajo del saldo: solo en cajas en pesos (en dólares el saldo ya es el equivalente). */
export function equivalenteUsdCaja(cuenta: Pick<CuentaCaja, 'moneda' | 'saldoUsdEquivalente'>) {
  if (cuenta.moneda !== 'ARS') return null
  const usd = new Intl.NumberFormat('es-AR', { minimumFractionDigits: 2, maximumFractionDigits: 2 }).format(cuenta.saldoUsdEquivalente ?? 0)
  return `≈ USD ${usd}`
}
