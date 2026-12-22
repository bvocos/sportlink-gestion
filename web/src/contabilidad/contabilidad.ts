/**
 * Contabilidad (Fase 1): lógica pura de la pantalla. Las fórmulas se explican una sola vez en el backend
 * (FormulasContables) y llegan por /api/contabilidad/formulas; acá solo se buscan, se agrupan y se formatean.
 */

export type Moneda = 'ARS' | 'USD'
export type EstadoCaja = 'Ok' | 'Minimo' | 'SinCaja'
export type Tramo = 'Real' | 'Hoy' | 'Previsto'
export type Sentido = 'Ingreso' | 'Egreso' | 'Mixto'

export const RUBROS = [
  'Financiamiento', 'CobroVenta', 'VentaProyectada',
  'GastoImportacion', 'SalidaBancaria', 'GastoOperativo', 'Impuesto', 'OtroEgreso',
  'CambioMoneda',
] as const
export type Rubro = (typeof RUBROS)[number]

/** Rubros que se cargan como una partida suelta. Un cambio de moneda se carga con su diálogo (dos patas) o uniendo dos partidas. */
export const RUBROS_CARGABLES = RUBROS.filter(r => r !== 'CambioMoneda')

/** Rubros que admiten importe de venta y comisión (F-21). */
export function admiteComision(rubro: Rubro | null | undefined) {
  return rubro === 'CobroVenta' || rubro === 'VentaProyectada'
}

export const ETIQUETAS_RUBRO: Record<Rubro, string> = {
  Financiamiento: 'Financiamiento',
  CobroVenta: 'Cobros de ventas',
  VentaProyectada: 'Ventas proyectadas',
  GastoImportacion: 'Gastos de importación',
  SalidaBancaria: 'Salidas bancarias',
  GastoOperativo: 'Gastos operativos',
  Impuesto: 'Impuestos',
  OtroEgreso: 'Otros egresos',
  CambioMoneda: 'Cambio de moneda',
}

export const ESTADOS_PARTIDA = ['Pendiente', 'Vencida', 'Realizada', 'Anulada'] as const

export interface FormulaContable {
  id: string
  nombre: string
  explicacion: string
  expresion: string
  fuentes: string
  ejemplo: string
  equivalentePlanilla: string
  diferenciaConPlanilla?: string | null
  deApoyo: boolean
}

export interface ColumnaMeta {
  clave: string
  etiqueta: string
  grupo: string
  formulaId: string
  sentido?: Sentido | null
  soloConProyectadas: boolean
  soloReal: boolean
}

export interface EnlaceContable {
  columna: string
  etiqueta: string
  tramo: string
  fuente: string
  filtro: string
  formulaId: string
  equivalentePlanilla: string
}

export interface Celda { importe: number; ids: string[] }

export interface MonedaDia {
  columnas: Record<string, Celda>
  totalIngresosConfirmados: number
  totalEgresos: number
  netoDia: number
  saldoFinal: number
  saldoConProyectadas: number
  estado: EstadoCaja
  estadoConProyectadas: EstadoCaja
}

export interface FilaFlujo {
  fecha: string
  esHoy: boolean
  esReal: boolean
  tramo: Tramo
  ars: MonedaDia
  usd: MonedaDia
}

export interface ResumenMoneda {
  saldoInicial: number
  saldoHoy: number | null
  saldoMinimo: number | null
  fechaSaldoMinimo: string | null
  diasSinCaja: number
  vencido: { cantidad: number; ingresos: number; egresos: number }
  proximos7Dias: { ingresos: number; egresos: number; proyectadas: number }
  minimo: number | null
}

export interface FlujoResponse {
  desde: string
  hasta: string
  hoy: string
  incluirVencidosEnHoy: boolean
  columnas: ColumnaMeta[]
  indicadores: { clave: string; etiqueta: string; formulaId: string }[]
  resumen: { ars: ResumenMoneda; usd: ResumenMoneda }
  /** F-19: hechos registrados fuera de Caja en el rango. No suman a ningún saldo. */
  registrosFueraDeCaja: RegistrosFueraDeCaja
  filas: FilaFlujo[]
}

