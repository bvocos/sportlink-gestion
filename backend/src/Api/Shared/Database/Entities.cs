using Api.Shared.Common;

namespace Api.Shared.Database;

public enum TipoCliente { Club, Particular, Empresa, Constructor, Revendedor, Otro }
public enum TipoDocumentoCliente { Dni, Cuit, Cuil }
public enum CondicionIvaCliente
{
    ConsumidorFinal, ResponsableInscripto, Monotributista, Exento,
    SujetoNoCategorizado, MonotributistaSocial, IvaNoAlcanzado
}
public enum FormaPago { Cuotas, Contado, Transferencia, Cheque, Otros }
public enum EstadoVenta { Confirmada, Futura, Entregada, Cancelada }
public enum EstadoCuota { Pendiente, Pagada, PagadaParcial, Vencida }
public enum TipoMovimiento { Ingreso, Retiro }
public enum TipoMovimientoStock { Ingreso, Ajuste, AjusteSalida, SalidaPorVenta }
public enum MonedaCaja { USD = 0, ARS = 1 }
public enum TipoCuentaCaja { Efectivo = 0, Banco = 1 }
public enum EstadoLoteStock { Disponible, Vendido }
public enum EstadoPresupuesto { Borrador, Enviado, Aceptado, Rechazado, Vencido }
public enum EstadoPedido { Abierto, Enviado, Recibido, Cancelado }
/// <summary>Comportamiento de un estado de seguimiento: Abierto sigue en seguimiento; Ganado y Perdido lo cierran.</summary>
public enum TipoEstadoSeguimiento { Abierto, Ganado, Perdido }
/// <summary>Sentido de una partida de contabilidad. Se deriva del rubro (ver <c>PartidaRules.TipoDe</c>).</summary>
public enum TipoPartida { Ingreso, Egreso }
/// <summary>Rubro de una partida prevista. Se guarda por nombre (string), nunca por número.</summary>
public enum RubroPartida
{
    Financiamiento, CobroVenta, VentaProyectada,
    GastoImportacion, SalidaBancaria, GastoOperativo, Impuesto, OtroEgreso,
    /// <summary>Una pata de un cambio de moneda (Fase 3a). Su Tipo se guarda explícito: no se deriva del rubro.</summary>
    CambioMoneda
}
/// <summary>"Vencida" no se guarda: es una Pendiente con fecha anterior a hoy.</summary>
public enum EstadoPartida { Pendiente, Realizada, Anulada }
public sealed class Deposito : AuditableEntity
{
    public Guid? SucursalId { get; set; }
    public Sucursal? Sucursal { get; set; }
    public string Nombre { get; set; } = "";
    public bool Activo { get; set; } = true;
    /// <summary>
    /// false = depósito "ficticio": sus ventas no mueven stock ni usan código de importación.
    /// Se configura por depósito; los existentes quedan en true.
    /// </summary>
    public bool ControlaStock { get; set; } = true;
    public List<Sucursal> Sucursales { get; set; } = [];
    public List<MovimientoStock> MovimientosStock { get; set; } = [];
    public List<TipoCespedDeposito> TiposCesped { get; set; } = [];
}

