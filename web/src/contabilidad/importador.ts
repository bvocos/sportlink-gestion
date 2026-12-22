import type { Moneda, Rubro } from './contabilidad'

/** Qué pasa con cada partida propuesta por la planilla (mismo nombre que en el backend). */
export const DESTINOS = [
  'NuevaPendiente', 'Conciliada', 'Anulada', 'Actualizada', 'YaImportada', 'Protegida',
  'CubiertaPorCuota', 'CubiertaPorCobro', 'SinMovimiento', 'Ambigua', 'NoSeImporta', 'Omitida', 'FueraDeCaja',
] as const
export type Destino = (typeof DESTINOS)[number]

export const ETIQUETAS_DESTINO: Record<Destino, string> = {
  NuevaPendiente: 'Nueva pendiente',
  Conciliada: 'Conciliada con Caja',
  Anulada: 'Anulada',
  Actualizada: 'Actualizada',
  YaImportada: 'Ya importada',
  Protegida: 'No se toca (conciliada o editada)',
  CubiertaPorCuota: 'Cubierta por una cuota',
  CubiertaPorCobro: 'Ya cobrada en Caja',
  SinMovimiento: 'Sin movimiento de Caja',
  Ambigua: 'Candidatos ambiguos',
  NoSeImporta: 'No se importa',
  Omitida: 'Omitida por error',
  FueraDeCaja: 'Registro fuera de Caja',
}

/** Destinos que escriben algo en la base al importar. */
export const DESTINOS_QUE_ESCRIBEN: readonly Destino[] = ['NuevaPendiente', 'Conciliada', 'Anulada', 'Actualizada', 'FueraDeCaja']

export interface FilaReporte {
  hoja: string
  fila: number
  clave: string
  destino: Destino
  rubro: Rubro
  moneda: Moneda | null
  importe: number | null
  fecha: string | null
  concepto: string
  detalle: string | null
  estadoPlanilla: string | null
  motivo: string | null
  revisar: boolean
  partidaId: string | null
  movimientoCajaId: string | null
  ventaId: string | null
  cuotaId: string | null
  cuotaNumero: number | null
  clienteId: string | null
  /** Lo que dan las columnas de entrada (importe de venta, USD × TC): informativo, la partida usa el total. */
  importeEntrada?: number | null
  /** "venta USD 27.104, cobrado USD 11.512" cuando el total de la planilla difiere de la entrada. */
  observacion?: string | null
}

/** calculado: lo que se importa (los totales de la planilla). entrada: lo que suman las columnas de entrada, informativo. */
export interface TotalMoneda { calculado: number; planilla: number; diferencia: number; entrada?: number | null }

export interface HojaReporte {
  nombre: string
  importable: boolean
  motivos: string[]
  filasLeidas: number
  filasVacias: number
  conteos: Partial<Record<Destino, number>>
  ars: TotalMoneda | null
  usd: TotalMoneda | null
}

export interface DefectoPlanilla { hoja: string; fila: number | null; columna: string | null; tipo: string; mensaje: string }
/** Par sugerido. Los ids son de partidas que ya existen (al analizar, solo las ya importadas): con los dos se puede unir. */
export interface ParCambio {
  fecha: string; filaFinanciamiento: number; filaSalidaBancaria: number; ars: number; usd: number; cotizacion: number | null
  partidaFinanciamientoId?: string | null; partidaSalidaId?: string | null
}
/** Comisión de cobro (F-21), en USD. guardada: quedó en la partida del cobro. */
export interface ComisionReporte { hoja: string; fila: number; concepto: string; importe: number; importeVenta?: number | null; guardada?: boolean }

/** Un par se puede unir como cambio si sus dos partidas ya existen. */
export function parUnible(p: ParCambio) {
  return !!p.partidaFinanciamientoId && !!p.partidaSalidaId
}