const formatters: Record<Moneda, Intl.NumberFormat> = {
  ARS: new Intl.NumberFormat('es-AR', { minimumFractionDigits: 2, maximumFractionDigits: 2 }),
  USD: new Intl.NumberFormat('es-AR', { minimumFractionDigits: 2, maximumFractionDigits: 2 }),
}

/** Formato AR con símbolo de la moneda: "$ 340.000,00" o "US$ 1.087,40". */
export function formatMoneda(valor: number | null | undefined, moneda: Moneda) {
  if (valor == null || Number.isNaN(Number(valor))) return '—'
  const n = Number(valor)
  const texto = formatters[moneda].format(Math.abs(n))
  return `${n < 0 ? '−' : ''}${moneda === 'USD' ? 'US$' : '$'} ${texto}`
}

/** Celdas del flujo: vacío si es cero, para que se lea lo que importa. */
export function formatCelda(valor: number | null | undefined, moneda: Moneda) {
  return !valor ? '' : formatMoneda(valor, moneda)
}

/** "2026-12-15" → "15/12/2026". */
export function formatFecha(iso: string | null | undefined) {
  if (!iso) return '—'
  const [y, m, d] = iso.slice(0, 10).split('-')
  return `${d}/${m}/${y}`
}

const DIAS = ['dom', 'lun', 'mar', 'mié', 'jue', 'vie', 'sáb']
/** "2026-12-15" → "mar 15/12". */
export function formatDia(iso: string) {
  const [y, m, d] = iso.split('-').map(Number)
  const dia = new Date(Date.UTC(y!, m! - 1, d!)).getUTCDay()
  return `${DIAS[dia]} ${String(d).padStart(2, '0')}/${String(m).padStart(2, '0')}`
}

export function etiquetaEstado(estado: EstadoCaja) {
  return estado === 'SinCaja' ? 'SIN CAJA' : estado === 'Minimo' ? 'MÍNIMO' : 'OK'
}

/** Severidad de PrimeVue Tag para el estado de caja. */
export function severidadEstado(estado: EstadoCaja): 'danger' | 'warn' | 'success' {
  return estado === 'SinCaja' ? 'danger' : estado === 'Minimo' ? 'warn' : 'success'
}

export function claseFila(fila: Pick<FilaFlujo, 'tramo'>) {
  return fila.tramo === 'Real' ? 'flujo-fila-real' : fila.tramo === 'Hoy' ? 'flujo-fila-hoy' : 'flujo-fila-previsto'
}

export function etiquetaTramo(tramo: Tramo) {
  return tramo === 'Real' ? 'Real (Caja)' : tramo === 'Hoy' ? 'Hoy: real + previsto' : 'Previsto'
}

/** Columnas de rubro (y de Caja) agrupadas para el encabezado, en el orden del backend. */
export function columnasDeRubro(columnas: ColumnaMeta[]) {
  return columnas.filter(c => c.sentido != null)
}

export function agruparColumnas(columnas: ColumnaMeta[]) {
  const grupos: { grupo: string; columnas: ColumnaMeta[] }[] = []
  for (const c of columnasDeRubro(columnas)) {
    const g = grupos.find(x => x.grupo === c.grupo)
    if (g) g.columnas.push(c)
    else grupos.push({ grupo: c.grupo, columnas: [c] })
  }
  return grupos
}

/** Columnas con algún importe en el rango (en cualquier moneda). Con todas vacías, la tabla queda más angosta. */
export function columnasConDatos(columnas: ColumnaMeta[], filas: FilaFlujo[]) {
  return columnasDeRubro(columnas).filter(c => filas.some(f => (f.ars.columnas[c.clave]?.importe ?? 0) !== 0 || (f.usd.columnas[c.clave]?.importe ?? 0) !== 0))
}

export function formulaDe(formulas: FormulaContable[], id: string | null | undefined) {
  return formulas.find(f => f.id === id) ?? null
}

export function formulaDeColumna(formulas: FormulaContable[], columnas: ColumnaMeta[], clave: string) {
  return formulaDe(formulas, columnas.find(c => c.clave === clave)?.formulaId)
}