public sealed class Sucursal : AuditableEntity
{
    public string Nombre { get; set; } = "";
    public string? RazonSocial { get; set; }
    public string? Cuit { get; set; }
    public string? CondicionIva { get; set; }
    public string? DomicilioFiscal { get; set; }
    public string? Localidad { get; set; }
    public string? Telefono { get; set; }
    public string? Email { get; set; }
    public DateOnly? InicioActividades { get; set; }
    public string? IngresosBrutos { get; set; }
    public Guid DepositoPropioId { get; set; }
    public Deposito DepositoPropio { get; set; } = null!;
    public int? PuntoVentaAfip { get; set; }
    public bool UsaImportaciones { get; set; } = true;
    /// <summary>true = la sucursal trabaja con varias cajas (efectivo, bancos). false = solo las dos predeterminadas.</summary>
    public bool UsaCuentasCaja { get; set; }
    /// <summary>true = la sucursal usa el módulo de Pedidos (por ahora solo sin importaciones). Se activa a mano.</summary>
    public bool UsaPedidos { get; set; }
    /// <summary>true = muestra a quién recontactar a los 7 y 20 días de cada presupuesto. Se activa a mano.</summary>
    public bool UsaSeguimientoPresupuestos { get; set; }
    /// <summary>Presupuestos con Fecha igual o posterior entran al seguimiento. Se fija al activarlo por primera vez.</summary>
    public DateOnly? SeguimientoPresupuestosDesde { get; set; }
    /// <summary>true = la sucursal usa el módulo de Contabilidad (partidas previstas y flujo diario). Se activa a mano.</summary>
    public bool UsaContabilidad { get; set; }
    // Textos opcionales del PDF de presupuesto. null = se usa el texto estándar (ver PresupuestoPdf).
    public string? PresupuestoTextoFinanciacion { get; set; }
    public string? PresupuestoTextoEntrega { get; set; }
    public string? PresupuestoTextoGarantia { get; set; }
    public string? PresupuestoTextoValidez { get; set; }
    public bool Activo { get; set; } = true;
    public List<Usuario> Usuarios { get; set; } = [];
    public List<Deposito> Depositos { get; set; } = [];
    public SucursalLogo? Logo { get; set; }
}

