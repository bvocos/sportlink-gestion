using System.Data;
using System.Security.Claims;
using System.Text;
using Api.Shared.Common;
using Api.Shared.Database;
using Api.Features.Auth;
using Api.Features.Cotizaciones;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using System.Text.Json.Serialization;

namespace Api.Features.Cuotas;

// El operador ingresa Importe en USD; para ARS el servidor calcula los pesos con la cotización indicada.
public record PagoRequest(decimal Importe, string MedioPago, DateOnly FechaPago,
    MonedaCaja? MonedaCobro = null, decimal? Cotizacion = null, Guid? CuentaCajaId = null,
    IReadOnlyList<PagoParteRequest>? Pagos = null);
public record ActualizarVencimientoRequest(DateOnly FechaVencimiento);

public static class CuotaEndpoints
{
    internal static string? ValidatePayment(decimal importe, decimal saldoPendiente)
    {
        if (importe <= 0) return "El importe debe ser mayor a cero.";
        if (importe > saldoPendiente) return FormatoArgentina.Texto($"El pago no puede superar el saldo pendiente de USD {saldoPendiente:N2}.");
        return null;
    }
    internal static string? ValidateCancellation(decimal importePagado, decimal importePactado)
    {
        if (importePagado <= 0) return "La cuota no tiene pagos para anular.";
        if (importePagado < importePactado) return "Sólo se puede anular una cuota completamente abonada.";
        return null;
    }
    internal static string? ValidateDueDate(DateOnly fechaVencimiento) =>
        fechaVencimiento == default ? "Ingresá una fecha de vencimiento válida." : null;
    internal static IQueryable<Cuota> VisibleQuery(IQueryable<Cuota> query, ClaimsPrincipal user,
        Guid? sucursalId = null) => query.WhereVisibleParaUsuario(user, sucursalId);
    internal static bool PuedeVerMontos(ClaimsPrincipal user) => user.IsInRole("Administrador") || PermisosMatriz.DesdeClaims(user).PuedeVerMontos("cuotas");
    internal static int NextReceiptNumber(int? currentMaximum) => (currentMaximum ?? 0) + 1;