/** Buscador de la página "Fórmulas y enlaces": por id, nombre, explicación, expresión, fuentes o planilla. */
export function filtrarFormulas(formulas: FormulaContable[], texto: string) {
  const q = normalizar(texto)
  if (!q) return formulas
  return formulas.filter(f => normalizar([f.id, f.nombre, f.explicacion, f.expresion, f.fuentes, f.equivalentePlanilla, f.diferenciaConPlanilla ?? ''].join(' ')).includes(q))
}

export function filtrarEnlaces(enlaces: EnlaceContable[], texto: string) {
  const q = normalizar(texto)
  if (!q) return enlaces
  return enlaces.filter(e => normalizar([e.etiqueta, e.columna, e.fuente, e.filtro, e.tramo, e.formulaId, e.equivalentePlanilla].join(' ')).includes(q))
}

function normalizar(texto: string) {
  return texto.normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase().trim()
}

/** Tipo fijo del rubro. Cambio de moneda no tiene: cada pata guarda el suyo (sale = egreso, entra = ingreso). */
export function tipoDeRubro(rubro: Rubro | null | undefined): 'Ingreso' | 'Egreso' | null {
  if (!rubro || rubro === 'CambioMoneda') return null
  return rubro === 'Financiamiento' || rubro === 'CobroVenta' || rubro === 'VentaProyectada' ? 'Ingreso' : 'Egreso'
}

/** Rango por defecto del flujo: primer día del mes de hoy hasta hoy + 180 días. */
export function rangoPorDefecto(hoyIso: string) {
  const [y, m, d] = hoyIso.split('-').map(Number)
  const hasta = new Date(Date.UTC(y!, m! - 1, d! + 180))
  return { desde: `${y}-${String(m).padStart(2, '0')}-01`, hasta: hasta.toISOString().slice(0, 10) }
}

export interface PartidaForm {
  rubro: Rubro | null
  fecha: string
  concepto: string
  moneda: Moneda
  importe: number | null
  cotizacion: number | null
  detalle: string
  nota: string
  /** Solo cobros de ventas y ventas proyectadas, en USD, informativos (F-21). */
  importeVenta?: number | null
  comision?: number | null
}

/** Validación del diálogo de partida (el backend valida igual). */
export function validarPartida(form: PartidaForm): Record<string, string> {
  const e: Record<string, string> = {}
  if (!form.rubro) e.rubro = 'Elegí un rubro.'
  if (!form.fecha) e.fecha = 'Ingresá la fecha prevista.'
  if (!form.concepto.trim()) e.concepto = 'El concepto es obligatorio.'
  else if (form.concepto.trim().length > 200) e.concepto = 'El concepto no puede superar 200 caracteres.'
  if (!(form.importe && form.importe > 0)) e.importe = 'El importe debe ser mayor que cero.'
  if (form.cotizacion != null && !(form.cotizacion > 0)) e.cotizacion = 'La cotización debe ser mayor que cero.'
  if (form.detalle.length > 500) e.detalle = 'El detalle no puede superar 500 caracteres.'
  if (form.nota.length > 1000) e.nota = 'La nota no puede superar 1000 caracteres.'
  Object.assign(e, validarComision(form.rubro, form.importeVenta ?? null, form.comision ?? null))
  return e
}

/** Las mismas reglas que PartidaRules.ValidarComision. */
export function validarComision(rubro: Rubro | null, importeVenta: number | null, comision: number | null): Record<string, string> {
  const e: Record<string, string> = {}
  if (importeVenta == null && comision == null) return e
  if (rubro && !admiteComision(rubro)) {
    e[importeVenta != null ? 'importeVenta' : 'comision'] = 'El importe de venta y la comisión solo se cargan en cobros de ventas y ventas proyectadas.'
    return e
  }
  if (importeVenta != null && importeVenta < 0) e.importeVenta = 'El importe de venta no puede ser negativo.'
  if (comision != null && comision < 0) e.comision = 'La comisión no puede ser negativa.'
  if (comision != null && importeVenta == null) e.importeVenta = 'Para cargar una comisión indicá el importe de venta.'
  else if (comision != null && importeVenta != null && comision > importeVenta) e.comision = 'La comisión no puede superar el importe de venta.'
  return e
}