public sealed class SucursalLogo
{
    public Guid SucursalId { get; set; }
    public Sucursal Sucursal { get; set; } = null!;
    public byte[] Contenido { get; set; } = [];
    public string ContentType { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class Usuario : AuditableEntity
{
    public string Nombre { get; set; } = "";
    public string NombreUsuario { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string Rol { get; set; } = "Usuario";
    public string PermisosJson { get; set; } = "[]";
    public bool Activo { get; set; } = true;
    public bool DebeCambiarPassword { get; set; } = true;
    public int IntentosFallidos { get; set; }
    public DateTimeOffset? BloqueadoHasta { get; set; }
    public Guid? SucursalId { get; set; }
    public Sucursal? Sucursal { get; set; }
}
public sealed class RegistroAuditoria
{
    public long Id { get; set; }
    public Guid? SucursalId { get; set; }
    public DateTimeOffset FechaHora { get; set; }
    public Guid? UsuarioId { get; set; }
    public string Usuario { get; set; } = "sistema";
    public string Modulo { get; set; } = "";
    public string Accion { get; set; } = "";
    public string Entidad { get; set; } = "";
    public string EntidadId { get; set; } = "";
    public string DetalleJson { get; set; } = "{}";
}

public sealed class Cliente : AuditableEntity, ISucursalScoped
{
    public Guid SucursalId { get; set; } public Sucursal Sucursal { get; set; } = null!;
    public string Nombre { get; set; } = ""; public string Apellido { get; set; } = "";
    public string Telefono { get; set; } = ""; public string? Correo { get; set; }
    public string Localidad { get; set; } = ""; public string Provincia { get; set; } = "";
    public string? LocalidadId { get; set; } public string? ProvinciaId { get; set; }
    public TipoCliente Tipo { get; set; } public DateOnly FechaPrimerContacto { get; set; } public string? Observaciones { get; set; }
    public string? RazonSocial { get; set; }
    public TipoDocumentoCliente? TipoDocumento { get; set; }
    public string? NumeroDocumento { get; set; }
    public CondicionIvaCliente? CondicionIva { get; set; }
    public string? Domicilio { get; set; }
    public string? CodigoPostal { get; set; }
}
public sealed class TipoCesped : AuditableEntity { public Guid DepositoId { get; set; } public Deposito Deposito { get; set; } = null!; public List<TipoCespedDeposito> Depositos { get; set; } = []; public string Nombre { get; set; } = ""; public string? Descripcion { get; set; } public string? DescripcionPresupuesto { get; set; } public string? EspecificacionesPresupuesto { get; set; } public string? FichaTecnicaUrl { get; set; } public decimal PrecioVentaM2 { get; set; } public decimal PrecioContadoM2 { get; set; } public decimal PrecioFinanciadoM2 { get; set; } public decimal CostoM2 { get; set; } public string ColoresJson { get; set; } = "[]"; public bool ControlPorLotes { get; set; } public bool EsImportado { get; set; } public bool Activo { get; set; } = true; }
public sealed class TipoCespedDeposito
{
    public Guid TipoCespedId { get; set; }
    public TipoCesped TipoCesped { get; set; } = null!;
    public Guid DepositoId { get; set; }
    public Deposito Deposito { get; set; } = null!;
}
public sealed class AlicuotaIva : AuditableEntity { public string Nombre { get; set; } = ""; public decimal Porcentaje { get; set; } }
public sealed class Configuracion : AuditableEntity { public string Clave { get; set; } = ""; public decimal ValorDecimal { get; set; } }
public sealed class Venta : AuditableEntity, ISucursalScoped
{
    public Guid SucursalId { get; set; } public Sucursal Sucursal { get; set; } = null!;
    public Guid DepositoId { get; set; } public Deposito Deposito { get; set; } = null!;
    public Guid ClienteId { get; set; } public Cliente Cliente { get; set; } = null!;
    public Guid TipoCespedId { get; set; } public TipoCesped TipoCesped { get; set; } = null!;
    public Guid AlicuotaIvaId { get; set; } public AlicuotaIva AlicuotaIva { get; set; } = null!;
    public string? Color { get; set; }
    public string? LineasJson { get; set; }
    public DateOnly FechaVenta { get; set; } public DateOnly? FechaEntregaEstimada { get; set; }
    public decimal CantidadM2 { get; set; } public decimal PrecioUnitario { get; set; } public decimal PrecioTotal { get; set; }
    public decimal MontoEntrega { get; set; }
    public MonedaCaja MonedaEntrega { get; set; } = MonedaCaja.USD;
    public decimal? CotizacionEntrega { get; set; }
    public decimal? CotizacionVenta { get; set; }
    public bool SeguimientoSaldo { get; set; }
    /// <summary>
    /// Foto de Deposito.ControlaStock al crear la venta: editar, cancelar o eliminar se rige por este valor,
    /// no por la configuración actual del depósito.
    /// </summary>
    public bool MueveStock { get; set; } = true;
    /// <summary>Caja donde ingresó la entrega inicial; se conserva al editar la venta.</summary>
    public Guid? CuentaCajaEntregaId { get; set; }
    public decimal CostoCompraUnitario { get; set; } public decimal CostoCompraTotal { get; set; }
    public decimal CostoEnvio { get; set; } public decimal OtrosCostos { get; set; } public decimal Iva { get; set; }
    public decimal GananciaBruta { get; set; } public decimal GananciaNeta { get; set; } public decimal Margen { get; set; }
    public FormaPago FormaPago { get; set; } public int? CantidadCuotas { get; set; } public EstadoVenta Estado { get; set; }
    public string? Observaciones { get; set; } public List<Cuota> Cuotas { get; set; } = [];
    public List<Remito> Remitos { get; set; } = [];
    public List<CobroVenta> Cobros { get; set; } = [];
}
public sealed class CobroVenta : AuditableEntity, ISucursalScoped
{
    public Guid SucursalId { get; set; } public Sucursal Sucursal { get; set; } = null!;
    public Guid VentaId { get; set; } public Venta Venta { get; set; } = null!;
    public DateOnly FechaCobro { get; set; }
    public decimal ImporteUsd { get; set; }
    public MonedaCaja MonedaCobro { get; set; } = MonedaCaja.USD;
    public decimal ImporteMonedaCobro { get; set; }
    public decimal? Cotizacion { get; set; }
    public string MedioPago { get; set; } = "";
    public string? Observaciones { get; set; }
    public Guid? CuentaCajaId { get; set; }
    public Guid? MovimientoCajaId { get; set; }
    public int NumeroRecibo { get; set; }
    public bool Anulado { get; set; }
    public string? AnuladoPor { get; set; }
    public DateTimeOffset? AnuladoAt { get; set; }
    public string? MotivoAnulacion { get; set; }
    public Guid? MovimientoAnulacionId { get; set; }
}
public sealed class Remito : AuditableEntity, ISucursalScoped
{
    public Guid SucursalId { get; set; } public Sucursal Sucursal { get; set; } = null!;
    public Guid VentaId { get; set; } public Venta Venta { get; set; } = null!;
    public int Numero { get; set; }
    public DateOnly Fecha { get; set; } = FechaArgentina.Hoy();
    public string ReceptorNombre { get; set; } = "";
    public string? ReceptorDomicilio { get; set; }
    public string? ReceptorLocalidad { get; set; }
    public string? ReceptorProvincia { get; set; }
    public string? ReceptorTelefono { get; set; }
    public string? ReceptorCuit { get; set; }
    public string? ReceptorCondicionIva { get; set; }
    public string? Observaciones { get; set; }
    public string LineasJson { get; set; } = "[]";
}
public sealed class Cuota : AuditableEntity, ISucursalScoped
{
    public Guid SucursalId { get; set; } public Sucursal Sucursal { get; set; } = null!;
    public Guid DepositoId { get; set; } public Deposito Deposito { get; set; } = null!;
    public Guid VentaId { get; set; } public Venta Venta { get; set; } = null!; public Guid ClienteId { get; set; }
    public int Numero { get; set; } public DateOnly FechaVencimiento { get; set; } public DateOnly? FechaPago { get; set; }
    public decimal ImportePactado { get; set; } public decimal ImportePagado { get; set; } public string? MedioPago { get; set; }
    public EstadoCuota Estado { get; set; }
}
public sealed class MovimientoCaja : AuditableEntity, ISucursalScoped
{
    public Guid SucursalId { get; set; } public Sucursal Sucursal { get; set; } = null!;
    public TipoMovimiento Tipo { get; set; } public DateTimeOffset Fecha { get; set; } public decimal Monto { get; set; }
    public int? NumeroRecibo { get; set; }
    public MonedaCaja MonedaCobro { get; set; } = MonedaCaja.USD;
    public decimal ImporteMonedaCobro { get; set; }
    public decimal? CotizacionAplicada { get; set; }
    public string Concepto { get; set; } = ""; public string Usuario { get; set; } = "sistema"; public Guid? VentaId { get; set; } public Guid? CuotaId { get; set; }
    public Guid? CobroVentaId { get; set; }
    public Guid CuentaCajaId { get; set; } public CuentaCaja? CuentaCaja { get; set; }
    /// <summary>Agrupa las dos patas (retiro en origen, ingreso en destino) de una transferencia entre cajas.</summary>
    public Guid? TransferenciaCajaId { get; set; }
    /// <summary>
    /// Agrupa las partes (una por caja) de un mismo acto de cobro: entrega inicial, cobro de saldo o pago de cuota.
    /// null en datos anteriores a los cobros divididos (un solo movimiento por acto).
    /// </summary>
    public Guid? GrupoPagoId { get; set; }
}
/// <summary>
/// Caja de una sucursal con moneda fija (efectivo o banco). Cada sucursal tiene dos predeterminadas
/// ("Efectivo dólares" y "Efectivo pesos"), que son las únicas que se usan si la sucursal no trabaja con varias cajas.
/// </summary>
public sealed class CuentaCaja : AuditableEntity, ISucursalScoped
{
    public Guid SucursalId { get; set; } public Sucursal Sucursal { get; set; } = null!;
    public string Nombre { get; set; } = "";
    public MonedaCaja Moneda { get; set; }
    public TipoCuentaCaja Tipo { get; set; }
    public bool Activa { get; set; } = true;
    public bool EsPredeterminada { get; set; }
    public int Orden { get; set; }
}
public sealed class Gasto : AuditableEntity, ISucursalScoped
{
    public Guid SucursalId { get; set; } public Sucursal Sucursal { get; set; } = null!;
    public DateOnly Fecha { get; set; } public string Categoria { get; set; } = ""; public string Descripcion { get; set; } = "";
    public decimal Importe { get; set; } public string? Observaciones { get; set; }
}
public sealed class MovimientoStock : AuditableEntity
{
    public Guid DepositoId { get; set; }
    public Deposito Deposito { get; set; } = null!;
    public Guid TipoCespedId { get; set; }
    public TipoCesped TipoCesped { get; set; } = null!;
    public TipoMovimientoStock Tipo { get; set; }
    public decimal CantidadM2 { get; set; }
    public DateTime Fecha { get; set; }
    public string Usuario { get; set; } = "sistema";
    public string? Observaciones { get; set; }
    public Guid? VentaId { get; set; }
    public Venta? Venta { get; set; }
    public Guid? ImportacionId { get; set; }
    public Importacion? Importacion { get; set; }
    public string? Color { get; set; }
    /// <summary>Pedido del que proviene el ingreso (recepción de pedido). null para el resto de los movimientos.</summary>
    public Guid? PedidoId { get; set; }
    public Pedido? Pedido { get; set; }
}
/// <summary>Pedido de mercadería al proveedor. Se recibe una sola vez e ingresa stock por producto y color.</summary>
public sealed class Pedido : AuditableEntity, ISucursalScoped
{
    public const string ProveedorPorDefecto = "Sportlink";
    public Guid SucursalId { get; set; } public Sucursal Sucursal { get; set; } = null!;
    public int Numero { get; set; }
    public DateOnly Fecha { get; set; }
    public string Proveedor { get; set; } = ProveedorPorDefecto;
    public string? Observaciones { get; set; }
    public EstadoPedido Estado { get; set; } = EstadoPedido.Abierto;
    public Guid? DepositoRecepcionId { get; set; } public Deposito? DepositoRecepcion { get; set; }
    public DateTimeOffset? FechaEnvio { get; set; }
    public DateTimeOffset? FechaRecepcion { get; set; }
    public string? MotivoCancelacion { get; set; }
    public List<PedidoLinea> Lineas { get; set; } = [];
}
public sealed class PedidoLinea : AuditableEntity
{
    public Guid PedidoId { get; set; } public Pedido Pedido { get; set; } = null!;
    public Guid TipoCespedId { get; set; } public TipoCesped TipoCesped { get; set; } = null!;
    public string? Color { get; set; }
    public decimal CantidadPedidaM2 { get; set; }
    /// <summary>null hasta recibir el pedido; 0 si no llegó.</summary>
    public decimal? CantidadRecibidaM2 { get; set; }
    public string? Nota { get; set; }
    public int Orden { get; set; }
}
public sealed class LoteStock : AuditableEntity
{
    public Guid TipoCespedId { get; set; }
    public TipoCesped TipoCesped { get; set; } = null!;
    public Guid DepositoId { get; set; }
    public Deposito Deposito { get; set; } = null!;
    public string? Color { get; set; }
    public DateTime FechaIngreso { get; set; }
    public string Usuario { get; set; } = "sistema";
    public string? Observaciones { get; set; }
    public Guid? VentaId { get; set; }
    public Venta? Venta { get; set; }
    public Guid? ImportacionId { get; set; }
    public Importacion? Importacion { get; set; }
    public EstadoLoteStock Estado { get; set; } = EstadoLoteStock.Disponible;
    public List<Rollo> Rollos { get; set; } = [];
}
public sealed class Importacion : AuditableEntity, ISucursalScoped
{
    public Guid SucursalId { get; set; }
    public Sucursal Sucursal { get; set; } = null!;
    public string Codigo { get; set; } = "";
    public string? NumeroDespacho { get; set; }
    public DateOnly Fecha { get; set; }
    public string? Observaciones { get; set; }
    public List<MovimientoStock> Movimientos { get; set; } = [];
    public List<LoteStock> Lotes { get; set; } = [];
}
public sealed class Rollo : AuditableEntity
{
    public Guid LoteStockId { get; set; }
    public LoteStock LoteStock { get; set; } = null!;
    public char Posicion { get; set; }
    public string CodigoBarra { get; set; } = "";
    public decimal CantidadM2 { get; set; }
}
public sealed class Presupuesto : AuditableEntity, ISucursalScoped
{
    public Guid SucursalId { get; set; } public Sucursal Sucursal { get; set; } = null!;
    public Guid DepositoId { get; set; } public Deposito Deposito { get; set; } = null!;
    public int Numero { get; set; }
    public Guid ClienteId { get; set; } public Cliente Cliente { get; set; } = null!;
    public DateOnly Fecha { get; set; } public DateOnly ValidezHasta { get; set; }
    public EstadoPresupuesto Estado { get; set; } = EstadoPresupuesto.Borrador;
    public decimal DescuentoContadoPorcentaje { get; set; }
    public decimal IvaContadoPorcentaje { get; set; } = 10.5m;
    public decimal IvaFinanciadoPorcentaje { get; set; } = 21m;
    public decimal EntregaFinanciada { get; set; }
    public string? Observaciones { get; set; }
    public List<PresupuestoLinea> Lineas { get; set; } = [];
}
/// <summary>Estado de seguimiento comercial de presupuestos, configurable por sucursal.</summary>
public sealed class EstadoSeguimiento : AuditableEntity, ISucursalScoped
{
    public Guid SucursalId { get; set; } public Sucursal Sucursal { get; set; } = null!;
    public string Nombre { get; set; } = "";
    public TipoEstadoSeguimiento Tipo { get; set; }
    public int Orden { get; set; }
    public bool Activo { get; set; } = true;
    /// <summary>Estados iniciales: se pueden renombrar y desactivar, pero no cambiar su tipo.</summary>
    public bool EsDelSistema { get; set; }
}
/// <summary>Contacto con el cliente por un presupuesto. No se edita ni se borra.</summary>
public sealed class PresupuestoContacto : AuditableEntity
{
    public Guid PresupuestoId { get; set; } public Presupuesto Presupuesto { get; set; } = null!;
    public Guid EstadoSeguimientoId { get; set; } public EstadoSeguimiento EstadoSeguimiento { get; set; } = null!;
    /// <summary>Fecha argentina del registro.</summary>
    public DateOnly Fecha { get; set; }
    public DateTimeOffset FechaHora { get; set; }
    public string Usuario { get; set; } = "sistema";
    public string? Nota { get; set; }
    /// <summary>Solo para estados de tipo Abierto.</summary>
    public DateOnly? ProximoContacto { get; set; }
}
/// <summary>
/// Contabilidad: ingreso o egreso previsto que no está (todavía) en Caja. Lo real sale siempre de MovimientoCaja;
/// una partida pasa a Realizada solo al vincularla (conciliarla) con un movimiento real de Caja.
/// Los vínculos a venta, cuota, importación y cliente son de referencia (ON DELETE SET NULL, sin cascada):
/// editar o borrar una venta no se bloquea por una partida.
/// </summary>
public sealed class Partida : AuditableEntity, ISucursalScoped
{
    public Guid SucursalId { get; set; } public Sucursal Sucursal { get; set; } = null!;
    public RubroPartida Rubro { get; set; }
    /// <summary>Derivado del rubro (F-04), salvo en las patas de un cambio de moneda, donde se guarda explícito.</summary>
    public TipoPartida Tipo { get; set; }
    /// <summary>Fecha prevista.</summary>
    public DateOnly Fecha { get; set; }
    public string Concepto { get; set; } = "";
    public string? Detalle { get; set; }
    public string? Nota { get; set; }
    public MonedaCaja Moneda { get; set; }
    /// <summary>Importe (&gt; 0) en la moneda de la partida.</summary>
    public decimal Importe { get; set; }
    public decimal? Cotizacion { get; set; }
    /// <summary>Informativo: USD = Importe; ARS = Importe / Cotizacion; null sin cotización. No interviene en el flujo.</summary>
    public decimal? ImporteUsd { get; set; }
    public EstadoPartida Estado { get; set; } = EstadoPartida.Pendiente;
    /// <summary>Conciliación: movimiento real de Caja que representa a la partida (uno a uno).</summary>
    public Guid? MovimientoCajaId { get; set; }
    /// <summary>Fecha (argentina) del movimiento conciliado.</summary>
    public DateOnly? FechaReal { get; set; }
    public Guid? VentaId { get; set; }
    public Guid? CuotaId { get; set; }
    public Guid? ImportacionId { get; set; }
    public Guid? ClienteId { get; set; }
    /// <summary>Informativo (Fase 3a), en USD como la planilla: importe de la venta en un cobro con comisión. Solo CobroVenta y VentaProyectada.</summary>
    public decimal? ImporteVenta { get; set; }
    /// <summary>Informativo, en USD: venta − pagado al proveedor (Ventas confirmadas!Comision). No cambia el flujo.</summary>
    public decimal? Comision { get; set; }
    /// <summary>Las dos patas de un cambio de moneda comparten este id (rubro CambioMoneda).</summary>
    public Guid? GrupoCambioId { get; set; }
    /// <summary>
    /// Registro histórico de un hecho que ocurrió pero nunca pasó por Caja (Fase 3b): Realizada, sin movimiento y
    /// fuera del flujo (ni real ni previsto, no vence). Conciliarla o registrarla en Caja lo apaga.
    /// </summary>
    public bool FueraDeCaja { get; set; }
    /// <summary>Clave del importador de la planilla (Fase 2). Única por sucursal.</summary>
    public string? ExternalKey { get; set; }
}
/// <summary>Configuración de Contabilidad de una sucursal (una fila por sucursal).</summary>
public sealed class SucursalContabilidadConfig : AuditableEntity, ISucursalScoped
{
    public Guid SucursalId { get; set; } public Sucursal Sucursal { get; set; } = null!;
    /// <summary>Saldo mínimo de caja en pesos; null = el estado MÍNIMO no aplica a pesos.</summary>
    public decimal? MinimoCajaArs { get; set; }
    /// <summary>Saldo mínimo de caja en dólares; null = el estado MÍNIMO no aplica a dólares.</summary>
    public decimal? MinimoCajaUsd { get; set; }
}
public sealed class PresupuestoLinea : AuditableEntity
{
    public Guid PresupuestoId { get; set; } public Presupuesto Presupuesto { get; set; } = null!;
    public Guid? TipoCespedId { get; set; }
    public string Producto { get; set; } = ""; public string? Descripcion { get; set; } public string? DescripcionPresupuesto { get; set; } public string? EspecificacionesPresupuesto { get; set; } public string? FichaTecnicaUrl { get; set; } public string? Color { get; set; }
    public decimal CantidadM2 { get; set; }
    public decimal PrecioContadoM2 { get; set; } public decimal PrecioFinanciadoM2 { get; set; }
    public decimal TotalContado { get; set; } public decimal TotalFinanciado { get; set; }
}
