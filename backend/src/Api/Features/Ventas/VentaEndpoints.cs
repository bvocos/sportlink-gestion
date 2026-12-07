using Api.Shared.Common;
using Api.Shared.Database;
using Api.Features.Auth;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using System.Data;
using System.Security.Claims;
using System.Text.Json;

namespace Api.Features.Ventas;

public record VentaLineaCommand(Guid TipoCespedId, string? Color, decimal CantidadM2,
    decimal PrecioCompraM2, decimal PrecioVentaM2, decimal Total, Guid? LoteStockId = null, Guid? ImportacionId = null);
public record VentaLineaDto(Guid TipoCespedId, string? Color, decimal CantidadM2,
    decimal? PrecioCompraM2, decimal? PrecioVentaM2, decimal? Total, Guid? LoteStockId, Guid? ImportacionId = null);

public record RegistrarVentaCommand(Guid ClienteId, DateOnly FechaVenta, Guid TipoCespedId, decimal CantidadM2,
    decimal PrecioUnitario, decimal PrecioTotal, decimal MontoEntrega, FormaPago FormaPago, int? CantidadCuotas, EstadoVenta Estado,
    DateOnly? FechaEntregaEstimada, string? Observaciones, decimal CostoCompraUnitario,
    decimal CostoEnvio, decimal OtrosCostos, Guid AlicuotaIvaId, string? Color = null,
    List<VentaLineaCommand>? Lineas = null, Guid? SucursalId = null, Guid DepositoId = default,
    MonedaCaja? MonedaEntrega = null, decimal? CotizacionEntrega = null,
    decimal? CotizacionVenta = null, Guid? CuentaCajaEntregaId = null,
    IReadOnlyList<PagoParteRequest>? PagosEntrega = null) : IRequest<VentaDto>;

/// <summary>Parte de un cobro (entrega o cobro de saldo) tal como la ve el frontend.</summary>
public record PagoParteDto(Guid CuentaCajaId, string? CuentaNombre, MonedaCaja Moneda, decimal ImporteUsd, decimal ImporteMoneda, decimal? Cotizacion);

public record VentaDto(Guid Id, Guid SucursalId, Guid DepositoId, Guid ClienteId, string Cliente, Guid TipoCespedId, string TipoCesped,
    Guid AlicuotaIvaId, DateOnly FechaVenta, decimal CantidadM2, decimal? PrecioUnitario, decimal? PrecioTotal, decimal? MontoEntrega,
    decimal? CostoCompraUnitario, decimal? CostoEnvio, decimal? OtrosCostos, FormaPago FormaPago,
    int? CantidadCuotas, EstadoVenta Estado, decimal? GananciaBruta, decimal? GananciaNeta, decimal? Margen,
    DateOnly? FechaEntregaEstimada, string? Observaciones, string? Color, List<VentaLineaDto> Lineas,
    MonedaCaja MonedaEntrega = MonedaCaja.USD, decimal? CotizacionEntrega = null,
    bool SeguimientoSaldo = false, decimal? CobradoUsd = null, decimal? SaldoUsd = null,
    decimal? CotizacionVenta = null, bool MueveStock = true, Guid? CuentaCajaEntregaId = null,
    List<PagoParteDto>? PartesEntrega = null);

public sealed class RegistrarVentaValidator : AbstractValidator<RegistrarVentaCommand>
{
    public RegistrarVentaValidator()
    {
        RuleFor(x => x.ClienteId).NotEmpty();
        RuleFor(x => x.TipoCespedId).NotEmpty();
        RuleFor(x => x.AlicuotaIvaId).NotEmpty();
        RuleFor(x => x.DepositoId).NotEmpty().WithMessage("Seleccioná el depósito del que sale el stock.");
        RuleFor(x => x.CantidadM2).GreaterThan(0);
        RuleFor(x => x.PrecioUnitario).GreaterThan(0);
        RuleFor(x => x.PrecioTotal).GreaterThan(0)
            .WithMessage("El importe final de la venta debe ser mayor que cero.");
        RuleFor(x => x.MontoEntrega).GreaterThanOrEqualTo(0)
            .LessThanOrEqualTo(x => x.PrecioTotal)
            .WithMessage("La entrega no puede ser negativa ni superar el total de la venta.");
        RuleFor(x => x.MontoEntrega).LessThan(x => x.PrecioTotal)
            .When(x => x.FormaPago == FormaPago.Cuotas)
            .WithMessage("En una venta en cuotas la entrega debe ser menor al total para que exista saldo a financiar.");
        RuleFor(x => x.CostoCompraUnitario).GreaterThan(0)
            .WithMessage("Ingresá el costo de compra por m² correspondiente a la venta.");
        RuleFor(x => x.CostoEnvio).GreaterThanOrEqualTo(0);
        RuleFor(x => x.OtrosCostos).GreaterThanOrEqualTo(0);
        RuleFor(x => x.CantidadCuotas).NotNull().InclusiveBetween(1, 60).When(x => x.FormaPago == FormaPago.Cuotas);
        RuleFor(x => x.FechaEntregaEstimada).NotNull().When(x => x.Estado == EstadoVenta.Futura);
        RuleFor(x => x.CotizacionEntrega).NotNull().GreaterThan(0)
            .When(x => x.MonedaEntrega == MonedaCaja.ARS)
            .WithMessage(MonedaCajaService.CotizacionRequerida);
        RuleFor(x => x.CotizacionVenta).GreaterThan(0).When(x => x.CotizacionVenta.HasValue);
        RuleForEach(x => x.Lineas).ChildRules(linea =>
        {
            linea.RuleFor(x => x.TipoCespedId).NotEmpty();
            linea.RuleFor(x => x.CantidadM2).GreaterThan(0);
            linea.RuleFor(x => x.PrecioCompraM2).GreaterThan(0);
            linea.RuleFor(x => x.PrecioVentaM2).GreaterThan(0);
            linea.RuleFor(x => x.Total).GreaterThan(0);
        });
    }
}

internal sealed class StockInsuficienteException(string producto, decimal faltante, string? codigoImportacion = null, string? color = null) : Exception
{
    public string Producto { get; } = producto;
    public decimal Faltante { get; } = faltante;
    public string? CodigoImportacion { get; } = codigoImportacion;
    public string? Color { get; } = color;
}

internal sealed class VentaScopeException(string message) : Exception(message);
internal sealed class LoteNoDisponibleException(string message) : Exception(message);

public sealed class RegistrarVentaHandler(AppDbContext db, IHttpContextAccessor httpContextAccessor) : IRequestHandler<RegistrarVentaCommand, VentaDto>
{
    public async Task<VentaDto> Handle(RegistrarVentaCommand request, CancellationToken ct)
    {
        var currentUser = httpContextAccessor.HttpContext?.User ?? new ClaimsPrincipal();
        var sucursalId = currentUser.SucursalId();
        if (!sucursalId.HasValue)
            throw new VentaScopeException("Seleccioná la sucursal a la que pertenece la venta.");
        if (!await db.Sucursales.AnyAsync(x => x.Id == sucursalId.Value && x.Activo, ct))
            throw new VentaScopeException("La sucursal seleccionada no existe o está inactiva.");
        if (!await SucursalDepositoService.CanUseDeposit(currentUser, db, request.DepositoId, ct))
            throw new VentaScopeException("El depósito seleccionado no pertenece a la sucursal activa.");
        request = request with { SucursalId = sucursalId };
        List<ParteResuelta>? partesEntrega;
        (request, partesEntrega) = await VentaService.ResolverEntrega(db, sucursalId.Value, request, null, [], ct);
        request = await VentaService.NormalizeLines(db, request, ct);
        // Foto de la configuración del depósito al crear: define si esta venta mueve stock para siempre.
        var mueveStock = await SucursalConfigService.ControlaStock(db, request.DepositoId, ct);
        var usaImportaciones = mueveStock && await SucursalConfigService.UsaImportaciones(db, request.DepositoId, ct);
        await VentaService.ValidateProductsScope(db, request.DepositoId, VentaService.StockLines(request), mueveStock, requireActive: true, ct);
        if (mueveStock)
        {
            await VentaService.ValidateImportations(db, VentaService.StockLines(request), usaImportaciones, ct);
            if (usaImportaciones) await VentaService.ValidateImportCodeRequired(db, VentaService.StockLines(request), null, ct);
        }
        else
        {
            VentaService.ValidateNoImportCodes(VentaService.StockLines(request));
            request = VentaService.WithoutLots(request);
        }
        var (cliente, tipo, alicuota) = await VentaService.GetReferences(db, request, ct);
        request = VentaService.NormalizeColor(request, tipo);
        var strategy = db.Database.CreateExecutionStrategy();
        var venta = new Venta();
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            if (mueveStock) request = await VentaService.ResolveControlledLots(db, request, null, venta.Id, ct);
            VentaService.Apply(venta, request, alicuota.Porcentaje);
            venta.MueveStock = mueveStock;
            venta.SeguimientoSaldo = request.FormaPago != FormaPago.Cuotas;
            var stockLines = VentaService.StockLines(request);
            var consumeStock = mueveStock && VentaService.ShouldConsumeStock(request.Estado);
            if (consumeStock)
                await VentaService.ValidateStock(db, request.DepositoId, stockLines, usaImportaciones, ct);
            db.Ventas.Add(venta);
            VentaService.CreateInstallments(venta, request);
            if (consumeStock)
                db.MovimientosStock.AddRange(VentaService.CreateStockMovements(venta, stockLines,
                    currentUser.Identity?.Name ?? currentUser.FindFirstValue("usuario") ?? "sistema", usaImportaciones));
            await db.SaveChangesAsync(ct); // La venta debe existir antes de referenciarla desde Caja.

            if (request.MontoEntrega > 0 && partesEntrega is { Count: > 0 })
            {
                db.MovimientosCaja.AddRange(VentaService.CreateCashMovements(venta, partesEntrega));
                await db.SaveChangesAsync(ct);
            }

            await transaction.CommitAsync(ct);
        });
        return VentaService.ToDto(venta, cliente, tipo);
    }
}