    public static void MapCuotaEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/cuotas").WithTags("Cuotas");
        group.MapGet("/pendientes", (Guid? sucursalId, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) => List(user, db, false, sucursalId, ct)).RequirePermiso("cuotas", "ver");
        group.MapGet("/pendientes/resumen", ResumenPendiente).RequirePermiso("cuotas", "ver");
        group.MapGet("/abonadas", (Guid? sucursalId, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) => List(user, db, true, sucursalId, ct)).RequirePermiso("cuotas", "ver");
        group.MapPut("/{id:guid}/vencimiento", ActualizarVencimiento).RequirePermiso("cuotas", "editar");
        group.MapPost("/{id:guid}/pagos", RegistrarPago).RequirePermiso("cuotas", "registrarPago");
        group.MapPost("/{id:guid}/anular-pago", AnularPago).RequirePermiso("cuotas", "anularPago");
        group.MapGet("/{id:guid}/recibo", GenerarRecibo).RequirePermiso("cuotas", "ver");
        group.MapGet("/{id:guid}/comprobante", ObtenerComprobante).RequirePermiso("cuotas", "ver");
    }

    private static async Task<IResult> List(ClaimsPrincipal user, AppDbContext db, bool abonadas, Guid? sucursalId, CancellationToken ct)
    {
        var query = VisibleQuery(db.Cuotas.AsNoTracking(), user, sucursalId)
            .Include(x => x.Venta).ThenInclude(x => x.Cliente)
            .Include(x => x.Venta).ThenInclude(x => x.TipoCesped)
            // Abonadas: con algún cobro (las que quedaron en $0 por un pago adelantado no se listan).
            .Where(x => abonadas ? x.ImportePagado > 0 && x.ImportePagado >= x.ImportePactado : x.ImportePagado < x.ImportePactado);
        var rows = await query.OrderByDescending(x => abonadas ? x.FechaPago : null).ThenBy(x => x.FechaVencimiento)
            .Select(x => new { x.Id, x.VentaId, x.SucursalId, cliente = x.Venta.Cliente.Nombre + " " + x.Venta.Cliente.Apellido,
                fechaVenta = x.Venta.FechaVenta, tipoCesped = x.Venta.TipoCesped.Nombre, totalVenta = x.Venta.PrecioTotal,
                x.Numero, x.FechaVencimiento, x.FechaPago, fechaImpacto = x.UpdatedAt ?? x.CreatedAt, x.MedioPago,
                x.ImportePactado, x.ImportePagado,
                estado = abonadas ? EstadoCuota.Pagada : x.FechaVencimiento < FechaArgentina.Hoy() && x.Estado != EstadoCuota.Pagada ? EstadoCuota.Vencida : x.Estado })
            .ToListAsync(ct);
        var verMontos = PuedeVerMontos(user);
        // San Francisco: saldo total de cada venta y cuotas abiertas, para mostrar el recálculo al cobrar.
        var ventasRecalculo = abonadas ? new List<Guid>() : rows.Where(x => PlanCuotas.UsaRecalculo(x.SucursalId)).Select(x => x.VentaId).Distinct().ToList();
        var planes = ventasRecalculo.Count == 0 ? new Dictionary<Guid, List<Cuota>>()
            : (await VisibleQuery(db.Cuotas.AsNoTracking(), user, sucursalId)
                .Where(x => ventasRecalculo.Contains(x.VentaId)).ToListAsync(ct))
                .GroupBy(x => x.VentaId).ToDictionary(g => g.Key, g => g.ToList());
        return Results.Ok(rows.Select(x => new
        {
            x.Id, x.VentaId, x.cliente, x.fechaVenta, x.tipoCesped,
            totalVenta = verMontos ? (decimal?)x.totalVenta : null,
            x.Numero, x.FechaVencimiento, x.FechaPago, x.fechaImpacto, x.MedioPago,
            importePactado = verMontos ? (decimal?)x.ImportePactado : null,
            importePagado = verMontos ? (decimal?)x.ImportePagado : null,
            saldoPendiente = verMontos ? (decimal?)(x.ImportePactado - x.ImportePagado) : null,
            x.estado,
            recalculaCuotas = PlanCuotas.UsaRecalculo(x.SucursalId),
            saldoVenta = verMontos && planes.TryGetValue(x.VentaId, out var plan) ? (decimal?)PlanCuotas.Saldo(plan) : null,
            cuotasRestantes = planes.TryGetValue(x.VentaId, out var cuotas)
                ? cuotas.Count(c => c.Id != x.Id && PlanCuotas.EstaAbierta(c)) : 0
        }));
    }

    private static async Task<IResult> ResumenPendiente(string? buscar, Guid? sucursalId, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var query = VisibleQuery(db.Cuotas.AsNoTracking(), user, sucursalId).Where(x => x.ImportePagado < x.ImportePactado);
        var term = buscar?.Trim();
        if (!string.IsNullOrWhiteSpace(term))
            query = query.Where(x => (x.Venta.Cliente.Nombre + " " + x.Venta.Cliente.Apellido).ToLower().Contains(term.ToLower()));
        var resumen = await query.GroupBy(_ => 1)
            .Select(g => new { cantidad = g.Count(), totalPendiente = g.Sum(x => x.ImportePactado - x.ImportePagado) })
            .SingleOrDefaultAsync(ct);
        if (!PuedeVerMontos(user)) return Results.Ok(new { cantidad = resumen?.cantidad ?? 0, totalPendiente = (decimal?)null });
        return Results.Ok(new { cantidad = resumen?.cantidad ?? 0, totalPendiente = (decimal?)(resumen?.totalPendiente ?? 0m) });
    }

    private static async Task<IResult> RegistrarPago(Guid id, PagoRequest request, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var medioPago = request.MedioPago?.Trim();
        if (string.IsNullOrWhiteSpace(medioPago) || medioPago.Length > 100)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["medioPago"] = ["Seleccioná un medio de pago válido."] });
        var cuotaBranch = await VisibleQuery(db.Cuotas.AsNoTracking(), user).Where(x => x.Id == id)
            .Select(x => (Guid?)x.SucursalId).SingleOrDefaultAsync(ct);
        if (cuotaBranch is null) return Results.NotFound();
        // Con Pagos: pago dividido en cajas (sobre el total Importe). Sin Pagos: una sola caja (Fase 1).
        IReadOnlyList<ParteResuelta> partes;
        if (request.Pagos is { Count: > 0 } pagos)
        {
            var r = await CuentasCajaService.ResolverPartes(db, cuotaBranch.Value, pagos, request.Importe, request.Cotizacion, ct);
            if (r.Error is not null) return Results.ValidationProblem(new Dictionary<string, string[]> { [r.Campo] = [r.Error] });
            partes = r.Partes;
        }
        else
        {
            var resuelta = await CuentasCajaService.ResolverCaja(db, cuotaBranch.Value, request.CuentaCajaId, request.MonedaCobro, ct);
            if (resuelta.Error is not null)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["cuentaCajaId"] = [resuelta.Error] });
            var currencyError = MonedaCajaService.Validate(resuelta.Cuenta!.Moneda, request.Cotizacion);
            if (currencyError is not null)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["cotizacion"] = [currencyError] });
            if (request.Importe > 0)
                partes = [CuentasCajaService.UnaParte(resuelta.Cuenta, request.Importe,
                    resuelta.Cuenta.Moneda == MonedaCaja.ARS ? request.Cotizacion : null)];
            else partes = [];
        }
        await CuentasCajaService.GuardarCajasNuevas(db, partes, ct);
        var strategy = db.Database.CreateExecutionStrategy();
        var attempt = 0;
        return await strategy.ExecuteAsync(async () =>
        {
            if (attempt++ > 0) db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var cuota = await VisibleQuery(db.Cuotas, user).SingleOrDefaultAsync(x => x.Id == id, ct);
            if (cuota is null) return (IResult)Results.NotFound();
            string? paymentError;
            if (PlanCuotas.UsaRecalculo(cuota.SucursalId))
            {
                // San Francisco: un importe distinto al de la cuota recalcula las cuotas pendientes de la venta.
                var cuotasVenta = await db.Cuotas.Where(x => x.VentaId == cuota.VentaId).ToListAsync(ct);
                paymentError = PlanCuotas.AplicarPago(cuota, cuotasVenta, request.Importe);
            }
            else
            {
                paymentError = ValidatePayment(request.Importe, cuota.ImportePactado - cuota.ImportePagado);
                if (paymentError is null)
                {
                    cuota.ImportePagado += request.Importe;
                    cuota.Estado = cuota.ImportePagado >= cuota.ImportePactado ? EstadoCuota.Pagada : EstadoCuota.PagadaParcial;
                }
            }
            if (paymentError is not null)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["importe"] = [paymentError] });
            cuota.FechaPago = request.FechaPago; cuota.MedioPago = medioPago;
            var ultimoNumeroRecibo = await db.MovimientosCaja
                .Where(x => x.SucursalId == cuota.SucursalId && x.NumeroRecibo != null)
                .MaxAsync(x => (int?)x.NumeroRecibo, ct) ?? 0;
            // El recálculo (o no) ya se aplicó una vez sobre el total; ahora un ingreso por caja, recibo solo en la primera.
            var usuario = UserName(user);
            db.MovimientosCaja.AddRange(CuentasCajaService.Ingresos(partes, () => new MovimientoCaja
            {
                Fecha = DateTimeOffset.UtcNow, Concepto = $"Pago cuota {cuota.Numero}", Usuario = usuario,
                CuotaId = cuota.Id, VentaId = cuota.VentaId, SucursalId = cuota.SucursalId
            }, NextReceiptNumber(ultimoNumeroRecibo)));
            await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
            return Results.Ok(new { cuota.Id, cuota.ImportePagado, cuota.Estado });
        });
    }

    private static async Task<IResult> AnularPago(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var cuota = await VisibleQuery(db.Cuotas, user).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (cuota is null) return Results.NotFound();
        var cancellationError = ValidateCancellation(cuota.ImportePagado, cuota.ImportePactado);
        if (cancellationError is not null) return Results.Conflict(new { message = cancellationError });
        var importeAnulado = cuota.ImportePagado;
        cuota.FechaPago = null; cuota.MedioPago = null;
        if (PlanCuotas.UsaRecalculo(cuota.SucursalId))
        {
            // San Francisco: la cuota vuelve a pendiente y el saldo se reparte otra vez entre las pendientes.
            var cuotasVenta = await db.Cuotas.Where(x => x.VentaId == cuota.VentaId).ToListAsync(ct);
            PlanCuotas.AplicarAnulacion(cuota, cuotasVenta);
        }
        else
        {
            cuota.ImportePagado = 0; cuota.Estado = EstadoCuota.Pendiente;
        }
        var movements = await db.MovimientosCaja.Where(x => x.CuotaId == cuota.Id).ToListAsync(ct);
        var reversals = movements.Where(x => x.Tipo == TipoMovimiento.Retiro &&
            x.Concepto.StartsWith("Anulación cobro cuota"))
            .GroupBy(x => new { x.CuentaCajaId, x.MonedaCobro, x.CotizacionAplicada })
            .ToDictionary(x => x.Key, x => new { Monto = x.Sum(y => y.Monto), Importe = x.Sum(y => y.ImporteMonedaCobro) });
        // La reversa de cada cobro va a la misma caja del ingreso, descontando lo ya revertido en esa caja.
        foreach (var group in movements.Where(x => x.Tipo == TipoMovimiento.Ingreso)
                     .GroupBy(x => new { x.CuentaCajaId, x.MonedaCobro, x.CotizacionAplicada }))
        {
            reversals.TryGetValue(group.Key, out var reversed);
            var monto = group.Sum(x => x.Monto) - (reversed?.Monto ?? 0);
            var importe = group.Sum(x => x.ImporteMonedaCobro) - (reversed?.Importe ?? 0);
            if (monto <= 0 || importe <= 0) continue;
            db.MovimientosCaja.Add(new MovimientoCaja { Tipo = TipoMovimiento.Retiro, Fecha = DateTimeOffset.UtcNow,
                Monto = monto, ImporteMonedaCobro = importe, MonedaCobro = group.Key.MonedaCobro, CuentaCajaId = group.Key.CuentaCajaId,
                CotizacionAplicada = group.Key.MonedaCobro == MonedaCaja.ARS ? group.Key.CotizacionAplicada : null,
                Concepto = $"Anulación cobro cuota {cuota.Numero}", Usuario = UserName(user),
                CuotaId = cuota.Id, VentaId = cuota.VentaId, SucursalId = cuota.SucursalId });
        }
        await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        return Results.Ok(new { cuota.Id, importeAnulado, cuota.Estado });
        });
    }

    private static async Task<IResult> ActualizarVencimiento(Guid id, ActualizarVencimientoRequest request,
        ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var dueDateError = ValidateDueDate(request.FechaVencimiento);
        if (dueDateError is not null)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["fechaVencimiento"] = [dueDateError] });
        var cuota = await VisibleQuery(db.Cuotas, user).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (cuota is null) return Results.NotFound();
        cuota.FechaVencimiento = request.FechaVencimiento;
        await db.SaveChangesAsync(ct);
        return Results.Ok(new { cuota.Id, cuota.FechaVencimiento });
    }

    private static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirstValue("usuario") ?? "sistema";

    private static async Task<ReciboData?> ObtenerDatosRecibo(
        Guid id, ClaimsPrincipal user, AppDbContext db,
        DolarBlueService dolarBlueService, SucursalBrandingService brandingService, CancellationToken ct)
    {
        var cuota = await VisibleQuery(db.Cuotas.AsNoTracking(), user)
            .Include(x => x.Venta).ThenInclude(x => x.Cliente)
            .Include(x => x.Venta).ThenInclude(x => x.TipoCesped)
            .Include(x => x.Sucursal)
            .SingleOrDefaultAsync(x => x.Id == id, ct);
        if (cuota is null) return null;

        var movimiento = await db.MovimientosCaja.AsNoTracking()
            .Where(x => x.CuotaId == id && x.Tipo == TipoMovimiento.Ingreso)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.NumeroRecibo != null)
            .FirstOrDefaultAsync(ct);
        if (movimiento is null) return null;
        // Pago dividido: el acto son todas las partes del grupo; el número de recibo está en la primera.
        var partesActo = movimiento.GrupoPagoId.HasValue
            ? await db.MovimientosCaja.AsNoTracking()
                .Where(x => x.GrupoPagoId == movimiento.GrupoPagoId && x.Tipo == TipoMovimiento.Ingreso)
                .OrderBy(x => x.Fecha).ToListAsync(ct)
            : [movimiento];
        var partesRecibo = await ReciboDataFactory.Partes(db, partesActo, ct);
        if (partesRecibo is not null) movimiento = partesActo.FirstOrDefault(x => x.NumeroRecibo != null) ?? partesActo[0];

        var sucursal = cuota.Sucursal!;
        var branding = await brandingService.GetAsync(sucursal.Id, ct);
        if (branding is null) return null;
        var cliente = cuota.Venta.Cliente;
        var dolarBlue = partesActo.All(x => x.MonedaCobro == MonedaCaja.USD) ? await dolarBlueService.GetAsync(ct) : null;

        return new ReciboData(
            SucursalId: sucursal.Id,
            TieneLogo: branding.Logo is not null,
            Logo: branding.Logo,
            NumeroRecibo: movimiento.NumeroRecibo,
            PuntoVenta: sucursal.PuntoVentaAfip,
            Fecha: cuota.FechaPago ?? FechaArgentina.Hoy(),
            Empresa: ReciboDataFactory.Emisor(sucursal, branding),
            Cliente: ReciboDataFactory.Cliente(cliente),
            Cuota: new ReciboCuotaDto(
                Numero: cuota.Numero,
                TotalCuotas: cuota.Venta.CantidadCuotas,
                Producto: cuota.Venta.TipoCesped.Nombre),
            Pago: new ReciboPagoDto(
                Importe: cuota.ImportePagado,
                MedioPago: cuota.MedioPago ?? "Efectivo",
                ImporteEnLetras: NumerosEnLetras.ConvertirDolares(cuota.ImportePagado),
                CotizacionDolarBlueVenta: dolarBlue?.Venta,
                MonedaCobro: movimiento.MonedaCobro,
                ImporteMonedaCobro: movimiento.ImporteMonedaCobro,
                CotizacionAplicada: movimiento.CotizacionAplicada,
                Caja: sucursal.UsaCuentasCaja
                    ? await db.CuentasCaja.IgnoreQueryFilters().Where(x => x.Id == movimiento.CuentaCajaId).Select(x => x.Nombre).SingleOrDefaultAsync(ct)
                    : null,
                Partes: partesRecibo));
    }

    private static async Task<IResult> GenerarRecibo(
        Guid id, ClaimsPrincipal user, AppDbContext db,
        DolarBlueService dolarBlueService, SucursalBrandingService brandingService,
        ILoggerFactory loggerFactory, HttpContext http, CancellationToken ct)
    {
        var datos = await ObtenerDatosRecibo(id, user, db, dolarBlueService, brandingService, ct);
        if (datos is null) return Results.NotFound();
        byte[] bytes;
        try { bytes = CuotaReciboPdf.Generate(datos); }
        catch (Exception ex) when (datos.Logo is not null)
        {
            loggerFactory.CreateLogger("CuotaReciboPdf").LogWarning(ex,
                "No se pudo decodificar el logo de la sucursal {SucursalId}; se generará el recibo con texto.", datos.SucursalId);
            bytes = CuotaReciboPdf.Generate(datos with { Logo = null, TieneLogo = false });
        }
        http.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        return Results.File(bytes, "application/pdf",
            $"Recibo-Cuota-{datos.Cuota.Numero:00}-{datos.Fecha:yyyyMMdd}.pdf");
    }

    private static async Task<IResult> ObtenerComprobante(
        Guid id, ClaimsPrincipal user, AppDbContext db,
        DolarBlueService dolarBlueService, SucursalBrandingService brandingService, CancellationToken ct)
    {
        var datos = await ObtenerDatosRecibo(id, user, db, dolarBlueService, brandingService, ct);
        return datos is null ? Results.NotFound() : Results.Ok(datos);
    }
}

