using System.Data;
using System.Security.Claims;
using Api.Features.Auth;
using Api.Features.Cuotas;
using Api.Shared.Common;
using Api.Shared.Database;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace Api.Features.Ventas;

public sealed record RegistrarCobroVentaRequest(decimal ImporteUsd, DateOnly FechaCobro,
    MonedaCaja? MonedaCobro = null, decimal? Cotizacion = null,
    string? MedioPago = null, string? Observaciones = null, Guid? CuentaCajaId = null,
    IReadOnlyList<PagoParteRequest>? Pagos = null);
public sealed record AnularCobroVentaRequest(string? Motivo);

internal static class VentaSaldo
{
    public static decimal Calcular(decimal total, decimal entrega, IEnumerable<CobroVenta> cobros,
        bool seguimiento = true, FormaPago formaPago = FormaPago.Contado, EstadoVenta estado = EstadoVenta.Confirmada) =>
        !seguimiento || formaPago == FormaPago.Cuotas || estado == EstadoVenta.Cancelada
            ? 0m
            : Math.Max(0m, decimal.Round(total - entrega - cobros.Where(x => !x.Anulado).Sum(x => x.ImporteUsd), 2));

    public static decimal Calcular(decimal total, decimal entrega, decimal cobradoActivo) =>
        Math.Max(0m, decimal.Round(total - entrega - cobradoActivo, 2));
}