internal static class VentaService
{
    /// <summary>
    /// Caja de la entrega inicial. Sin caja en el request: se conserva la caja actual de la venta si coincide con la moneda
    /// pedida; si no, la predeterminada de esa moneda. La moneda y la cotización quedan coherentes con la caja.
    /// </summary>
    public static async Task<RegistrarVentaCommand> ResolverCajaEntrega(AppDbContext db, Guid sucursalId,
        RegistrarVentaCommand request, Guid? cajaActual, CancellationToken ct)
    {
        if (request.MontoEntrega <= 0)
            return request with { CuentaCajaEntregaId = null, MonedaEntrega = request.MonedaEntrega ?? MonedaCaja.USD };
        CuentaCaja cuenta;
        var conservada = cajaActual.HasValue && (!request.CuentaCajaEntregaId.HasValue || request.CuentaCajaEntregaId == cajaActual)
            ? await db.CuentasCaja.IgnoreQueryFilters().AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == cajaActual!.Value && x.SucursalId == sucursalId, ct)
            : null;
        if (conservada is not null && (request.CuentaCajaEntregaId.HasValue || request.MonedaEntrega is null || request.MonedaEntrega == conservada.Moneda))
        {
            if (request.MonedaEntrega.HasValue && request.MonedaEntrega != conservada.Moneda)
                throw Invalid(nameof(RegistrarVentaCommand.CuentaCajaEntregaId), CuentasCajaService.MonedaContradice(conservada.Moneda));
            cuenta = conservada;
        }
        else
        {
            var resuelta = await CuentasCajaService.ResolverCaja(db, sucursalId, request.CuentaCajaEntregaId, request.MonedaEntrega, ct);
            if (resuelta.Error is not null) throw Invalid(nameof(RegistrarVentaCommand.CuentaCajaEntregaId), resuelta.Error);
            cuenta = resuelta.Cuenta!;
            if (db.Entry(cuenta).State == EntityState.Added) await db.SaveChangesAsync(ct);
        }
        var currencyError = MonedaCajaService.Validate(cuenta.Moneda, request.CotizacionEntrega);
        if (currencyError is not null) throw Invalid(nameof(RegistrarVentaCommand.CotizacionEntrega), currencyError);
        return request with
        {
            CuentaCajaEntregaId = cuenta.Id, MonedaEntrega = cuenta.Moneda,
            CotizacionEntrega = cuenta.Moneda == MonedaCaja.ARS ? request.CotizacionEntrega : null
        };
    }

    internal const string EntregaDivididaSinCajas = "Indicá en qué cajas se cobra la entrega.";

    /// <summary>
    /// Partes de la entrega inicial. Devuelve null cuando hay que conservar los movimientos actuales
    /// (entrega ya dividida, sin PagosEntrega y sin cambio de monto).
    /// Con PagosEntrega: validador de partes sobre MontoEntrega. Sin PagosEntrega: una sola caja (Fase 1).
    /// </summary>
    public static async Task<(RegistrarVentaCommand Request, List<ParteResuelta>? Partes)> ResolverEntrega(AppDbContext db,
        Guid sucursalId, RegistrarVentaCommand request, Venta? actual, IReadOnlyList<MovimientoCaja> entregaActual, CancellationToken ct)
    {
        if (request.MontoEntrega <= 0)
            return (await ResolverCajaEntrega(db, sucursalId, request, null, ct), []);
        if (request.PagosEntrega is { Count: > 0 } pagos)
        {
            var r = await CuentasCajaService.ResolverPartes(db, sucursalId, pagos, request.MontoEntrega, request.CotizacionEntrega, ct);
            if (r.Error is not null)
                throw Invalid(r.Campo == "cotizacion" ? nameof(RegistrarVentaCommand.CotizacionEntrega) : nameof(RegistrarVentaCommand.PagosEntrega), r.Error);
            await CuentasCajaService.GuardarCajasNuevas(db, r.Partes, ct);
            var una = r.Partes.Count == 1 ? r.Partes[0].Cuenta : null;
            return (request with
            {
                // Varias partes: la caja de la venta queda vacía y las partes son los ingresos de la entrega.
                CuentaCajaEntregaId = una?.Id,
                MonedaEntrega = r.Partes.Any(x => x.Cuenta.Moneda == MonedaCaja.ARS) ? MonedaCaja.ARS : MonedaCaja.USD,
                CotizacionEntrega = r.Cotizacion
            }, r.Partes.ToList());
        }
        // Entrega dividida y sin caja elegida: se conserva (o se pide indicar las cajas si cambió el monto).
        if (actual is not null && entregaActual.Count > 1 && request.CuentaCajaEntregaId is null)
        {
            if (request.MontoEntrega != actual.MontoEntrega) throw Invalid(nameof(RegistrarVentaCommand.PagosEntrega), EntregaDivididaSinCajas);
            return (request with { CuentaCajaEntregaId = null, MonedaEntrega = actual.MonedaEntrega, CotizacionEntrega = actual.CotizacionEntrega }, null);
        }
        request = await ResolverCajaEntrega(db, sucursalId, request, actual?.CuentaCajaEntregaId, ct);
        var cuenta = await db.CuentasCaja.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == request.CuentaCajaEntregaId, ct);
        return (request, [CuentasCajaService.UnaParte(cuenta, request.MontoEntrega, request.CotizacionEntrega)]);
    }

    /// <summary>Partes de un acto de cobro a partir de sus ingresos de caja, con el nombre de cada caja.</summary>
    public static async Task<List<PagoParteDto>> Partes(AppDbContext db, Guid sucursalId, IEnumerable<MovimientoCaja> ingresos, CancellationToken ct)
    {
        var nombres = await db.CuentasCaja.IgnoreQueryFilters().AsNoTracking().Where(x => x.SucursalId == sucursalId)
            .ToDictionaryAsync(x => x.Id, x => x.Nombre, ct);
        return ingresos.Select(x => new PagoParteDto(x.CuentaCajaId, nombres.GetValueOrDefault(x.CuentaCajaId), x.MonedaCobro,
            x.Monto, x.ImporteMonedaCobro, x.CotizacionAplicada)).ToList();
    }

    /// <summary>Los ingresos de la entrega: los de la venta sin cuota ni cobro.</summary>
    public static Task<List<MovimientoCaja>> EntregaActual(AppDbContext db, Guid ventaId, CancellationToken ct) =>
        db.MovimientosCaja.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.VentaId == ventaId && x.CuotaId == null && x.CobroVentaId == null && x.Tipo == TipoMovimiento.Ingreso)
            .OrderBy(x => x.Fecha).ToListAsync(ct);

    /// <summary>¿Las partes pedidas son las mismas que las de la entrega guardada (misma caja e importe)?</summary>
    public static bool MismasPartes(IReadOnlyList<MovimientoCaja> actuales, IReadOnlyList<ParteResuelta>? pedidas) =>
        pedidas is null || actuales.Select(x => (x.CuentaCajaId, x.Monto)).OrderBy(x => x.CuentaCajaId)
            .SequenceEqual(pedidas.Select(x => (x.Cuenta.Id, x.ImporteUsd)).OrderBy(x => x.Item1));

    private static ValidationException Invalid(string property, string message) =>
        new([new FluentValidation.Results.ValidationFailure(property, message)]);

    internal static bool ShouldConsumeStock(EstadoVenta estado) => estado != EstadoVenta.Cancelada;
    internal static bool ShouldTrackBalance(FormaPago paymentMethod, decimal total, decimal delivery,
        decimal activeCharges, bool wasTracked, FormaPago previousPaymentMethod, decimal previousDelivery) =>
        paymentMethod != FormaPago.Cuotas &&
        (wasTracked || previousPaymentMethod == FormaPago.Cuotas ||
            delivery < previousDelivery && total > delivery + activeCharges);
    public static async Task ValidateProductsScope(AppDbContext db, Guid depositoId,
        IReadOnlyCollection<VentaLineaCommand> lines, CancellationToken ct)
    {
        var ids = lines.Select(x => x.TipoCespedId).Distinct().ToArray();
        var valid = await db.TiposCesped.CountAsync(x => ids.Contains(x.Id) &&
            (x.DepositoId == depositoId || x.Depositos.Any(d => d.DepositoId == depositoId)), ct);
        if (valid != ids.Length)
            throw new VentaScopeException("Uno de los productos no pertenece al depósito de la sucursal activa.");
    }

    /// <summary>
    /// Alcance de productos según el depósito: si controla stock, solo los asignados a ese depósito (como siempre);
    /// si no controla stock, cualquier producto de la sucursal del depósito (activo, al crear la venta).
    /// </summary>
    public static async Task ValidateProductsScope(AppDbContext db, Guid depositoId,
        IReadOnlyCollection<VentaLineaCommand> lines, bool controlaStock, bool requireActive, CancellationToken ct)
    {
        if (controlaStock)
        {
            await ValidateProductsScope(db, depositoId, lines, ct);
            return;
        }
        var ids = lines.Select(x => x.TipoCespedId).Distinct().ToArray();
        var sucursalId = await db.Depositos.AsNoTracking().Where(x => x.Id == depositoId)
            .Select(x => x.SucursalId).SingleOrDefaultAsync(ct);
        var sucursalDeposits = db.Depositos.Where(d => sucursalId != null && d.SucursalId == sucursalId).Select(d => d.Id);
        var valid = await db.TiposCesped.CountAsync(x => ids.Contains(x.Id) && (!requireActive || x.Activo) &&
            (sucursalDeposits.Contains(x.DepositoId) || x.Depositos.Any(d => sucursalDeposits.Contains(d.DepositoId))), ct);
        if (valid != ids.Length)
            throw new VentaScopeException("Uno de los productos no pertenece a la sucursal activa o está inactivo.");
    }

    /// <summary>Depósito sin control de stock: no admite código de importación.</summary>
    internal static void ValidateNoImportCodes(IReadOnlyCollection<VentaLineaCommand> lines)
    {
        if (lines.Any(x => x.ImportacionId.HasValue))
            throw new KeyNotFoundException(SucursalConfigService.DepositoSinCodigoImportacion);
    }

    /// <summary>Depósito sin control de stock: las líneas se guardan sin lote (no se reservan rollos).</summary>
    internal static RegistrarVentaCommand WithoutLots(RegistrarVentaCommand request) =>
        request.Lineas is { Count: > 0 } ? request with { Lineas = request.Lineas.Select(x => x with { LoteStockId = null }).ToList() } : request;

    /// <summary>Líneas de una venta guardada (las ventas viejas de un solo producto no tienen LineasJson).</summary>
    internal static IReadOnlyList<VentaLineaCommand> SavedLines(Venta venta) =>
        venta.LineasJson is { Length: > 0 }
            ? JsonSerializer.Deserialize<List<VentaLineaCommand>>(venta.LineasJson) ?? []
            : [new VentaLineaCommand(venta.TipoCespedId, venta.Color, venta.CantidadM2,
                venta.CostoCompraUnitario, venta.PrecioUnitario, venta.PrecioTotal)];

    internal sealed record ProductoImportacion(string Nombre, bool EsImportado, bool ControlPorLotes);

    /// <summary>
    /// Depósito que controla stock en una sucursal con importaciones: todo producto importado necesita código.
    /// Excepciones: productos por lotes (el código viene del lote) y, al editar, líneas que en la venta
    /// original ya no tenían código (mismo producto y color). Devuelve el producto sin código, o null.
    /// </summary>
    internal static string? MissingImportCode(IEnumerable<VentaLineaCommand> lines,
        IReadOnlyDictionary<Guid, ProductoImportacion> products, IReadOnlyCollection<VentaLineaCommand>? originalLines)
    {
        foreach (var line in lines.Where(x => !x.ImportacionId.HasValue))
        {
            if (!products.TryGetValue(line.TipoCespedId, out var product) || !product.EsImportado || product.ControlPorLotes) continue;
            var toleratedByOriginal = originalLines?.Any(o => o.TipoCespedId == line.TipoCespedId && !o.ImportacionId.HasValue &&
                string.Equals(o.Color ?? "", line.Color ?? "", StringComparison.OrdinalIgnoreCase)) == true;
            if (!toleratedByOriginal) return product.Nombre;
        }
        return null;
    }

    public static async Task ValidateImportCodeRequired(AppDbContext db, IReadOnlyCollection<VentaLineaCommand> lines,
        IReadOnlyCollection<VentaLineaCommand>? originalLines, CancellationToken ct)
    {
        var ids = lines.Select(x => x.TipoCespedId).Distinct().ToArray();
        var products = await db.TiposCesped.AsNoTracking().Where(x => ids.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => new ProductoImportacion(x.Nombre, x.EsImportado, x.ControlPorLotes), ct);
        var missing = MissingImportCode(lines, products, originalLines);
        if (missing is not null) throw new KeyNotFoundException($"Indicá el código de importación de {missing}.");
    }
    public static Task<decimal> StockActual(AppDbContext db, Guid depositoId, Guid tipoCespedId, CancellationToken ct) =>
        db.MovimientosStock.Where(x => x.DepositoId == depositoId && x.TipoCespedId == tipoCespedId)
            .SumAsync(x => x.Tipo == TipoMovimientoStock.SalidaPorVenta || x.Tipo == TipoMovimientoStock.AjusteSalida ? -x.CantidadM2 : x.CantidadM2, ct);

    internal static decimal StockShortage(decimal stockActual, decimal cantidadSolicitada) =>
        Math.Max(cantidadSolicitada - stockActual, 0);

    internal static void ValidateLotSelection(LoteStock? lot, VentaLineaCommand line, Guid depositId, Guid? currentSaleId)
    {
        if (lot is null || (lot.Estado != EstadoLoteStock.Disponible && lot.VentaId != currentSaleId))
            throw new LoteNoDisponibleException("Ese lote ya fue vendido o no existe.");
        if (lot.DepositoId != depositId || lot.TipoCespedId != line.TipoCespedId ||
            !string.Equals(lot.Color ?? "", line.Color?.Trim() ?? "", StringComparison.OrdinalIgnoreCase))
            throw new LoteNoDisponibleException("El lote seleccionado no corresponde al depósito, producto o color de la línea.");
    }

    internal static void MarkLotSold(LoteStock lot, Guid saleId)
    {
        lot.Estado = EstadoLoteStock.Vendido;
        lot.VentaId = saleId;
    }

    internal static void ReleaseLot(LoteStock lot)
    {
        lot.Estado = EstadoLoteStock.Disponible;
        lot.VentaId = null;
    }

    public static async Task<RegistrarVentaCommand> ResolveControlledLots(AppDbContext db, RegistrarVentaCommand request,
        Guid? currentSaleId, Guid targetSaleId, CancellationToken ct)
    {
        var lines = StockLines(request).ToList();
        var productIds = lines.Select(x => x.TipoCespedId).Distinct().ToArray();
        var controlled = await db.TiposCesped.Where(x => productIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.ControlPorLotes, ct);
        var selectedLots = new HashSet<Guid>();
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            if (!controlled.GetValueOrDefault(line.TipoCespedId)) continue;
            if (!line.LoteStockId.HasValue || !selectedLots.Add(line.LoteStockId.Value))
                throw new LoteNoDisponibleException(line.LoteStockId.HasValue ? "No podés usar el mismo lote en más de una línea." : "Seleccioná un lote disponible para el producto controlado por lotes.");
            var lot = await db.LotesStock.Include(x => x.Rollos).SingleOrDefaultAsync(x => x.Id == line.LoteStockId.Value, ct);
            ValidateLotSelection(lot, line, request.DepositoId, currentSaleId);
            var quantity = lot!.Rollos.Sum(x => x.CantidadM2);
            if (lot.Rollos.Count != 3 || quantity <= 0) throw new LoteNoDisponibleException("El lote no tiene sus tres rollos correctamente registrados.");
            if (ShouldConsumeStock(request.Estado)) MarkLotSold(lot, targetSaleId); else ReleaseLot(lot);
            lines[index] = line with { CantidadM2 = quantity, Color = lot.Color, ImportacionId = lot.ImportacionId, Total = Math.Round(quantity * line.PrecioVentaM2, 2) };
        }
        var first = lines[0];
        return request with { Lineas = lines, TipoCespedId = first.TipoCespedId, Color = first.Color, CantidadM2 = lines.Sum(x => x.CantidadM2), PrecioUnitario = lines.Sum(x => x.Total) / lines.Sum(x => x.CantidadM2), PrecioTotal = lines.Sum(x => x.Total), CostoCompraUnitario = lines.Sum(x => x.PrecioCompraM2 * x.CantidadM2) / lines.Sum(x => x.CantidadM2) };
    }


    internal static IReadOnlyList<VentaLineaCommand> StockLines(RegistrarVentaCommand request) =>
        request.Lineas is { Count: > 0 } ? request.Lineas :
        [new VentaLineaCommand(request.TipoCespedId, request.Color, request.CantidadM2,
            request.CostoCompraUnitario, request.PrecioUnitario, request.PrecioTotal)];

    public static async Task ValidateStock(AppDbContext db, Guid depositoId,
        IReadOnlyList<VentaLineaCommand> lines, bool usaImportaciones, CancellationToken ct)
    {
        var productIds = lines.Select(x => x.TipoCespedId).Distinct().ToArray();
        var products = await db.TiposCesped.Where(x => productIds.Contains(x.Id))
            .Select(x => new { x.Id, x.Nombre, x.EsImportado, x.ColoresJson }).ToDictionaryAsync(x => x.Id, ct);
        var normalized = lines.Select(x => new
        {
            Line = x,
            Color = (x.ImportacionId.HasValue || !usaImportaciones) && (JsonSerializer.Deserialize<string[]>(products[x.TipoCespedId].ColoresJson) ?? []).Length > 0
                ? x.Color : null
        });
        foreach (var group in normalized.GroupBy(x => new { x.Line.TipoCespedId, x.Line.ImportacionId, x.Color }))
        {
            var requested = group.Sum(x => x.Line.CantidadM2);
            var available = await db.MovimientosStock.Where(x => x.DepositoId == depositoId && x.TipoCespedId == group.Key.TipoCespedId &&
                (usaImportaciones ? x.ImportacionId == group.Key.ImportacionId && (!group.Key.ImportacionId.HasValue || x.Color == group.Key.Color)
                    : x.Color == group.Key.Color))
                .SumAsync(x => x.Tipo == TipoMovimientoStock.SalidaPorVenta || x.Tipo == TipoMovimientoStock.AjusteSalida ? -x.CantidadM2 : x.CantidadM2, ct);
            var shortage = StockShortage(available, requested);
            if (shortage <= 0) continue;
            var product = products.GetValueOrDefault(group.Key.TipoCespedId);
            var productName = product?.Nombre ?? group.Key.TipoCespedId.ToString();
            if (usaImportaciones && product?.EsImportado == true && !group.Key.ImportacionId.HasValue)
                throw new KeyNotFoundException($"Indicá el código de importación de {productName}.");
            var importCode = group.Key.ImportacionId.HasValue
                ? await db.Importaciones.Where(x => x.Id == group.Key.ImportacionId.Value).Select(x => x.Codigo).SingleOrDefaultAsync(ct)
                : null;
            throw new StockInsuficienteException(productName, shortage, importCode, group.Key.Color);
        }
    }
    public static Task ValidateStock(AppDbContext db, Guid depositoId,
        IReadOnlyList<VentaLineaCommand> lines, CancellationToken ct) =>
        ValidateStock(db, depositoId, lines, true, ct);
    public static async Task ValidateImportations(AppDbContext db, IReadOnlyCollection<VentaLineaCommand> lines, bool usaImportaciones, CancellationToken ct)
    {
        var productIds = lines.Select(x => x.TipoCespedId).Distinct().ToArray();
        var products = await db.TiposCesped.Where(x => productIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
        var importIds = lines.Where(x => x.ImportacionId.HasValue).Select(x => x.ImportacionId!.Value).Distinct().ToArray();
        var validImports = await db.Importaciones.Where(x => importIds.Contains(x.Id)).Select(x => x.Id).ToListAsync(ct);
        foreach (var line in lines)
        {
            if (!usaImportaciones && line.ImportacionId.HasValue)
                throw new KeyNotFoundException(SucursalConfigService.ImportacionesDeshabilitadas);
            var imported = products.GetValueOrDefault(line.TipoCespedId)?.EsImportado == true;
            if (!imported && line.ImportacionId.HasValue) throw new KeyNotFoundException("Un producto no importado no admite código de importación.");
            if (line.ImportacionId.HasValue && !validImports.Contains(line.ImportacionId.Value)) throw new KeyNotFoundException("La importación seleccionada no pertenece a la sucursal activa.");
        }
    }
    public static Task ValidateImportations(AppDbContext db, IReadOnlyCollection<VentaLineaCommand> lines, CancellationToken ct) =>
        ValidateImportations(db, lines, true, ct);
    public static async Task<RegistrarVentaCommand> NormalizeLines(AppDbContext db,
        RegistrarVentaCommand request, CancellationToken ct)
    {
        if (request.Lineas is not { Count: > 0 }) return request;
        var ids = request.Lineas.Select(x => x.TipoCespedId).Distinct().ToArray();
        var products = await db.TiposCesped.Where(x => ids.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
        if (products.Count != ids.Length) throw new KeyNotFoundException("Uno de los productos seleccionados no existe.");
        var lines = request.Lineas.Select(line =>
        {
            var product = products[line.TipoCespedId];
            var colors = JsonSerializer.Deserialize<string[]>(product.ColoresJson) ?? [];
            if (colors.Length == 0) return line with { Color = null };
            var color = colors.FirstOrDefault(x => string.Equals(x, line.Color?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (color is null) throw new KeyNotFoundException($"Seleccioná un color disponible para {product.Nombre}.");
            return line with { Color = color };
        }).ToList();
        var first = lines[0];
        return request with
        {
            Lineas = lines, TipoCespedId = first.TipoCespedId, Color = first.Color,
            CantidadM2 = lines.Sum(x => x.CantidadM2),
            PrecioUnitario = lines.Sum(x => x.Total) / lines.Sum(x => x.CantidadM2),
            PrecioTotal = lines.Sum(x => x.Total),
            CostoCompraUnitario = lines.Sum(x => x.PrecioCompraM2 * x.CantidadM2) / lines.Sum(x => x.CantidadM2)
        };
    }
    public static RegistrarVentaCommand NormalizeColor(RegistrarVentaCommand request, TipoCesped tipo)
    {
        var colors = JsonSerializer.Deserialize<string[]>(tipo.ColoresJson) ?? [];
        if (colors.Length == 0) return request with { Color = null };
        var selected = colors.FirstOrDefault(x => string.Equals(x, request.Color?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (selected is null) throw new KeyNotFoundException("Seleccioná un color disponible para el producto.");
        return request with { Color = selected };
    }

    public static async Task<(Cliente Cliente, TipoCesped Tipo, AlicuotaIva Alicuota)> GetReferences(
        AppDbContext db, RegistrarVentaCommand request, CancellationToken ct)
    {
        var cliente = await db.Clientes.SingleOrDefaultAsync(x => x.Id == request.ClienteId && x.SucursalId == request.SucursalId, ct)
            ?? throw new KeyNotFoundException("El cliente no pertenece a la sucursal activa.");
        var tipo = await db.TiposCesped.FindAsync([request.TipoCespedId], ct) ?? throw new KeyNotFoundException("Tipo de césped inexistente");
        var alicuota = await db.AlicuotasIva.FindAsync([request.AlicuotaIvaId], ct) ?? throw new KeyNotFoundException("Alícuota inexistente");
        return (cliente, tipo, alicuota);
    }

    public static void Apply(Venta venta, RegistrarVentaCommand r, decimal porcentajeIva)
    {
        var total = r.PrecioTotal;
        var costoCompra = r.Lineas is { Count: > 0 }
            ? r.Lineas.Sum(x => x.PrecioCompraM2 * x.CantidadM2)
            : r.CostoCompraUnitario * r.CantidadM2;
        var costoOperativo = costoCompra + r.CostoEnvio + r.OtrosCostos;
        var iva = FinancialCalculator.CalculateIva(costoOperativo, porcentajeIva);
        var gananciaBruta = total - costoOperativo;
        venta.ClienteId = r.ClienteId; venta.TipoCespedId = r.TipoCespedId; venta.AlicuotaIvaId = r.AlicuotaIvaId; venta.Color = r.Color;
        venta.SucursalId = r.SucursalId ?? venta.SucursalId;
        venta.DepositoId = r.DepositoId == Guid.Empty ? venta.DepositoId : r.DepositoId;
        venta.FechaVenta = r.FechaVenta; venta.CantidadM2 = r.CantidadM2; venta.PrecioUnitario = r.PrecioUnitario;
        venta.PrecioTotal = total; venta.MontoEntrega = r.MontoEntrega;
        venta.MonedaEntrega = r.MonedaEntrega ?? MonedaCaja.USD;
        venta.CotizacionEntrega = r.CotizacionEntrega;
        venta.CuentaCajaEntregaId = r.MontoEntrega > 0 ? r.CuentaCajaEntregaId : null;
        venta.CotizacionVenta = r.CotizacionVenta;
        venta.CostoCompraUnitario = r.CostoCompraUnitario; venta.CostoCompraTotal = costoCompra;
        venta.CostoEnvio = r.CostoEnvio; venta.OtrosCostos = r.OtrosCostos; venta.Iva = iva;
        venta.GananciaBruta = gananciaBruta; venta.GananciaNeta = gananciaBruta - iva;
        venta.Margen = total == 0 ? 0 : venta.GananciaNeta / total; venta.FormaPago = r.FormaPago;
        venta.CantidadCuotas = r.FormaPago == FormaPago.Cuotas ? r.CantidadCuotas : null;
        venta.Estado = r.Estado; venta.FechaEntregaEstimada = r.Estado == EstadoVenta.Futura ? r.FechaEntregaEstimada : null;
        venta.Observaciones = r.Observaciones;
        venta.LineasJson = r.Lineas is { Count: > 0 } ? JsonSerializer.Serialize(r.Lineas) : null;
    }

    public static void CreateInstallments(Venta venta, RegistrarVentaCommand r)
    {
        if (r.FormaPago != FormaPago.Cuotas) return;
        var count = r.CantidadCuotas!.Value;
        var saldoFinanciado = venta.PrecioTotal - venta.MontoEntrega;
        var amount = Math.Round(saldoFinanciado / count, 2);
        for (var i = 1; i <= count; i++)
            venta.Cuotas.Add(new Cuota { VentaId = venta.Id, ClienteId = r.ClienteId, SucursalId = venta.SucursalId, DepositoId = venta.DepositoId, Numero = i,
                FechaVencimiento = r.FechaVenta.AddMonths(i),
                ImportePactado = i == count ? saldoFinanciado - amount * (count - 1) : amount,
                Estado = EstadoCuota.Pendiente });
    }

    public static List<MovimientoCaja> CreateCashMovements(Venta venta, IReadOnlyList<ParteResuelta> partes) =>
        CuentasCajaService.Ingresos(partes, () => new MovimientoCaja
        {
            Fecha = DateTimeOffset.UtcNow, Concepto = $"Entrega inicial venta {venta.Id}", VentaId = venta.Id, SucursalId = venta.SucursalId
        });

    public static MovimientoCaja CreateCashMovement(Venta venta) => new()
    {
        Tipo = TipoMovimiento.Ingreso, Fecha = DateTimeOffset.UtcNow, Monto = venta.MontoEntrega,
        MonedaCobro = venta.MonedaEntrega,
        CotizacionAplicada = venta.CotizacionEntrega,
        ImporteMonedaCobro = MonedaCajaService.ImporteCobrado(venta.MontoEntrega, venta.MonedaEntrega, venta.CotizacionEntrega),
        Concepto = $"Entrega inicial venta {venta.Id}", VentaId = venta.Id, SucursalId = venta.SucursalId,
        CuentaCajaId = venta.CuentaCajaEntregaId ?? Guid.Empty // vacío: la caja predeterminada de la moneda
    };

    public static IReadOnlyList<MovimientoStock> CreateStockMovements(Venta venta,
        IReadOnlyList<VentaLineaCommand> lines, string usuario, bool usaImportaciones = true) => lines.Select(line => new MovimientoStock
        {
            DepositoId = venta.DepositoId, TipoCespedId = line.TipoCespedId,
            ImportacionId = line.ImportacionId,
            Color = line.ImportacionId.HasValue || !usaImportaciones ? line.Color : null,
            Tipo = TipoMovimientoStock.SalidaPorVenta, CantidadM2 = line.CantidadM2,
            Fecha = DateTime.UtcNow, Usuario = usuario, VentaId = venta.Id,
            Observaciones = $"Salida por venta {venta.Id}"
        }).ToList();

    public static VentaDto ToDto(Venta v, Cliente c, TipoCesped t, bool verMontos = true)
    {
        var lines = JsonSerializer.Deserialize<List<VentaLineaCommand>>(v.LineasJson ?? "[]") ?? [];
        var activeCollected = v.Cobros?.Where(x => !x.Anulado).Sum(x => x.ImporteUsd) ?? 0m;
        var balance = VentaSaldo.Calcular(v.PrecioTotal, v.MontoEntrega, activeCollected);
        return new(v.Id, v.SucursalId, v.DepositoId, v.ClienteId, $"{c.Nombre} {c.Apellido}", v.TipoCespedId, t.Nombre,
            v.AlicuotaIvaId, v.FechaVenta, v.CantidadM2, verMontos ? v.PrecioUnitario : null,
            verMontos ? v.PrecioTotal : null, verMontos ? v.MontoEntrega : null, verMontos ? v.CostoCompraUnitario : null,
            verMontos ? v.CostoEnvio : null, verMontos ? v.OtrosCostos : null, v.FormaPago, v.CantidadCuotas, v.Estado,
            verMontos ? v.GananciaBruta : null, verMontos ? v.GananciaNeta : null, verMontos ? v.Margen : null,
            v.FechaEntregaEstimada, v.Observaciones, v.Color,
            lines.Select(x => new VentaLineaDto(x.TipoCespedId, x.Color, x.CantidadM2,
                verMontos ? x.PrecioCompraM2 : null, verMontos ? x.PrecioVentaM2 : null,
                verMontos ? x.Total : null, x.LoteStockId, x.ImportacionId)).ToList(),
            v.MonedaEntrega, v.CotizacionEntrega, v.SeguimientoSaldo,
            verMontos ? v.MontoEntrega + activeCollected : null,
            verMontos && v.SeguimientoSaldo && v.FormaPago != FormaPago.Cuotas && v.Estado != EstadoVenta.Cancelada ? balance : null,
            v.CotizacionVenta, v.MueveStock, v.CuentaCajaEntregaId);
    }
}

public static class VentaEndpoints
{
    public static void MapVentaEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/ventas").WithTags("Ventas");
        group.MapPost("/", async (RegistrarVentaCommand command, ISender sender, ILogger<RegistrarVentaHandler> logger, CancellationToken ct) =>
        {
            try { return Results.Created("/api/ventas", await sender.Send(command, ct)); }
            catch (ValidationException exception)
            {
                var errors = exception.Errors
                    .GroupBy(e => e.PropertyName, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray());
                return Results.ValidationProblem(errors);
            }
            catch (StockInsuficienteException exception)
            {
                var bucket = exception.CodigoImportacion is null ? "" : $" en la importación {exception.CodigoImportacion}";
                var color = exception.Color is null ? "" : $" ({exception.Color})";
                return Results.Conflict(new { message = $"Stock insuficiente de {exception.Producto}{bucket}{color}. Faltan {exception.Faltante:0.##} m²." });
            }
            catch (KeyNotFoundException exception)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["Lineas"] = [exception.Message] });
            }
            catch (LoteNoDisponibleException exception)
            {
                return Results.Conflict(new { message = exception.Message });
            }
            catch (VentaScopeException exception)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["sucursal"] = [exception.Message] });
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Unhandled exception in POST /api/ventas");
                return Results.Problem(detail: exception.Message, title: exception.GetType().Name, statusCode: 500);
            }
        }).RequirePermiso("ventas", "crear");
        group.MapGet("/", List).RequirePermiso("ventas", "ver");
        group.MapGet("/{id:guid}", GetById).RequirePermiso("ventas", "ver");
        group.MapGet("/filtros", Filters).RequirePermiso("ventas", "ver");
        group.MapPut("/{id:guid}", Update).RequirePermiso("ventas", "editar");
        group.MapDelete("/{id:guid}", Delete).RequirePermiso("ventas", "eliminar");
        group.MapPost("/{id:guid}/entregar", (Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) => ChangeStatus(id, EstadoVenta.Entregada, user, db, ct)).RequirePermiso("ventas", "entregar");
        group.MapPost("/{id:guid}/confirmar", ResetDelivery).RequirePermiso("ventas", "entregar");
        group.MapPost("/{id:guid}/cancelar", (Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) => ChangeStatus(id, EstadoVenta.Cancelada, user, db, ct)).RequirePermiso("ventas", "cancelar");
        app.MapGet("/api/ventas/proximas-entregas", UpcomingDeliveries).WithTags("Ventas").RequirePermiso("entregas", "ver");
    }

    internal static IQueryable<Venta> VisibleQuery(IQueryable<Venta> query, ClaimsPrincipal user,
        Guid? sucursalId = null) => query.WhereVisibleParaUsuario(user, sucursalId);
    internal static bool PuedeVerMontos(ClaimsPrincipal user) => user.IsInRole("Administrador") || PermisosMatriz.DesdeClaims(user).PuedeVerMontos("ventas");
    internal static VentaDto ToVisibleDto(Venta venta, ClaimsPrincipal user) =>
        VentaService.ToDto(venta, venta.Cliente, venta.TipoCesped, PuedeVerMontos(user));

    private static async Task<PaginatedResponse<VentaDto>> List(ClaimsPrincipal user, AppDbContext db, int page = 1, int pageSize = 20,
        string? estado = null, DateOnly? desde = null, DateOnly? hasta = null, string? cobro = null,
        Guid? clienteId = null, Guid? tipoCespedId = null, Guid? sucursalId = null, CancellationToken ct = default)
    {
        var query = VisibleQuery(db.Ventas.AsNoTracking().Include(x => x.Cliente).Include(x => x.TipoCesped).Include(x => x.Cobros), user, sucursalId);
        if (Enum.TryParse<EstadoVenta>(estado, true, out var parsed)) query = query.Where(x => x.Estado == parsed);
        if (desde.HasValue) query = query.Where(x => x.FechaVenta >= desde.Value);
        if (hasta.HasValue) query = query.Where(x => x.FechaVenta <= hasta.Value);
        if (clienteId.HasValue) query = query.Where(x => x.ClienteId == clienteId.Value);
        if (string.Equals(cobro, "pendiente", StringComparison.OrdinalIgnoreCase))
            query = query.Where(x => x.SeguimientoSaldo && x.FormaPago != FormaPago.Cuotas && x.Estado != EstadoVenta.Cancelada &&
                x.PrecioTotal - x.MontoEntrega - (x.Cobros.Where(c => !c.Anulado).Sum(c => (decimal?)c.ImporteUsd) ?? 0m) > 0);
        else if (string.Equals(cobro, "cobrada", StringComparison.OrdinalIgnoreCase))
            query = query.Where(x => x.SeguimientoSaldo && x.FormaPago != FormaPago.Cuotas && x.Estado != EstadoVenta.Cancelada &&
                x.PrecioTotal - x.MontoEntrega - (x.Cobros.Where(c => !c.Anulado).Sum(c => (decimal?)c.ImporteUsd) ?? 0m) <= 0);
        if (tipoCespedId.HasValue)
        {
            var productId = tipoCespedId.Value.ToString();
            query = query.Where(x => x.TipoCespedId == tipoCespedId.Value ||
                (x.LineasJson != null && x.LineasJson.Contains(productId)));
        }
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(x => x.FechaVenta).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new(rows.Select(v => ToVisibleDto(v, user)).ToList(), page, pageSize, total,
            (int)Math.Ceiling(total / (double)pageSize));
    }

    private static async Task<IResult> GetById(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var venta = await VisibleQuery(db.Ventas.AsNoTracking().Include(x => x.Cliente).Include(x => x.TipoCesped).Include(x => x.Cobros), user)
            .SingleOrDefaultAsync(x => x.Id == id, ct);
        if (venta is null) return Results.NotFound();
        var dto = ToVisibleDto(venta, user);
        if (!PuedeVerMontos(user)) return Results.Ok(dto);
        return Results.Ok(dto with { PartesEntrega = await VentaService.Partes(db, venta.SucursalId, await VentaService.EntregaActual(db, id, ct), ct) });
    }

    private static async Task<object> Filters(ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var depositQuery = SucursalDepositoService.VisibleDeposits(db.Depositos.AsNoTracking().Where(x => x.Activo), user);
        var visibleDepositIds = depositQuery.Select(x => x.Id);
        return new
        {
        clientes = await db.Clientes.AsNoTracking().WhereVisibleParaUsuario(user).OrderBy(x => x.Apellido).ThenBy(x => x.Nombre)
            .Select(x => new
            {
                x.Id,
                nombre = x.Nombre + " " + x.Apellido,
                nombreCompleto = x.Nombre + " " + x.Apellido,
                x.Telefono,
                x.Localidad
            }).ToListAsync(ct),
        tiposCesped = await db.TiposCesped.AsNoTracking().Where(x => x.Activo &&
            (visibleDepositIds.Contains(x.DepositoId) || x.Depositos.Any(d => visibleDepositIds.Contains(d.DepositoId)))).OrderBy(x => x.Nombre)
            .Select(x => new { x.Id, x.Nombre, x.Activo }).ToListAsync(ct),
        sucursales = await db.Sucursales.AsNoTracking().Where(x => x.Activo && x.Id == user.SucursalId()).OrderBy(x => x.Nombre)
            .Select(x => new { x.Id, x.Nombre }).ToListAsync(ct),
        depositos = await depositQuery.OrderBy(x => x.Nombre)
            .Select(x => new
            {
                x.Id, x.Nombre, x.ControlaStock,
                esPropio = db.Sucursales.Any(s => s.DepositoPropioId == x.Id),
                productos = db.TiposCesped.AsNoTracking().Where(p => (p.DepositoId == x.Id || p.Depositos.Any(d => d.DepositoId == x.Id)) && p.Activo).Select(p => new
                {
                    tipoCespedId = p.Id, nombre = p.Nombre,
                    stockActualM2 = db.MovimientosStock.Where(m => m.DepositoId == x.Id && m.TipoCespedId == p.Id)
                        .Sum(m => (decimal?)(m.Tipo == TipoMovimientoStock.SalidaPorVenta || m.Tipo == TipoMovimientoStock.AjusteSalida ? -m.CantidadM2 : m.CantidadM2)) ?? 0m,
                    variantes = db.MovimientosStock.Where(m => m.DepositoId == x.Id && m.TipoCespedId == p.Id)
                        .GroupBy(m => m.Color).Select(g => new { color = g.Key,
                            saldoM2 = g.Sum(m => m.Tipo == TipoMovimientoStock.SalidaPorVenta || m.Tipo == TipoMovimientoStock.AjusteSalida ? -m.CantidadM2 : m.CantidadM2) }).ToList()
                }).ToList()
            }).ToListAsync(ct)
        };
    }

    private static async Task<IResult> Update(Guid id, RegistrarVentaCommand request, ClaimsPrincipal user, AppDbContext db,
        IValidator<RegistrarVentaCommand> validator, ILoggerFactory loggerFactory, CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger("Api.Features.Ventas.Update");
        var venta = await VisibleQuery(db.Ventas, user).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (venta is null) return Results.NotFound();

        // La sucursal y el depósito no se cambian al editar: mover stock requiere un circuito específico.
        request = request with { SucursalId = venta.SucursalId, DepositoId = venta.DepositoId };
        var entregaActual = await VentaService.EntregaActual(db, id, ct);
        List<ParteResuelta>? partesEntrega;
        try { (request, partesEntrega) = await VentaService.ResolverEntrega(db, venta.SucursalId, request, venta, entregaActual, ct); }
        catch (ValidationException exception)
        {
            return Results.ValidationProblem(exception.Errors.GroupBy(x => x.PropertyName)
                .ToDictionary(x => x.Key, x => x.Select(e => e.ErrorMessage).ToArray()));
        }
        // Editar se rige por la foto guardada en la venta, no por la configuración actual del depósito.
        var mueveStock = venta.MueveStock;
        var usaImportaciones = mueveStock && await SucursalConfigService.UsaImportaciones(db, venta.DepositoId, ct);
        var originalLines = VentaService.SavedLines(venta);

        try { request = await VentaService.NormalizeLines(db, request, ct); }
        catch (KeyNotFoundException exception)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["Lineas"] = [exception.Message] });
        }
        try { await VentaService.ValidateProductsScope(db, venta.DepositoId, VentaService.StockLines(request), mueveStock, requireActive: false, ct); }
        catch (VentaScopeException exception)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["Lineas"] = [exception.Message] });
        }
        try
        {
            if (mueveStock)
            {
                await VentaService.ValidateImportations(db, VentaService.StockLines(request), usaImportaciones, ct);
                if (usaImportaciones) await VentaService.ValidateImportCodeRequired(db, VentaService.StockLines(request), originalLines, ct);
            }
            else
            {
                VentaService.ValidateNoImportCodes(VentaService.StockLines(request));
                request = VentaService.WithoutLots(request);
            }
        }
        catch (KeyNotFoundException exception)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["Lineas"] = [exception.Message] });
        }

        var hasPaidInstallments = await db.Cuotas.AnyAsync(x => x.VentaId == id && x.ImportePagado > 0, ct);
        if (hasPaidInstallments)
        {
            if (entregaActual.Count > 0 && request.MontoEntrega == venta.MontoEntrega && !VentaService.MismasPartes(entregaActual, partesEntrega))
                return Results.Conflict(new { message = "Esta venta tiene cuotas cobradas. Anulá los cobros de las cuotas para poder modificar importes, productos o la forma de pago." });
            if (entregaActual.Count > 1) request = request with { CuentaCajaEntregaId = venta.CuentaCajaEntregaId };
            return await UpdateDateOrColorPreservingPayments(venta, request, db, ct);
        }

        var activeCharges = await db.CobrosVenta.Where(x => x.VentaId == id && !x.Anulado).SumAsync(x => (decimal?)x.ImporteUsd, ct) ?? 0m;
        if (request.FormaPago == FormaPago.Cuotas && activeCharges > 0)
            return Results.Conflict(new { message = "Anulá los cobros antes de pasar la venta a cuotas." });
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid) return Results.ValidationProblem(validation.Errors.GroupBy(x => x.PropertyName)
            .ToDictionary(x => x.Key, x => x.Select(e => e.ErrorMessage).ToArray()));

        var (cliente, tipo, alicuota) = await VentaService.GetReferences(db, request, ct);
        request = VentaService.NormalizeColor(request, tipo);
        var preview = new Venta { Id = id };
        VentaService.Apply(preview, request, alicuota.Porcentaje);
        if (preview.PrecioTotal < preview.MontoEntrega + activeCharges)
            return Results.Conflict(new { message = "La entrega más los cobros registrados no puede superar el total de la venta." });
        try
        {
            var strategy = db.Database.CreateExecutionStrategy();
            var attempt = 0;
            return await strategy.ExecuteAsync(async () =>
            {
                if (attempt++ > 0) db.ChangeTracker.Clear();
                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);

            await db.LotesStock.Where(x => x.VentaId == id).ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Estado, EstadoLoteStock.Disponible)
                .SetProperty(x => x.VentaId, (Guid?)null), ct);
            await db.MovimientosStock.Where(x => x.VentaId == id &&
                x.Tipo == TipoMovimientoStock.SalidaPorVenta).ExecuteDeleteAsync(ct);
            db.ChangeTracker.Clear();
            if (mueveStock) request = await VentaService.ResolveControlledLots(db, request, id, id, ct);
            var stockLines = VentaService.StockLines(request);
            var consumeStock = mueveStock && VentaService.ShouldConsumeStock(request.Estado);
            try { if (consumeStock) await VentaService.ValidateStock(db, venta.DepositoId, stockLines, usaImportaciones, ct); }
            catch (StockInsuficienteException exception)
            {
                var bucket = exception.CodigoImportacion is null ? "" : $" en la importación {exception.CodigoImportacion}";
                var color = exception.Color is null ? "" : $" ({exception.Color})";
                return Results.Conflict(new
                {
                    message = $"Stock insuficiente de {exception.Producto}{bucket}{color}. Faltan {exception.Faltante:0.##} m²."
                });
            }
            catch (KeyNotFoundException exception)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["Lineas"] = [exception.Message] });
            }

            // ExecuteDelete evita conflictos entre cuotas eliminadas y las nuevas con el mismo número.
            // Entrega ya dividida sin cambios (partesEntrega null): se conservan sus movimientos, salvo que se cancele la venta.
            var conservarEntrega = partesEntrega is null && request.Estado != EstadoVenta.Cancelada;
            if (!conservarEntrega)
                await db.MovimientosCaja.Where(x => x.VentaId == id && x.CuotaId == null && x.CobroVentaId == null).ExecuteDeleteAsync(ct);
            await db.Cuotas.Where(x => x.VentaId == id).ExecuteDeleteAsync(ct);

            var updated = new Venta { Id = id };
            VentaService.Apply(updated, request, alicuota.Porcentaje);
            updated.SeguimientoSaldo = VentaService.ShouldTrackBalance(request.FormaPago, updated.PrecioTotal,
                updated.MontoEntrega, activeCharges, venta.SeguimientoSaldo, venta.FormaPago, venta.MontoEntrega);

            var affected = await VisibleQuery(db.Ventas.Where(x => x.Id == id), user).ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.ClienteId, updated.ClienteId)
                .SetProperty(x => x.TipoCespedId, updated.TipoCespedId)
                .SetProperty(x => x.AlicuotaIvaId, updated.AlicuotaIvaId)
                .SetProperty(x => x.Color, updated.Color)
                .SetProperty(x => x.LineasJson, updated.LineasJson)
                .SetProperty(x => x.FechaVenta, updated.FechaVenta)
                .SetProperty(x => x.FechaEntregaEstimada, updated.FechaEntregaEstimada)
                .SetProperty(x => x.CantidadM2, updated.CantidadM2)
                .SetProperty(x => x.PrecioUnitario, updated.PrecioUnitario)
                .SetProperty(x => x.PrecioTotal, updated.PrecioTotal)
                .SetProperty(x => x.MontoEntrega, updated.MontoEntrega)
                .SetProperty(x => x.MonedaEntrega, updated.MonedaEntrega)
                .SetProperty(x => x.CotizacionEntrega, updated.CotizacionEntrega)
                .SetProperty(x => x.CuentaCajaEntregaId, updated.CuentaCajaEntregaId)
                .SetProperty(x => x.CotizacionVenta, updated.CotizacionVenta)
                .SetProperty(x => x.SeguimientoSaldo, updated.SeguimientoSaldo)
                .SetProperty(x => x.CostoCompraUnitario, updated.CostoCompraUnitario)
                .SetProperty(x => x.CostoCompraTotal, updated.CostoCompraTotal)
                .SetProperty(x => x.CostoEnvio, updated.CostoEnvio)
                .SetProperty(x => x.OtrosCostos, updated.OtrosCostos)
                .SetProperty(x => x.Iva, updated.Iva)
                .SetProperty(x => x.GananciaBruta, updated.GananciaBruta)
                .SetProperty(x => x.GananciaNeta, updated.GananciaNeta)
                .SetProperty(x => x.Margen, updated.Margen)
                .SetProperty(x => x.FormaPago, updated.FormaPago)
                .SetProperty(x => x.CantidadCuotas, updated.CantidadCuotas)
                .SetProperty(x => x.Estado, updated.Estado)
                .SetProperty(x => x.Observaciones, updated.Observaciones)
                .SetProperty(x => x.UpdatedAt, DateTimeOffset.UtcNow), ct);

            if (affected != 1)
            {
                await transaction.RollbackAsync(ct);
                return Results.Conflict(new { message = "La venta ya no existe o fue modificada durante la operación." });
            }

            VentaService.CreateInstallments(updated, request);
            if (updated.Cuotas.Count > 0)
                db.Cuotas.AddRange(updated.Cuotas);

            if (updated.Estado == EstadoVenta.Cancelada)
                await CancelSaleData(id, user, db, ct);

            if (request.MontoEntrega > 0 && updated.Estado != EstadoVenta.Cancelada && partesEntrega is { Count: > 0 })
                db.MovimientosCaja.AddRange(VentaService.CreateCashMovements(updated, partesEntrega));

            if (consumeStock)
                db.MovimientosStock.AddRange(VentaService.CreateStockMovements(updated, stockLines,
                    user.Identity?.Name ?? user.FindFirstValue("usuario") ?? "sistema", usaImportaciones));

            await db.SaveChangesAsync(ct);

            await transaction.CommitAsync(ct);
            updated.MueveStock = mueveStock;
            return Results.Ok(VentaService.ToDto(updated, cliente, tipo));
            });
        }
        catch (LoteNoDisponibleException exception)
        {
            return Results.Conflict(new { message = exception.Message });
        }
        catch (DbUpdateException exception)
        {
            logger.LogError(exception, "Error de base de datos al modificar la venta {VentaId}", id);
            return Results.Problem(title: "No se pudo modificar la venta",
                detail: "No fue posible guardar los cambios. Intentá nuevamente.",
                statusCode: StatusCodes.Status409Conflict);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Error inesperado al modificar la venta {VentaId}", id);
            return Results.Problem(title: "No se pudo modificar la venta",
                detail: "Ocurrió un error inesperado al guardar la venta.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    internal static bool HasOnlySaleDateOrColorChanged(Venta venta, RegistrarVentaCommand request) =>
        venta.ClienteId == request.ClienteId &&
        venta.TipoCespedId == request.TipoCespedId &&
        venta.AlicuotaIvaId == request.AlicuotaIvaId &&
        venta.CantidadM2 == request.CantidadM2 &&
        venta.PrecioUnitario == request.PrecioUnitario &&
        venta.PrecioTotal == request.PrecioTotal &&
        venta.MontoEntrega == request.MontoEntrega &&
        venta.MonedaEntrega == (request.MonedaEntrega ?? MonedaCaja.USD) &&
        venta.CotizacionEntrega == (request.MonedaEntrega == MonedaCaja.ARS ? request.CotizacionEntrega : null) &&
        (venta.MontoEntrega <= 0 || request.CuentaCajaEntregaId is null || venta.CuentaCajaEntregaId is null || venta.CuentaCajaEntregaId == request.CuentaCajaEntregaId) &&
        venta.CostoCompraUnitario == request.CostoCompraUnitario &&
        venta.CostoEnvio == request.CostoEnvio &&
        venta.OtrosCostos == request.OtrosCostos &&
        venta.FormaPago == request.FormaPago &&
        venta.CantidadCuotas == request.CantidadCuotas &&
        venta.Estado == request.Estado &&
        venta.FechaEntregaEstimada == request.FechaEntregaEstimada &&
        string.Equals(venta.LineasJson ?? "", request.Lineas is { Count: > 0 } ? JsonSerializer.Serialize(request.Lineas) : "", StringComparison.Ordinal) &&
        string.Equals(venta.Observaciones ?? "", request.Observaciones ?? "", StringComparison.Ordinal);

    private static async Task<IResult> UpdateDateOrColorPreservingPayments(Venta venta, RegistrarVentaCommand request,
        AppDbContext db, CancellationToken ct)
    {
        if (!HasOnlySaleDateOrColorChanged(venta, request))
            return Results.Conflict(new
            {
                message = "Esta venta tiene cuotas cobradas. Anulá los cobros de las cuotas para poder modificar importes, productos o la forma de pago."
            });

        var product = await db.TiposCesped.AsNoTracking().SingleAsync(x => x.Id == venta.TipoCespedId, ct);
        var colorChanged = !string.Equals(venta.Color ?? "", request.Color?.Trim() ?? "", StringComparison.OrdinalIgnoreCase);
        if (colorChanged)
        {
            try { request = VentaService.NormalizeColor(request, product); }
            catch (KeyNotFoundException exception)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["Color"] = [exception.Message] });
            }
        }

        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            venta.FechaVenta = request.FechaVenta;
            if (colorChanged) venta.Color = request.Color;
            var installments = await db.Cuotas.Where(x => x.VentaId == venta.Id).ToListAsync(ct);
            foreach (var installment in installments)
                installment.FechaVencimiento = request.FechaVenta.AddMonths(installment.Numero);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        });

        var client = await db.Clientes.AsNoTracking().SingleAsync(x => x.Id == venta.ClienteId, ct);
        return Results.Ok(VentaService.ToDto(venta, client, product));
    }

    private static async Task<IResult> Delete(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        if (!await VisibleQuery(db.Ventas, user).AnyAsync(x => x.Id == id, ct)) return Results.NotFound();
        if (await db.CobrosVenta.AnyAsync(x => x.VentaId == id && !x.Anulado, ct))
            return Results.Conflict(new { message = "La venta tiene cobros activos. Anulalos antes de eliminarla." });
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.LotesStock.Where(x => x.VentaId == id).ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Estado, EstadoLoteStock.Disponible)
                .SetProperty(x => x.VentaId, (Guid?)null), ct);
            await db.MovimientosStock.Where(x => x.VentaId == id && x.Tipo == TipoMovimientoStock.SalidaPorVenta).ExecuteDeleteAsync(ct);
            await db.MovimientosCaja.Where(x => x.VentaId == id).ExecuteDeleteAsync(ct);
            await db.CobrosVenta.Where(x => x.VentaId == id).ExecuteDeleteAsync(ct);
            await db.Cuotas.Where(x => x.VentaId == id).ExecuteDeleteAsync(ct);
            await VisibleQuery(db.Ventas.Where(x => x.Id == id), user).ExecuteDeleteAsync(ct);
            await transaction.CommitAsync(ct);
        });
        return Results.NoContent();
    }

    private static async Task<IResult> ChangeStatus(Guid id, EstadoVenta status, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var venta = await VisibleQuery(db.Ventas, user).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (venta is null) return Results.NotFound();
        if (venta.Estado == EstadoVenta.Entregada) return Results.Conflict(new { message = "Una venta entregada no puede modificarse." });
        var strategy = db.Database.CreateExecutionStrategy();
        var attempt = 0;
        await strategy.ExecuteAsync(async () =>
        {
            if (attempt++ > 0) db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var current = await VisibleQuery(db.Ventas, user).SingleAsync(x => x.Id == id, ct);
            current.Estado = status;
            if (status == EstadoVenta.Cancelada)
            {
                await CancelSaleData(id, user, db, ct);
            }
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        });
        return Results.NoContent();
    }

    private static async Task CancelSaleData(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        await db.LotesStock.Where(x => x.VentaId == id).ExecuteUpdateAsync(setters => setters
            .SetProperty(x => x.Estado, EstadoLoteStock.Disponible)
            .SetProperty(x => x.VentaId, (Guid?)null), ct);
        await db.MovimientosStock.Where(x => x.VentaId == id && x.Tipo == TipoMovimientoStock.SalidaPorVenta)
            .ExecuteDeleteAsync(ct);
        var charges = await db.CobrosVenta.Where(x => x.VentaId == id && !x.Anulado).ToListAsync(ct);
        foreach (var charge in charges)
        {
            charge.Anulado = true;
            charge.AnuladoPor = user.Identity?.Name ?? user.FindFirstValue("usuario") ?? "sistema";
            charge.AnuladoAt = DateTimeOffset.UtcNow;
            charge.MotivoAnulacion = "Venta cancelada";
        }
        await db.MovimientosCaja.Where(x => x.VentaId == id && x.CobroVentaId != null).ExecuteDeleteAsync(ct);
    }

    private static async Task<IResult> ResetDelivery(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var venta = await VisibleQuery(db.Ventas, user).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (venta is null) return Results.NotFound();
        if (venta.Estado != EstadoVenta.Entregada)
            return Results.Conflict(new { message = "Sólo se puede revertir una venta entregada." });
        venta.Estado = EstadoVenta.Confirmada;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> UpcomingDeliveries(ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var rows = await VisibleQuery(db.Ventas.AsNoTracking().Include(x => x.Cliente).Include(x => x.TipoCesped), user)
            .Where(x => x.Estado == EstadoVenta.Futura && x.FechaEntregaEstimada != null)
            .OrderBy(x => x.FechaEntregaEstimada).ThenBy(x => x.Cliente.Apellido)
            .Select(x => new { x.Id, Cliente = x.Cliente.Nombre + " " + x.Cliente.Apellido,
                TipoCesped = x.TipoCesped.Nombre, x.CantidadM2, x.FechaEntregaEstimada,
                x.Observaciones, x.SeguimientoSaldo, x.PrecioTotal, x.MontoEntrega,
                CobradoUsd = x.Cobros.Where(c => !c.Anulado).Sum(c => (decimal?)c.ImporteUsd) ?? 0m })
            .ToListAsync(ct);
        var today = FechaArgentina.Hoy();
        return Results.Ok(rows.Select(x => new { x.Id, x.Cliente, x.TipoCesped, x.CantidadM2,
            x.FechaEntregaEstimada, x.Observaciones,
            SaldoUsd = PuedeVerMontos(user) && x.SeguimientoSaldo
                ? VentaSaldo.Calcular(x.PrecioTotal, x.MontoEntrega, x.CobradoUsd)
                : (decimal?)null,
            DiasRestantes = x.FechaEntregaEstimada!.Value.DayNumber - today.DayNumber }));
    }
}