export interface EfectoMoneda {
  saldoHoy: number | null
  saldoMinimo: number | null
  fechaSaldoMinimo: string | null
  diasSinCaja: number
  vencidosCantidad: number
  vencidosIngresos: number
  vencidosEgresos: number
}

export interface EfectoFlujo {
  desde: string
  hasta: string
  hoy: string
  arsAntes: EfectoMoneda
  arsDespues: EfectoMoneda
  usdAntes: EfectoMoneda
  usdDespues: EfectoMoneda
}

export interface ReporteImportacion {
  archivo: string
  fecha: string
  aplicado: boolean
  hojas: HojaReporte[]
  filas: FilaReporte[]
  defectos: DefectoPlanilla[]
  paresCambio: ParCambio[]
  comisiones: ComisionReporte[]
  yaNoEstanEnLaPlanilla: { partidaId: string; clave: string }[]
  efecto: EfectoFlujo
  resumen: Record<string, number>
  creadas: string[]
  actualizadas: string[]
  /** Fase 3b: si la corrida guardó los hechos sin movimiento como registros fuera de Caja (F-19). */
  guardarFueraDeCaja?: boolean
  /** Registros fuera de Caja que deja la corrida, por hoja, rubro y moneda. */
  fueraDeCaja?: TotalFueraDeCaja[]
}

export interface TotalFueraDeCaja { hoja: string; rubro: Rubro; moneda: Moneda; cantidad: number; total: number }

/** Listas para decidir (§5): hechos sin Caja, ambiguos y cobros pendientes sin cuota ni venta. */
export const LISTAS = {
  sinMovimiento: 'Hechos sin movimiento de Caja',
  ambiguas: 'Candidatos ambiguos',
  revisar: 'Pendientes sin cuota ni venta',
  protegidas: 'Con diferencias que no se tocan',
  fueraDeCaja: 'Registros fuera de Caja',
} as const
export type Lista = keyof typeof LISTAS

export interface FiltroFilas {
  hoja?: string | null
  destino?: Destino | null
  lista?: Lista | null
  texto?: string
}

function normalizar(texto: string) {
  return texto.normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase().trim()
}

export function enLista(fila: FilaReporte, lista: Lista) {
  switch (lista) {
    case 'sinMovimiento': return fila.destino === 'SinMovimiento'
    case 'ambiguas': return fila.destino === 'Ambigua'
    case 'revisar': return fila.revisar
    case 'protegidas': return fila.destino === 'Protegida'
    case 'fueraDeCaja': return fila.destino === 'FueraDeCaja'
  }
}

export function filtrarFilas(filas: FilaReporte[], filtro: FiltroFilas) {
  const texto = normalizar(filtro.texto ?? '')
  return filas.filter(f =>
    (!filtro.hoja || f.hoja === filtro.hoja)
    && (!filtro.destino || f.destino === filtro.destino)
    && (!filtro.lista || enLista(f, filtro.lista))
    && (!texto || normalizar(`${f.concepto} ${f.detalle ?? ''} ${f.motivo ?? ''} ${f.observacion ?? ''} ${f.clave}`).includes(texto)))
}

export function contarLista(filas: FilaReporte[], lista: Lista) {
  return filas.filter(f => enLista(f, lista)).length
}

export function cantidad(reporte: Pick<ReporteImportacion, 'resumen'>, destino: Destino) {
  return reporte.resumen[destino] ?? 0
}

/** Cuántas partidas se crean, actualizan o concilian si se confirma la importación. */
export function cambiosAlImportar(reporte: Pick<ReporteImportacion, 'resumen'>) {
  return {
    nuevasPendientes: cantidad(reporte, 'NuevaPendiente'),
    conciliadas: cantidad(reporte, 'Conciliada'),
    anuladas: cantidad(reporte, 'Anulada'),
    actualizadas: cantidad(reporte, 'Actualizada'),
    fueraDeCaja: cantidad(reporte, 'FueraDeCaja'),
    total: DESTINOS_QUE_ESCRIBEN.reduce((s, d) => s + cantidad(reporte, d), 0),
  }
}