/** "venta US$ 6.100,00 · cobrado US$ 850,00 · comisión US$ 850,00" para listas y detalle. */
export function textoComision(p: { importeVenta?: number | null; comision?: number | null; importe?: number | null; moneda?: Moneda }) {
  if (p.importeVenta == null && p.comision == null) return ''
  const partes = [`venta ${formatMoneda(p.importeVenta, 'USD')}`]
  if (p.importe != null && p.moneda) partes.push(`cobrado ${formatMoneda(p.importe, p.moneda)}`)
  if (p.comision != null) partes.push(`comisión ${formatMoneda(p.comision, 'USD')}`)
  return partes.join(' · ')
}

// ── Cambio de moneda (F-22) ─────────────────────────────────────────────────

export interface CambioForm {
  fecha: string
  concepto: string
  nota: string
  monedaSale: Moneda
  importeSale: number | null
  importeEntra: number | null
}

export const monedaOpuesta = (m: Moneda): Moneda => (m === 'USD' ? 'ARS' : 'USD')

/** Cotización implícita (pesos por dólar, 4 decimales), como CambioMonedaRules.Cotizacion. */
export function cotizacionCambio(monedaSale: Moneda, importeSale: number | null, importeEntra: number | null) {
  if (!importeSale || !importeEntra || importeSale <= 0 || importeEntra <= 0) return null
  const [ars, usd] = monedaSale === 'ARS' ? [importeSale, importeEntra] : [importeEntra, importeSale]
  return Math.round((ars / usd) * 10_000) / 10_000
}

const MAX_IMPORTE = 999_999_999_999
const conDosDecimales = (n: number) => Math.abs(Math.round(n * 100) - n * 100) < 1e-6

/** Validación del diálogo "Cambio de moneda" (el backend valida igual, con las reglas de Transferir en Caja). */
export function validarCambio(form: CambioForm): Record<string, string> {
  const e: Record<string, string> = {}
  if (!form.fecha) e.fecha = 'Ingresá la fecha del cambio.'
  if (form.concepto.trim().length > 200) e.concepto = 'El concepto no puede superar 200 caracteres.'
  if (form.nota.length > 1000) e.nota = 'La nota no puede superar 1000 caracteres.'
  for (const [campo, valor, texto] of [['importeSale', form.importeSale, 'que sale'], ['importeEntra', form.importeEntra, 'que entra']] as const) {
    if (!(valor && valor > 0)) e[campo] = `El importe ${texto} debe ser mayor que cero.`
    else if (valor > MAX_IMPORTE) e[campo] = 'El importe es demasiado grande.'
    else if (!conDosDecimales(valor)) e[campo] = 'Usá hasta dos decimales.'
  }
  return e
}

/** Equivalente USD informativo (F-01): solo para pesos con cotización. */
export function equivalenteUsd(importe: number | null, moneda: Moneda, cotizacion: number | null) {
  if (!importe) return null
  if (moneda === 'USD') return Math.round(importe * 100) / 100
  return cotizacion && cotizacion > 0 ? Math.round((importe / cotizacion) * 100) / 100 : null
}

/** Estado visible de una partida: "Vencida" es una Pendiente con fecha anterior a hoy (no se guarda). */
export function estadoVisible(p: { estado: string; vencida?: boolean }) {
  return p.vencida ? 'Vencida' : p.estado
}

export function severidadPartida(estado: string): 'info' | 'danger' | 'success' | 'secondary' {
  return estado === 'Vencida' ? 'danger' : estado === 'Realizada' ? 'success' : estado === 'Anulada' ? 'secondary' : 'info'
}

export function etiquetaOrigen(origen: string) {
  return origen === 'MovimientoCaja' ? 'Movimiento de Caja' : origen === 'Cuota' ? 'Cuota' : 'Partida'
}

type PartidaUnible = { id: string; rubro: string; tipo: string; moneda: string; estado: string; movimientoCajaId?: string | null; grupoCambioId?: string | null }