// ── Records ─────────────────────────────────────────────────────────────────────

internal sealed record ReciboEmisorDto(string RazonSocial, string Domicilio, string Localidad,
    string Telefono, string Email, string CUIT, string InicioActividades, string IngBrutos,
    string CondicionFiscal);

internal sealed record ReciboData(
    Guid SucursalId, bool TieneLogo, [property: JsonIgnore] byte[]? Logo,
    int? NumeroRecibo, int? PuntoVenta, DateOnly Fecha,
    ReciboEmisorDto Empresa, ReciboClienteDto Cliente, ReciboCuotaDto Cuota, ReciboPagoDto Pago,
    string? Concepto = null, string? Observaciones = null, decimal? SaldoRestante = null,
    bool Anulado = false, string? MotivoAnulacion = null, DateOnly? FechaAnulacion = null);

internal sealed record ReciboClienteDto(
    string NombreCompleto, string Domicilio, string Localidad,
    string Telefono, string CategoriaFiscal, string CUIT);

internal sealed record ReciboCuotaDto(int Numero, int? TotalCuotas, string Producto);

internal sealed record ReciboPagoDto(
    decimal Importe, string MedioPago, string ImporteEnLetras, decimal? CotizacionDolarBlueVenta,
    MonedaCaja MonedaCobro = MonedaCaja.USD, decimal ImporteMonedaCobro = 0, decimal? CotizacionAplicada = null,
    string? Caja = null, IReadOnlyList<ReciboPagoParteDto>? Partes = null);