public static class CobroVentaEndpoints
{
    public static void MapCobroVentaEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/ventas/{id:guid}").WithTags("Cobros de ventas");
        group.MapGet("/cobros", List).RequirePermiso("ventas", "ver");
        group.MapPost("/cobros", Register).RequirePermiso("ventas", "ver").RequirePermiso("cuotas", "registrarPago");
        group.MapPost("/cobros/{cobroId:guid}/anular", Annul).RequirePermiso("ventas", "ver").RequirePermiso("cuotas", "anularPago");
        group.MapPost("/seguimiento-saldo", EnableTracking).RequirePermiso("ventas", "editar");
        group.MapGet("/cobros/{cobroId:guid}/recibo", Receipt).RequirePermiso("ventas", "ver");
    }

    private static bool CanSeeAmounts(ClaimsPrincipal user) => VentaEndpoints.PuedeVerMontos(user);

    private static async Task<IResult> List(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var sale = await VentaEndpoints.VisibleQuery(db.Ventas.AsNoTracking(), user)
            .Include(x => x.Cliente).Include(x => x.TipoCesped)
            .SingleOrDefaultAsync(x => x.Id == id, ct);
        if (sale is null) return Results.NotFound();
        var charges = await db.CobrosVenta.AsNoTracking().Where(x => x.VentaId == id)
            .OrderBy(x => x.FechaCobro).ThenBy(x => x.CreatedAt).ToListAsync(ct);
        if (!CanSeeAmounts(user))
            return Results.Ok(new { sale.Id, sale.SeguimientoSaldo, cobros = charges.Select(x => new
            { x.Id, x.FechaCobro, x.MedioPago, x.NumeroRecibo, x.Anulado, x.MotivoAnulacion }) });
        var collected = charges.Where(x => !x.Anulado).Sum(x => x.ImporteUsd);
        var balance = VentaSaldo.Calcular(sale.PrecioTotal, sale.MontoEntrega, collected);
        var cajas = await db.CuentasCaja.IgnoreQueryFilters().AsNoTracking().Where(x => x.SucursalId == sale.SucursalId)
            .ToDictionaryAsync(x => x.Id, x => x.Nombre, ct);
        string? CajaNombre(Guid? id) => id.HasValue && cajas.TryGetValue(id.Value, out var nombre) ? nombre : null;
        // Las partes salen de los ingresos de caja; los campos de una sola caja quedan para clientes anteriores.
        var ingresos = await db.MovimientosCaja.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.VentaId == id && x.CuotaId == null && x.Tipo == TipoMovimiento.Ingreso)
            .OrderBy(x => x.Fecha).ToListAsync(ct);
        List<PagoParteDto> PartesDe(IEnumerable<MovimientoCaja> movimientos) => movimientos.Select(x => new PagoParteDto(x.CuentaCajaId,
            CajaNombre(x.CuentaCajaId), x.MonedaCobro, x.Monto, x.ImporteMonedaCobro, x.CotizacionAplicada)).ToList();
        var entregaPartes = PartesDe(ingresos.Where(x => x.CobroVentaId == null));
        if (entregaPartes.Count == 0 && sale.MontoEntrega > 0 && sale.CuentaCajaEntregaId.HasValue)
            entregaPartes = [new PagoParteDto(sale.CuentaCajaEntregaId.Value, CajaNombre(sale.CuentaCajaEntregaId), sale.MonedaEntrega, sale.MontoEntrega,
                MonedaCajaService.ImporteCobrado(sale.MontoEntrega, sale.MonedaEntrega, sale.CotizacionEntrega), sale.CotizacionEntrega)];
        List<PagoParteDto> PartesCobro(CobroVenta x)
        {
            var partes = PartesDe(ingresos.Where(m => m.CobroVentaId == x.Id));
            // Cobros cuyos movimientos se borraron (venta cancelada): se arman con los datos del cobro.
            return partes.Count > 0 || !x.CuentaCajaId.HasValue ? partes
                : [new PagoParteDto(x.CuentaCajaId.Value, CajaNombre(x.CuentaCajaId), x.MonedaCobro, x.ImporteUsd, x.ImporteMonedaCobro, x.Cotizacion)];
        }
        string? Resumen(List<PagoParteDto> partes) => partes.Count == 0 ? null : string.Join(" + ", partes.Select(p => p.CuentaNombre));
        return Results.Ok(new
        {
            sale.Id, sale.SeguimientoSaldo, sale.FormaPago, sale.Estado, sale.CotizacionVenta,
            cliente = sale.Cliente.RazonSocial ?? $"{sale.Cliente.Nombre} {sale.Cliente.Apellido}".Trim(),
            producto = sale.TipoCesped.Nombre,
            precioTotalUsd = sale.PrecioTotal,
            entrega = new { montoUsd = sale.MontoEntrega, moneda = sale.MonedaEntrega,
                importeMoneda = sale.MonedaEntrega == MonedaCaja.ARS
                    ? MonedaCajaService.ImporteCobrado(sale.MontoEntrega, sale.MonedaEntrega, sale.CotizacionEntrega)
                    : sale.MontoEntrega,
                cotizacion = sale.CotizacionEntrega, fecha = sale.FechaVenta,
                cuentaCajaId = sale.CuentaCajaEntregaId,
                cuentaNombre = Resumen(entregaPartes) ?? CajaNombre(sale.CuentaCajaEntregaId), partes = entregaPartes },
            cobros = charges.Select(x => new { x.Id, x.FechaCobro, x.ImporteUsd, x.MonedaCobro,
                x.ImporteMonedaCobro, x.Cotizacion, x.MedioPago, x.Observaciones, x.NumeroRecibo,
                x.Anulado, x.AnuladoPor, x.AnuladoAt, x.MotivoAnulacion, x.CuentaCajaId,
                cuentaNombre = Resumen(PartesCobro(x)) ?? CajaNombre(x.CuentaCajaId), partes = PartesCobro(x) }),
            cobradoUsd = sale.MontoEntrega + collected,
            saldoUsd = sale.SeguimientoSaldo && sale.FormaPago != FormaPago.Cuotas && sale.Estado != EstadoVenta.Cancelada ? balance : 0m,
            saldoArs = sale.CotizacionVenta is > 0 ? decimal.Round(balance * sale.CotizacionVenta.Value, 2) : (decimal?)null,
            cotizacionReferencia = sale.CotizacionVenta
        });
    }

    private static async Task<IResult> Register(Guid id, RegistrarCobroVentaRequest request, ClaimsPrincipal user,
        AppDbContext db, CancellationToken ct)
    {
        var errors = Validate(request);
        if (errors.Count > 0) return Results.ValidationProblem(errors);
        var saleBranch = await VentaEndpoints.VisibleQuery(db.Ventas.AsNoTracking(), user).Where(x => x.Id == id)
            .Select(x => (Guid?)x.SucursalId).SingleOrDefaultAsync(ct);
        if (saleBranch is null) return Results.NotFound();
        // Con Pagos: cobro dividido en cajas. Sin Pagos: una sola caja (Fase 1), expresada como una parte.
        IReadOnlyList<ParteResuelta> partes;
        decimal? cotizacion;
        if (request.Pagos is { Count: > 0 } pagos)
        {
            var r = await CuentasCajaService.ResolverPartes(db, saleBranch.Value, pagos, request.ImporteUsd, request.Cotizacion, ct);
            if (r.Error is not null) return Results.ValidationProblem(new Dictionary<string, string[]> { [r.Campo] = [r.Error] });
            partes = r.Partes; cotizacion = r.Cotizacion;
        }
        else
        {
            var resuelta = await CuentasCajaService.ResolverCaja(db, saleBranch.Value, request.CuentaCajaId, request.MonedaCobro, ct);
            if (resuelta.Error is not null)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["cuentaCajaId"] = [resuelta.Error] });
            var currencyError = MonedaCajaService.Validate(resuelta.Cuenta!.Moneda, request.Cotizacion);
            if (currencyError is not null)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["cotizacion"] = [currencyError] });
            cotizacion = resuelta.Cuenta.Moneda == MonedaCaja.ARS ? request.Cotizacion : null;
            partes = [CuentasCajaService.UnaParte(resuelta.Cuenta, request.ImporteUsd, cotizacion)];
        }
        await CuentasCajaService.GuardarCajasNuevas(db, partes, ct);
        var strategy = db.Database.CreateExecutionStrategy();
        var attempt = 0;
        return await strategy.ExecuteAsync(async () =>
        {
            if (attempt++ > 0) db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var sale = await VentaEndpoints.VisibleQuery(db.Ventas, user).SingleOrDefaultAsync(x => x.Id == id, ct);
            if (sale is null) return (IResult)Results.NotFound();
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Ventas\" WHERE \"Id\" = {id} FOR UPDATE", ct);
            if (sale.FormaPago == FormaPago.Cuotas) return Results.Conflict(new { message = "Las ventas en cuotas se cobran desde el módulo Cuotas." });
            if (sale.Estado == EstadoVenta.Cancelada) return Results.Conflict(new { message = "No se pueden registrar cobros sobre una venta cancelada." });
            if (!sale.SeguimientoSaldo) return Results.Conflict(new { message = "Esta venta no tiene seguimiento de saldo. Activalo desde el detalle de cobros." });
            if (request.FechaCobro < sale.FechaVenta || request.FechaCobro > FechaArgentina.Hoy())
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["fechaCobro"] = ["La fecha debe estar entre la fecha de venta y hoy."] });
            var collected = await db.CobrosVenta.Where(x => x.VentaId == id && !x.Anulado).SumAsync(x => (decimal?)x.ImporteUsd, ct) ?? 0m;
            var balance = VentaSaldo.Calcular(sale.PrecioTotal, sale.MontoEntrega, collected);
            if (request.ImporteUsd > balance)
                return Results.Conflict(new { message = FormatoArgentina.Texto($"El cobro supera el saldo pendiente de USD {balance:N2}.") });
            // La caja es la fuente única de numeración porque cuotas y cobros de ventas comparten
            // la secuencia por sucursal. Serializable + el índice único resuelven la concurrencia.
            var lastNumber = await db.MovimientosCaja.Where(x => x.SucursalId == sale.SucursalId && x.NumeroRecibo != null)
                .MaxAsync(x => (int?)x.NumeroRecibo, ct) ?? 0;
            // Una parte: los campos de una sola caja del cobro, como en la Fase 1.
            // Varias partes: CuentaCajaId queda vacío, MonedaCobro/ImporteMonedaCobro en USD por el total y
            // MovimientoCajaId apunta a la primera parte; quien necesite el detalle lee las partes (movimientos del cobro).
            var una = partes.Count == 1 ? partes[0] : null;
            var charge = new CobroVenta { SucursalId = sale.SucursalId, VentaId = sale.Id,
                FechaCobro = request.FechaCobro, ImporteUsd = request.ImporteUsd,
                MonedaCobro = una?.Cuenta.Moneda ?? MonedaCaja.USD, ImporteMonedaCobro = una?.ImporteMoneda ?? request.ImporteUsd,
                Cotizacion = cotizacion, MedioPago = request.MedioPago!.Trim(), CuentaCajaId = una?.Cuenta.Id,
                Observaciones = Clean(request.Observaciones), NumeroRecibo = lastNumber + 1 };
            db.CobrosVenta.Add(charge);
            await db.SaveChangesAsync(ct);
            // Fecha es el momento de registración en caja; FechaCobro conserva la fecha comercial editable.
            var usuario = UserName(user);
            var movements = CuentasCajaService.Ingresos(partes, () => new MovimientoCaja { SucursalId = sale.SucursalId, VentaId = sale.Id,
                CobroVentaId = charge.Id, Fecha = DateTimeOffset.UtcNow, Concepto = $"Cobro venta {sale.Id.ToString()[..8]} — saldo",
                Usuario = usuario }, charge.NumeroRecibo);
            db.MovimientosCaja.AddRange(movements);
            await db.SaveChangesAsync(ct);
            charge.MovimientoCajaId = movements[0].Id;
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return (IResult)Results.Created($"/api/ventas/{id}/cobros/{charge.Id}", new
            { charge.Id, charge.NumeroRecibo, charge.ImporteUsd, saldoUsd = VentaSaldo.Calcular(balance, 0, request.ImporteUsd) });
        });
    }

    private static async Task<IResult> Annul(Guid id, Guid cobroId, AnularCobroVentaRequest request,
        ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        if (!await VentaEndpoints.VisibleQuery(db.Ventas.AsNoTracking(), user).AnyAsync(x => x.Id == id, ct))
            return Results.NotFound();
        var reason = Clean(request.Motivo);
        if (reason is null || reason.Length > 500)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["motivo"] = ["Ingresá un motivo de hasta 500 caracteres."] });
        var strategy = db.Database.CreateExecutionStrategy();
        var attempt = 0;
        return await strategy.ExecuteAsync(async () =>
        {
            if (attempt++ > 0) db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var charge = await db.CobrosVenta.SingleOrDefaultAsync(x => x.Id == cobroId && x.VentaId == id, ct);
            if (charge is null) return (IResult)Results.NotFound();
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"CobrosVenta\" WHERE \"Id\" = {cobroId} FOR UPDATE", ct);
            if (charge.Anulado) return Results.Conflict(new { message = "El cobro ya fue anulado." });
            charge.Anulado = true; charge.AnuladoPor = UserName(user); charge.AnuladoAt = DateTimeOffset.UtcNow; charge.MotivoAnulacion = reason;
            // Un retiro por parte, en la misma caja y con el mismo importe, moneda y cotización de cada ingreso.
            var ingresos = await db.MovimientosCaja.Where(x => x.CobroVentaId == charge.Id && x.Tipo == TipoMovimiento.Ingreso)
                .OrderBy(x => x.Fecha).ToListAsync(ct);
            var concepto = $"Anulación cobro venta {id.ToString()[..8]}";
            var reversals = ingresos.Count > 0
                ? ingresos.Select(x => new MovimientoCaja { SucursalId = charge.SucursalId, VentaId = charge.VentaId,
                    CobroVentaId = charge.Id, Tipo = TipoMovimiento.Retiro, Fecha = DateTimeOffset.UtcNow, Monto = x.Monto,
                    MonedaCobro = x.MonedaCobro, ImporteMonedaCobro = x.ImporteMonedaCobro, CotizacionAplicada = x.CotizacionAplicada,
                    CuentaCajaId = x.CuentaCajaId, GrupoPagoId = x.GrupoPagoId, Concepto = concepto, Usuario = UserName(user) }).ToList()
                : [new MovimientoCaja { SucursalId = charge.SucursalId, VentaId = charge.VentaId,
                    CobroVentaId = charge.Id, Tipo = TipoMovimiento.Retiro, Fecha = DateTimeOffset.UtcNow,
                    Monto = charge.ImporteUsd, MonedaCobro = charge.MonedaCobro, ImporteMonedaCobro = charge.ImporteMonedaCobro,
                    CotizacionAplicada = charge.Cotizacion, CuentaCajaId = await CajaDelCobro(db, charge, ct),
                    Concepto = concepto, Usuario = UserName(user) }];
            db.MovimientosCaja.AddRange(reversals); await db.SaveChangesAsync(ct); charge.MovimientoAnulacionId = reversals[0].Id;
            await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
            return (IResult)Results.Ok(new { charge.Id, charge.Anulado });
        });
    }

    /// <summary>La reversa va a la misma caja del cobro (la del cobro, o la de su movimiento si el cobro es anterior a las cajas).</summary>
    private static async Task<Guid> CajaDelCobro(AppDbContext db, CobroVenta charge, CancellationToken ct) =>
        charge.CuentaCajaId
        ?? await db.MovimientosCaja.IgnoreQueryFilters().Where(x => x.Id == charge.MovimientoCajaId).Select(x => (Guid?)x.CuentaCajaId).SingleOrDefaultAsync(ct)
        ?? Guid.Empty;

    private static Task<string?> NombreCaja(AppDbContext db, Guid cuentaId, CancellationToken ct) =>
        db.CuentasCaja.IgnoreQueryFilters().Where(x => x.Id == cuentaId).Select(x => x.Nombre).SingleOrDefaultAsync(ct);

    private static async Task<IResult> EnableTracking(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var sale = await VentaEndpoints.VisibleQuery(db.Ventas, user).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (sale is null) return Results.NotFound();
        if (sale.FormaPago == FormaPago.Cuotas || sale.Estado == EstadoVenta.Cancelada)
            return Results.Conflict(new { message = "El seguimiento solo puede activarse en ventas no canceladas y que no sean en cuotas." });
        if (sale.MontoEntrega >= sale.PrecioTotal)
            return Results.Conflict(new { message = "La venta no tiene saldo pendiente para controlar." });
        sale.SeguimientoSaldo = true; await db.SaveChangesAsync(ct);
        return Results.Ok(new { sale.Id, sale.SeguimientoSaldo });
    }

    private static async Task<IResult> Receipt(Guid id, Guid cobroId, ClaimsPrincipal user, AppDbContext db,
        SucursalBrandingService brandingService, CancellationToken ct)
    {
        if (!CanSeeAmounts(user)) return Results.Forbid();
        var sale = await VentaEndpoints.VisibleQuery(db.Ventas.AsNoTracking(), user)
            .Include(x => x.Cliente).Include(x => x.TipoCesped)
            .SingleOrDefaultAsync(x => x.Id == id, ct);
        if (sale is null) return Results.NotFound();
        var charge = await db.CobrosVenta.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == cobroId && x.VentaId == id, ct);
        if (charge is null) return Results.NotFound();
        charge.Venta = sale;
        var branding = await brandingService.GetAsync(charge.SucursalId, ct);
        if (branding is null) return Results.NotFound();
        var branch = await db.Sucursales.AsNoTracking().SingleAsync(x => x.Id == charge.SucursalId, ct);
        var partesRecibo = await PartesRecibo(db, charge, ct);
        var previous = await db.CobrosVenta.AsNoTracking().Where(x => x.VentaId == id && !x.Anulado &&
            (x.FechaCobro < charge.FechaCobro || x.FechaCobro == charge.FechaCobro && x.CreatedAt <= charge.CreatedAt))
            .SumAsync(x => (decimal?)x.ImporteUsd, ct) ?? 0m;
        var remaining = VentaSaldo.Calcular(charge.Venta.PrecioTotal, charge.Venta.MontoEntrega, previous);
        var lineas = JsonSerializer.Deserialize<List<VentaLineaCommand>>(sale.LineasJson ?? "[]") ?? [];
        var productIds = lineas.Select(x => x.TipoCespedId).Append(sale.TipoCespedId).Distinct().ToArray();
        var productNames = await db.TiposCesped.AsNoTracking().Where(x => productIds.Contains(x.Id))
            .Select(x => x.Nombre).ToListAsync(ct);
        var products = string.Join(", ", productNames.DefaultIfEmpty(sale.TipoCesped.Nombre));
        var data = new ReciboData(
            charge.SucursalId, branding.Logo is not null, branding.Logo, charge.NumeroRecibo,
            branch.PuntoVentaAfip, charge.FechaCobro, ReciboDataFactory.Emisor(branch, branding),
            ReciboDataFactory.Cliente(sale.Cliente), new ReciboCuotaDto(0, null, products),
            new ReciboPagoDto(charge.ImporteUsd, charge.MedioPago,
                NumerosEnLetras.ConvertirDolares(charge.ImporteUsd),
                charge.MonedaCobro == MonedaCaja.USD && partesRecibo is null ? charge.Cotizacion : null,
                charge.MonedaCobro, charge.ImporteMonedaCobro, charge.Cotizacion,
                Caja: branch.UsaCuentasCaja ? await NombreCaja(db, await CajaDelCobro(db, charge, ct), ct) : null,
                Partes: partesRecibo),
            Concepto: $"PAGO A CUENTA {products.ToUpperInvariant()}",
            Observaciones: $"COBRO DE SALDO DE LA VENTA DEL {sale.FechaVenta:dd/MM/yyyy}",
            SaldoRestante: remaining, Anulado: charge.Anulado,
            MotivoAnulacion: charge.MotivoAnulacion,
            FechaAnulacion: charge.AnuladoAt.HasValue ? FechaArgentina.Hoy(charge.AnuladoAt.Value) : null);
        var bytes = CuotaReciboPdf.Generate(data);
        return Results.File(bytes, "application/pdf", $"Recibo-{charge.NumeroRecibo:00000000}.pdf");
    }

    /// <summary>Datos del recibo de un cobro de saldo (expuesto para tests y para el PDF).</summary>
    private static async Task<List<ReciboPagoParteDto>?> PartesRecibo(AppDbContext db, CobroVenta charge, CancellationToken ct)
    {
        var ingresos = await db.MovimientosCaja.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.CobroVentaId == charge.Id && x.Tipo == TipoMovimiento.Ingreso)
            .OrderBy(x => x.Fecha).ToListAsync(ct);
        return await ReciboDataFactory.Partes(db, ingresos, ct);
    }

    private static Dictionary<string, string[]> Validate(RegistrarCobroVentaRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.ImporteUsd <= 0) errors["importeUsd"] = ["El importe debe ser mayor que cero."];
        else if (decimal.Round(request.ImporteUsd, 2) != request.ImporteUsd)
            errors["importeUsd"] = ["El importe admite hasta 2 decimales."];
        var currency = request.MonedaCobro.HasValue && request.Pagos is not { Count: > 0 }
            ? MonedaCajaService.Validate(request.MonedaCobro.Value, request.Cotizacion) : null;
        if (currency is not null) errors["cotizacion"] = [currency];
        else if (request.Cotizacion.HasValue && request.Cotizacion <= 0)
            errors["cotizacion"] = ["La cotización debe ser mayor que cero."];
        if (string.IsNullOrWhiteSpace(request.MedioPago) || request.MedioPago.Trim().Length > 100)
            errors["medioPago"] = ["Seleccioná un medio de pago válido."];
        if (request.Observaciones?.Trim().Length > 500) errors["observaciones"] = ["Las observaciones admiten hasta 500 caracteres."];
        return errors;
    }
    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string UserName(ClaimsPrincipal user) => user.Identity?.Name ?? user.FindFirstValue("usuario") ?? "sistema";
}