/** Por qué dos partidas no se pueden unir como cambio de moneda (null: se pueden). Las mismas reglas que CambioMonedaRules.ValidarUnion. */
export function motivoNoUnir(seleccion: PartidaUnible[]): string | null {
  if (seleccion.length !== 2) return 'Elegí exactamente dos partidas.'
  const [a, b] = seleccion as [PartidaUnible, PartidaUnible]
  if (a.id === b.id) return 'Elegí dos partidas distintas.'
  if ([a, b].some(p => p.estado !== 'Pendiente' || p.movimientoCajaId)) return 'Las dos partidas tienen que estar pendientes (sin conciliar ni anular).'
  if ([a, b].some(p => p.rubro === 'CambioMoneda' || p.grupoCambioId)) return 'Alguna ya es parte de un cambio de moneda.'
  if (a.moneda === b.moneda) return 'Un cambio necesita una partida en pesos y otra en dólares.'
  if (a.tipo === b.tipo) return 'Una tiene que ser ingreso y la otra egreso.'
  return null
}

// ── Registros fuera de Caja (F-19) y "Registrar en Caja" (Fase 3b) ───────────

export interface RegistrosFueraDeCaja { cantidad: number; ars: number; usd: number; formulaId: string; leyenda: string }

/** "Registros fuera de Caja: 3 (USD 350,00 / ARS 70.000,00)". */
export function textoRegistrosFueraDeCaja(r: Pick<RegistrosFueraDeCaja, 'cantidad' | 'ars' | 'usd'>) {
  const f = formatters.USD
  return `Registros fuera de Caja: ${r.cantidad} (USD ${f.format(r.usd)} / ARS ${f.format(r.ars)})`
}

type PartidaRegistrable = { rubro: string; estado: string; movimientoCajaId?: string | null; fueraDeCaja?: boolean }

/** Por qué una partida no se puede registrar en Caja (null: se puede). Las mismas reglas que RegistrarEnCaja.MotivoNoAplica. */
export function motivoNoRegistrarEnCaja(p: PartidaRegistrable): string | null {
  if (p.rubro === 'CambioMoneda') return 'Una pata de cambio de moneda se registra con "Transferir" en Caja y después se concilia.'
  if (p.estado === 'Anulada') return 'La partida está anulada.'
  if (p.movimientoCajaId) return 'La partida ya está conciliada con un movimiento de Caja.'
  if (p.estado === 'Pendiente' || (p.estado === 'Realizada' && p.fueraDeCaja)) return null
  return 'Solo se registran en Caja las partidas pendientes o los registros fuera de Caja.'
}

/** Después de cargar una partida nueva: se ofrece registrarla en Caja si es un egreso pendiente con fecha de hoy o anterior. */
export function ofrecerRegistrarAhora(p: PartidaRegistrable & { tipo: string; fecha: string }, hoyIso: string) {
  return p.tipo === 'Egreso' && p.fecha <= hoyIso && motivoNoRegistrarEnCaja(p) === null
}

export interface RegistroCajaForm { cuentaCajaId: string | null; fecha: string; cotizacion: number | null }

/** Validación del diálogo "Registrar en Caja": caja elegida, fecha real no futura y cotización para cajas en pesos. */
export function validarRegistroCaja(form: RegistroCajaForm, hoyIso: string, monedaCaja: Moneda | null): Record<string, string> {
  const e: Record<string, string> = {}
  if (!form.cuentaCajaId) e.cuentaCajaId = 'Elegí la caja.'
  if (!form.fecha) e.fecha = 'Ingresá la fecha real.'
  else if (form.fecha > hoyIso) e.fecha = 'La fecha real no puede ser futura.'
  if (monedaCaja === 'ARS' && !(form.cotizacion && form.cotizacion > 0)) e.cotizacion = 'Ingresá la cotización (la caja es en pesos).'
  return e
}

/** Lo que pasa en Caja: "Se retiran US$ 450,00 de Efectivo dólares: el saldo de esa caja baja US$ 450,00." */
export function efectoEnCaja(p: { tipo: string; importe: number; moneda: Moneda }, caja: string) {
  const importe = formatMoneda(p.importe, p.moneda)
  return p.tipo === 'Ingreso'
    ? `Se ingresan ${importe} en ${caja}: el saldo de esa caja sube ${importe}.`
    : `Se retiran ${importe} de ${caja}: el saldo de esa caja baja ${importe}.`
}