/// <summary>Una parte de un cobro dividido en cajas, para el recibo.</summary>
internal sealed record ReciboPagoParteDto(string Caja, MonedaCaja Moneda, decimal ImporteUsd, decimal ImporteMoneda, decimal? Cotizacion);

internal static class ReciboDataFactory
{
    /// <summary>Partes del acto para el recibo; null si el cobro fue a una sola caja (recibo idéntico al de siempre).</summary>
    public static async Task<List<ReciboPagoParteDto>?> Partes(AppDbContext db, IReadOnlyList<MovimientoCaja> ingresos, CancellationToken ct)
    {
        if (ingresos.Count < 2) return null;
        var ids = ingresos.Select(x => x.CuentaCajaId).Distinct().ToList();
        var nombres = await db.CuentasCaja.IgnoreQueryFilters().AsNoTracking().Where(x => ids.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.Nombre, ct);
        return ingresos.Select(x => new ReciboPagoParteDto(nombres.GetValueOrDefault(x.CuentaCajaId) ?? "Caja", x.MonedaCobro,
            x.Monto, x.ImporteMonedaCobro, x.CotizacionAplicada)).ToList();
    }

    public static ReciboEmisorDto Emisor(Sucursal sucursal, SucursalBranding branding) => new(
        branding.RazonSocial, branding.Domicilio, branding.Localidad, branding.Telefono,
        branding.Email, branding.Cuit, sucursal.InicioActividades?.ToString("dd/MM/yyyy") ?? "",
        sucursal.IngresosBrutos ?? "", sucursal.CondicionIva ?? "");