/** Texto del diálogo de confirmación: repite los números del análisis. */
export function mensajeConfirmacion(reporte: ReporteImportacion) {
  const c = cambiosAlImportar(reporte)
  if (c.total === 0) return 'La planilla no cambia nada: todo está importado o queda afuera. ¿Importar igual (solo queda registrado en la auditoría)?'
  const partes = [
    c.nuevasPendientes && `${c.nuevasPendientes} pendiente${c.nuevasPendientes === 1 ? '' : 's'} nueva${c.nuevasPendientes === 1 ? '' : 's'}`,
    c.conciliadas && `${c.conciliadas} conciliada${c.conciliadas === 1 ? '' : 's'} con Caja`,
    c.anuladas && `${c.anuladas} anulada${c.anuladas === 1 ? '' : 's'}`,
    c.actualizadas && `${c.actualizadas} actualizada${c.actualizadas === 1 ? '' : 's'}`,
    c.fueraDeCaja && `${c.fueraDeCaja} registro${c.fueraDeCaja === 1 ? '' : 's'} fuera de Caja (no suman al flujo)`,
  ].filter(Boolean)
  const afuera = cantidad(reporte, 'SinMovimiento') + cantidad(reporte, 'Ambigua') + cantidad(reporte, 'Omitida')
  return `Se van a escribir ${c.total} partida${c.total === 1 ? '' : 's'} (${partes.join(', ')}). `
    + (afuera ? `${afuera} fila${afuera === 1 ? '' : 's'} sin movimiento, ambigua${afuera === 1 ? '' : 's'} u omitida${afuera === 1 ? '' : 's'} no se importa${afuera === 1 ? '' : 'n'}. ` : '')
    + 'Caja, ventas, cuotas y gastos no se tocan. Todo o nada: si algo falla, no queda ninguna. ¿Importar?'
}

/** Hojas importables con diferencia entre lo recalculado y los totales de la planilla. */
export function hojasConDiferencia(hojas: HojaReporte[]) {
  return hojas.filter(h => h.importable && ((h.ars && h.ars.diferencia !== 0) || (h.usd && h.usd.diferencia !== 0)))
}

export function severidadDestino(destino: Destino): 'success' | 'info' | 'warn' | 'danger' | 'secondary' {
  switch (destino) {
    case 'NuevaPendiente': case 'Conciliada': case 'Actualizada': return 'success'
    case 'YaImportada': case 'CubiertaPorCuota': case 'CubiertaPorCobro': case 'NoSeImporta': return 'secondary'
    case 'Protegida': case 'SinMovimiento': case 'Ambigua': return 'warn'
    case 'Omitida': return 'danger'
    default: return 'info'
  }
}

/** Variación (después − antes); null si alguno falta. */
export function variacion(antes: number | null, despues: number | null) {
  return antes === null || despues === null ? null : Math.round((despues - antes) * 100) / 100
}

/** La entrada "Importar planilla" se ve solo con el interruptor del entorno, el flag de la sucursal y el permiso. */
export function importadorVisible(opciones: { habilitado: boolean | undefined; usaContabilidad: boolean; puedeImportar: boolean }) {
  return opciones.habilitado === true && opciones.usaContabilidad && opciones.puedeImportar
}

export const MAX_BYTES = 10 * 1024 * 1024

/** Por qué no se puede subir el archivo (antes de mandarlo), o null. */
export function validarArchivo(archivo: { name: string; size: number } | null | undefined) {
  if (!archivo) return 'Elegí la planilla.'
  if (!archivo.name.toLowerCase().endsWith('.xlsx')) return 'La planilla tiene que ser un archivo .xlsx.'
  if (archivo.size === 0) return 'El archivo está vacío.'
  if (archivo.size > MAX_BYTES) return 'El archivo no puede superar 10 MB.'
  return null
}