    public static ReciboClienteDto Cliente(Cliente cliente)
    {
        var localidad = string.Join(", ", new[] { cliente.Localidad, cliente.Provincia }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var nombre = !string.IsNullOrWhiteSpace(cliente.RazonSocial)
            ? cliente.RazonSocial.ToUpperInvariant()
            : $"{cliente.Apellido.ToUpperInvariant()}, {cliente.Nombre.ToUpperInvariant()}";
        return new(nombre, cliente.Domicilio ?? "", localidad, cliente.Telefono ?? "",
            cliente.CondicionIva?.ToString() ?? "CONSUMIDOR FINAL", cliente.NumeroDocumento ?? "");
    }
}

// ── PDF Generator ────────────────────────────────────────────────────────────────

internal static class CuotaReciboPdf
{
    private static readonly System.Globalization.CultureInfo Ars =
        System.Globalization.CultureInfo.GetCultureInfo("es-AR");

    private static string M(decimal v) => $"USD {v.ToString("N2", Ars)}";

    internal static string LineaParte(ReciboPagoParteDto parte) => parte.Moneda == MonedaCaja.ARS
        ? $"{parte.Caja} — ARS {parte.ImporteMoneda.ToString("N2", Ars)} (cotización {parte.Cotizacion?.ToString("N2", Ars)})"
        : $"{parte.Caja} — USD {parte.ImporteUsd.ToString("N2", Ars)}";

    private static string Cotizacion(decimal? venta) => venta.HasValue
        ? $"El cambio del dólar es de ARS {venta.Value.ToString("N2", Ars)} por USD según el momento de emitir el comprobante."
        : "La cotización del dólar blue no estaba disponible al momento de emitir el comprobante.";

    public static byte[] Generate(ReciboData d)
    {
        QuestPDF.Settings.License = LicenseType.Evaluation;
        return Document.Create(c => c.Page(page =>
        {
            page.Size(PageSizes.A4);
            page.Margin(20);
            page.DefaultTextStyle(x => x.FontFamily("Arial").FontSize(9).FontColor(Colors.Black));

            page.Content().Border(1).BorderColor(Colors.Grey.Darken4).Column(main =>
            {
                // ── TOP HEADER ──────────────────────────────────────────────────
                main.Item().BorderBottom(1).BorderColor(Colors.Grey.Darken4).Row(r =>
                {
                    // Left: Logo + company info stacked
                    r.RelativeItem(5).BorderRight(1).BorderColor(Colors.Grey.Darken4).Column(left =>
                    {
                        if (d.Logo is not null)
                            left.Item().BorderBottom(1).BorderColor(Colors.Grey.Darken4)
                                .Padding(8).Height(52).Image(d.Logo).FitArea();
                        else
                            left.Item().BorderBottom(1).BorderColor(Colors.Grey.Darken4)
                                .Padding(8).Height(52).AlignCenter().AlignMiddle()
                                .Text(d.Empresa.RazonSocial).FontSize(16).Bold();

                        left.Item().Padding(6).Column(col =>
                        {
                            col.Spacing(1);
                            col.Item().Text(d.Empresa.RazonSocial).Bold();
                            if (!string.IsNullOrWhiteSpace(d.Empresa.Domicilio))
                                col.Item().Text(d.Empresa.Domicilio);
                            if (!string.IsNullOrWhiteSpace(d.Empresa.Localidad))
                                col.Item().Text(d.Empresa.Localidad);
                            if (!string.IsNullOrWhiteSpace(d.Empresa.Telefono))
                                col.Item().Text($"TELEFONO: {d.Empresa.Telefono}");
                            if (!string.IsNullOrWhiteSpace(d.Empresa.Email))
                                col.Item().Text(d.Empresa.Email);
                        });
                    });

                    // Center: X box spans full height
                    r.ConstantItem(55).BorderRight(1).BorderColor(Colors.Grey.Darken4)
                        .AlignCenter().AlignMiddle()
                        .Text("X").FontSize(28).Bold();

                    // Right: RECIBO title + fiscal info stacked
                    r.RelativeItem(7).Column(right =>
                    {
                        right.Item().BorderBottom(1).BorderColor(Colors.Grey.Darken4).Padding(8).Column(col =>
                        {
                            col.Spacing(2);
                            col.Item().AlignRight().Text("DOCUMENTO NO VALIDO COMO FACTURA").FontSize(7.5f);
                            col.Item().AlignRight().Text("RECIBO").FontSize(22).Bold();
                            var numero = d.NumeroRecibo.HasValue
                                ? d.PuntoVenta.HasValue
                                    ? $"N° {d.PuntoVenta:00000}- {d.NumeroRecibo:00000000}"
                                    : $"N° {d.NumeroRecibo:00000000}"
                                : "";
                            if (numero.Length > 0)
                                col.Item().AlignRight().Text(numero).FontSize(11);
                            col.Item().AlignRight()
                                .Text($"FECHA: {d.Fecha:dd/MM/yyyy}").FontSize(11).Bold();
                        });

                        right.Item().Padding(6).Column(col =>
                        {
                            col.Spacing(2);
                            if (!string.IsNullOrWhiteSpace(d.Empresa.CondicionFiscal) ||
                                !string.IsNullOrWhiteSpace(d.Empresa.CUIT))
                                col.Item().Row(rr =>
                                {
                                    rr.RelativeItem().Text(d.Empresa.CondicionFiscal).Bold();
                                    rr.AutoItem().Text(string.IsNullOrWhiteSpace(d.Empresa.CUIT) ? "" : $"C.U.I.T.: {d.Empresa.CUIT}");
                                });
                            if (!string.IsNullOrWhiteSpace(d.Empresa.InicioActividades))
                                col.Item().Text($"INICIO ACT.: {d.Empresa.InicioActividades}");
                            if (!string.IsNullOrWhiteSpace(d.Empresa.IngBrutos))
                                col.Item().Text($"ING. BRUTOS: {d.Empresa.IngBrutos}");
                        });
                    });
                });

                // ── CLIENT INFO ─────────────────────────────────────────────────
                void LabelRow(string label, string value) =>
                    main.Item().BorderBottom(1).BorderColor(Colors.Grey.Darken4).Padding(3).Row(r =>
                    {
                        r.AutoItem().Text(label).Bold();
                        r.RelativeItem().PaddingLeft(4).Text(value);
                    });

                LabelRow("SEÑOR/ES:", d.Cliente.NombreCompleto);
                LabelRow("DOMICILIO:", d.Cliente.Domicilio);
                LabelRow("LOCALIDAD:", d.Cliente.Localidad);

                main.Item().BorderBottom(1).BorderColor(Colors.Grey.Darken4).Row(r =>
                {
                    r.RelativeItem(3).Padding(3).Row(rr =>
                    {
                        rr.AutoItem().Text("CATEGORIA FISCAL: ").Bold();
                        rr.RelativeItem().Text(d.Cliente.CategoriaFiscal);
                    });
                    r.ConstantItem(1).Background(Colors.Grey.Darken4);
                    r.RelativeItem(2).Padding(3).Row(rr =>
                    {
                        rr.AutoItem().Text("C.U.I.T.: ").Bold();
                        rr.RelativeItem().Text(d.Cliente.CUIT);
                    });
                });

                LabelRow("TELEFONOS:", d.Cliente.Telefono);
                LabelRow("CONCEPTO:", d.Concepto ?? $"PAGO A CUENTA {d.Cuota.Producto.ToUpper()}");
                LabelRow("OBSERVACIONES:", d.Observaciones ??
                    $"COBRO DE CUOTA {d.Cuota.Numero} DE {d.Cuota.TotalCuotas?.ToString() ?? "?"}");

                if (d.Anulado)
                    main.Item().BorderBottom(1).BorderColor(Colors.Red.Darken2).Background(Colors.Red.Lighten4)
                        .Padding(7).AlignCenter().Text("ANULADO").FontColor(Colors.Red.Darken2).FontSize(18).Bold();

                main.Item().BorderBottom(1).BorderColor(Colors.Grey.Darken4).Height(6);

                // ── PAYMENT TABLE ────────────────────────────────────────────────
                main.Item().Background(Colors.Grey.Lighten2).BorderBottom(1).BorderColor(Colors.Grey.Darken4)
                    .Padding(4).AlignCenter().Text("DETALLE DE PAGOS RECIBIDOS").Bold();

                main.Item().BorderBottom(1).BorderColor(Colors.Grey.Darken4).Row(r =>
                {
                    r.RelativeItem().Padding(5).Text(d.Pago.MedioPago.ToUpper());
                    r.ConstantItem(1).Background(Colors.Grey.Darken4);
                    r.ConstantItem(115).Padding(5).AlignRight().Text(M(d.Pago.Importe)).Bold();
                });

                if (d.Pago.Partes is { Count: > 1 } partes)
                {
                    // Cobro dividido: una línea por caja. Con pesos de por medio ya hay cotización real (sin leyenda del blue).
                    main.Item().BorderBottom(1).BorderColor(Colors.Grey.Lighten1).Padding(5).Text("FORMA DE COBRO").FontSize(8).Bold();
                    foreach (var parte in partes)
                        main.Item().BorderBottom(1).BorderColor(Colors.Grey.Lighten1).PaddingHorizontal(5).PaddingVertical(3)
                            .Text(LineaParte(parte)).FontSize(8);
                    if (partes.All(x => x.Moneda == MonedaCaja.USD))
                        main.Item().BorderBottom(1).BorderColor(Colors.Grey.Lighten1)
                            .Padding(5).Text(Cotizacion(d.Pago.CotizacionDolarBlueVenta)).FontSize(8);
                }
                else
                {
                    var exchangeText = d.Pago.MonedaCobro == MonedaCaja.ARS
                        ? FormatoArgentina.Texto($"Cobrado en pesos: ARS {d.Pago.ImporteMonedaCobro:N2} (cotización {d.Pago.CotizacionAplicada:N4})")
                        : Cotizacion(d.Pago.CotizacionDolarBlueVenta);
                    main.Item().BorderBottom(1).BorderColor(Colors.Grey.Lighten1)
                        .Padding(5).Text(exchangeText).FontSize(8);
                }

                if (d.Pago.Partes is not { Count: > 1 } && !string.IsNullOrWhiteSpace(d.Pago.Caja))
                    main.Item().BorderBottom(1).BorderColor(Colors.Grey.Lighten1)
                        .Padding(5).Text($"Caja: {d.Pago.Caja}").FontSize(8);

                if (d.SaldoRestante.HasValue)
                    main.Item().BorderBottom(1).BorderColor(Colors.Grey.Lighten1)
                        .Padding(5).AlignRight().Text($"SALDO RESTANTE: {M(d.SaldoRestante.Value)}").Bold();

                for (var i = 0; i < 3; i++)
                    main.Item().BorderBottom(1).BorderColor(Colors.Grey.Lighten1).Height(14);

                main.Item().BorderTop(1).BorderColor(Colors.Grey.Darken4).Row(r =>
                {
                    r.RelativeItem();
                    r.ConstantItem(1).Background(Colors.Grey.Darken4);
                    r.ConstantItem(240).Row(rr =>
                    {
                        rr.RelativeItem().BorderRight(1).BorderColor(Colors.Grey.Darken4)
                            .Padding(4).AlignRight().Text("TOTAL RECIBIDO:").Bold();
                        rr.ConstantItem(115).Padding(4).AlignRight().Text(M(d.Pago.Importe)).Bold();
                    });
                });

                if (d.Anulado)
                    main.Item().BorderTop(1).BorderColor(Colors.Red.Darken2).Padding(6)
                        .Text($"ANULADO el {d.FechaAnulacion:dd/MM/yyyy}. Motivo: {d.MotivoAnulacion}")
                        .FontColor(Colors.Red.Darken2).Bold();

                // ── AMOUNT IN WORDS ──────────────────────────────────────────────
                main.Item().BorderTop(1).BorderColor(Colors.Grey.Darken4).Padding(8)
                    .DefaultTextStyle(s => s.FontSize(8.5f))
                    .Text(t =>
                    {
                        t.Span("Recibimos la suma de ");
                        t.Span(d.Pago.ImporteEnLetras).Bold();
                        t.Span(" en concepto de los items detallados anteriormente");
                    });

                // ── TOTAL ────────────────────────────────────────────────────────
                main.Item().BorderTop(1).BorderColor(Colors.Grey.Darken4).Row(r =>
                {
                    r.RelativeItem();
                    r.ConstantItem(180).Padding(8).Row(rr =>
                    {
                        rr.RelativeItem().Text("TOTAL:").Bold().FontSize(11);
                        rr.AutoItem().AlignRight().Text(M(d.Pago.Importe)).FontSize(12).Bold();
                    });
                });
            });
        })).GeneratePdf();
    }
}

// ── Conversor de números a letras (español) ───────────────────────────────────────

internal static class NumerosEnLetras
{
    private static readonly string[] Uni =
        ["", "un", "dos", "tres", "cuatro", "cinco", "seis", "siete", "ocho", "nueve",
         "diez", "once", "doce", "trece", "catorce", "quince", "dieciséis",
         "diecisiete", "dieciocho", "diecinueve"];
    private static readonly string[] Dec =
        ["", "", "veinte", "treinta", "cuarenta", "cincuenta",
         "sesenta", "setenta", "ochenta", "noventa"];
    private static readonly string[] Cen =
        ["", "ciento", "doscientos", "trescientos", "cuatrocientos", "quinientos",
         "seiscientos", "setecientos", "ochocientos", "novecientos"];

    private static string Grupos(long n)
    {
        if (n <= 0) return "";
        var sb = new StringBuilder();

        if (n >= 1_000_000_000)
        {
            var m = n / 1_000_000_000;
            sb.Append(m == 1 ? "mil" : Grupos(m).Trim() + " mil");
            sb.Append(" millones ");
            n %= 1_000_000_000;
        }

        if (n >= 1_000_000)
        {
            var m = n / 1_000_000;
            sb.Append(m == 1 ? "un millón " : Grupos(m).Trim() + " millones ");
            n %= 1_000_000;
        }

        if (n >= 1000)
        {
            var m = n / 1000;
            sb.Append(m == 1 ? "mil " : Grupos(m).Trim() + " mil ");
            n %= 1000;
        }

        if (n >= 100)
        {
            sb.Append(n == 100 ? "cien " : Cen[n / 100] + " ");
            n %= 100;
        }

        if (n >= 20)
        {
            if (n is >= 21 and <= 29)
                sb.Append(n % 10 == 0 ? "veinte" : "veinti" + (n % 10 == 1 ? "ún" : Uni[n % 10]));
            else
            {
                sb.Append(Dec[n / 10]);
                if (n % 10 > 0) { sb.Append(" y "); sb.Append(Uni[n % 10]); }
            }
            sb.Append(' ');
        }
        else if (n > 0)
        {
            sb.Append(Uni[n]); sb.Append(' ');
        }

        return sb.ToString();
    }

    public static string ConvertirDolares(decimal importe)
    {
        var redondeado = Math.Round(Math.Max(importe, 0), 2, MidpointRounding.AwayFromZero);
        var entero = (long)Math.Floor(redondeado);
        var centavos = (int)((redondeado - entero) * 100);
        var texto = Grupos(entero).Trim();
        var terminaEnMillon = texto.EndsWith("millón") || texto.EndsWith("millones");
        var dolares = entero switch
        {
            0 => "cero dólares",
            1 => "un dólar",
            _ => $"{texto} {(terminaEnMillon ? "de " : "")}dólares"
        };
        var textoCentavos = centavos == 0 ? "cero" : Grupos(centavos).Trim();
        var unidadCentavos = centavos == 1 ? "centavo" : "centavos";
        return $"{dolares} con {textoCentavos} {unidadCentavos}";
    }
}
