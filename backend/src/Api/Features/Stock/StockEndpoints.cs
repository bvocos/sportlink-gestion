using System.Security.Claims;
using System.Text.Json;
using System.Data;
using Api.Shared.Common;
using Api.Shared.Database;
using Api.Features.Auth;
using Microsoft.EntityFrameworkCore;

namespace Api.Features.Stock;

public record IngresoStockRequest(Guid DepositoId, Guid TipoCespedId, decimal CantidadM2, string? Observaciones, Guid? ImportacionId = null, string? Color = null);
public record AjusteStockRequest(Guid DepositoId, Guid TipoCespedId, decimal NuevoStockM2, string? Observaciones, Guid? ImportacionId = null, string? Color = null);
public record RolloLoteRequest(char Posicion, string CodigoBarra, decimal CantidadM2);
public record IngresoLoteRequest(Guid DepositoId, Guid TipoCespedId, string? Color, IReadOnlyList<RolloLoteRequest>? Rollos, string? Observaciones, Guid? ImportacionId = null);
public record ReasignarImportacionRequest(Guid DepositoId, Guid TipoCespedId, Guid? DesdeImportacionId,
    Guid? HaciaImportacionId, decimal CantidadM2, string? Observaciones, string? DesdeColor = null, string? HaciaColor = null);
public record ReasignarVarianteRequest(Guid DepositoId, Guid TipoCespedId, string ColorDestino,
    decimal CantidadM2, string? Observaciones);
internal record StockAuthorizationFailure(int StatusCode, string Message);

public static class StockEndpoints
{
    private const string RestrictedDepositMessage = "Sólo podés cargar ingresos en el depósito de tu sucursal.";

    public static void MapStockEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/stock").WithTags("Stock");
        group.MapGet("/", GetStock).RequirePermiso("stock", "ver");
        group.MapGet("/movimientos", GetMovimientos).RequirePermiso("stock", "ver");
        group.MapPost("/ingresos", RegisterIngreso).RequirePermiso("stock", "crear");
        group.MapPost("/lotes", RegisterLote).RequirePermiso("stock", "crear");
        group.MapPost("/ajustes", RegisterAjuste).RequirePermiso("stock", "editar");
        group.MapPost("/reasignar-importacion", ReasignarImportacion).RequirePermiso("stock", "editar");
        group.MapPost("/reasignar-variante", ReasignarVariante).RequirePermiso("stock", "editar");
        group.MapGet("/lotes", GetLotes).RequirePermiso("stock", "ver");
        group.MapGet("/lotes/buscar-por-codigo", SearchByBarcode).RequirePermiso("stock", "ver");
    }

    internal static StockAuthorizationFailure? ValidateIngresoScope(ClaimsPrincipal currentUser, Guid depositoId, Guid? depositoPropioId)
    {
        return depositoPropioId.HasValue && depositoPropioId.Value == depositoId ? null : new(StatusCodes.Status403Forbidden, RestrictedDepositMessage);
    }

    internal static decimal SignedQuantity(TipoMovimientoStock tipo, decimal cantidadM2) =>
        tipo is TipoMovimientoStock.SalidaPorVenta or TipoMovimientoStock.AjusteSalida ? -cantidadM2 : cantidadM2;

    internal static IReadOnlyList<(Guid? ImportacionId, decimal Saldo)> BucketBalances(IEnumerable<MovimientoStock> movements) =>
        movements.GroupBy(x => x.ImportacionId).Select(x => (x.Key,
            x.Sum(m => SignedQuantity(m.Tipo, m.CantidadM2)))).ToList();

    internal static IEnumerable<(Guid? Id, string? Codigo, DateOnly Fecha, decimal Saldo)> OrderBuckets(
        IEnumerable<(Guid? Id, string? Codigo, DateOnly Fecha, decimal Saldo)> buckets) =>
        buckets.Where(x => x.Saldo > 0).OrderBy(x => x.Fecha).ThenBy(x => x.Codigo, StringComparer.OrdinalIgnoreCase);

    internal static MovimientoStock? CreateAdjustment(Guid depositoId, Guid tipoCespedId, decimal stockActual,
        decimal nuevoStock, string usuario, string observaciones, DateTime fecha, Guid? importacionId = null, string? color = null)
    {
        var diferencia = nuevoStock - stockActual;
        if (diferencia == 0) return null;
        return new MovimientoStock
        {
            DepositoId = depositoId,
            TipoCespedId = tipoCespedId,
            Tipo = diferencia > 0 ? TipoMovimientoStock.Ajuste : TipoMovimientoStock.AjusteSalida,
            CantidadM2 = Math.Abs(diferencia),
            Fecha = fecha,
            Usuario = usuario,
            Observaciones = observaciones
            , ImportacionId = importacionId, Color = color
        };
    }

    internal static Dictionary<string, string[]> ValidateRolls(IReadOnlyList<RolloLoteRequest>? rolls)
    {
        var errors = new Dictionary<string, string[]>();
        if (rolls is null || rolls.Count != 3)
        {
            errors["rollos"] = ["El lote debe contener exactamente 3 rollos, en las posiciones A, B y C."];
            return errors;
        }
        var positions = rolls.Select(x => char.ToUpperInvariant(x.Posicion)).ToArray();
        if (positions.Distinct().Count() != 3 || !positions.Order().SequenceEqual(new[] { 'A', 'B', 'C' })) errors["rollos"] = ["Las posiciones deben ser A, B y C, sin repetirse."];
        if (rolls.Any(x => string.IsNullOrWhiteSpace(x.CodigoBarra))) errors["codigoBarra"] = ["Los tres códigos de barra son obligatorios."];
        else if (rolls.Select(x => x.CodigoBarra.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 3) errors["codigoBarra"] = ["Los códigos de barra no pueden repetirse dentro del lote."];
        if (rolls.Any(x => x.CantidadM2 <= 0)) errors["cantidadM2"] = ["Los m² de cada rollo deben ser mayores que cero."];
        if (rolls.Any(x => x.CodigoBarra.Trim().Length > 150)) errors["codigoBarra"] = ["Cada código de barra puede tener hasta 150 caracteres."];
        return errors;
    }

    internal static (LoteStock Lote, MovimientoStock Movimiento) CreateLotRegistration(IngresoLoteRequest request, string user, DateTime now, bool usaImportaciones = true)
    {
        var rolls = request.Rollos!.Select(x => new Rollo { Posicion = char.ToUpperInvariant(x.Posicion), CodigoBarra = x.CodigoBarra.Trim(), CantidadM2 = x.CantidadM2 }).OrderBy(x => x.Posicion).ToList();
        var lot = new LoteStock { DepositoId = request.DepositoId, TipoCespedId = request.TipoCespedId, ImportacionId = request.ImportacionId, Color = string.IsNullOrWhiteSpace(request.Color) ? null : request.Color.Trim(), FechaIngreso = now, Usuario = user, Observaciones = string.IsNullOrWhiteSpace(request.Observaciones) ? null : request.Observaciones.Trim(), Estado = EstadoLoteStock.Disponible, Rollos = rolls };
        var movement = new MovimientoStock { DepositoId = request.DepositoId, TipoCespedId = request.TipoCespedId, ImportacionId = request.ImportacionId, Color = request.ImportacionId.HasValue || !usaImportaciones ? lot.Color : null, Tipo = TipoMovimientoStock.Ingreso, CantidadM2 = rolls.Sum(x => x.CantidadM2), Fecha = now, Usuario = user, Observaciones = lot.Observaciones };
        return (lot, movement);
    }

    internal static bool HasPreviouslyUsedBarcode(IEnumerable<string> requestedCodes, IEnumerable<string> existingCodes)
    {
        var existing = new HashSet<string>(existingCodes.Select(x => x.Trim()), StringComparer.OrdinalIgnoreCase);
        return requestedCodes.Any(x => existing.Contains(x.Trim()));
    }

    internal static IQueryable<Deposito> VisibleDepositQuery(IQueryable<Deposito> query, ClaimsPrincipal user, Guid? ownDepositId) =>
        SucursalDepositoService.VisibleDeposits(query, user, ownDepositId);

    internal static IQueryable<MovimientoStock> VisibleMovementQuery(IQueryable<MovimientoStock> query, ClaimsPrincipal user, Guid? ownDepositId, Guid? requestedDepositId)
    {
        if (!Guid.TryParse(user.FindFirstValue("sucursal_id"), out var sucursalId)) return query.Where(_ => false);
        var visible = query.Where(x => x.Deposito.SucursalId == sucursalId);
        return requestedDepositId.HasValue ? visible.Where(x => x.DepositoId == requestedDepositId.Value) : visible;
    }

    internal static IQueryable<LoteStock> VisibleLotQuery(IQueryable<LoteStock> query, ClaimsPrincipal user, Guid? ownDepositId, Guid? requestedDepositId)
    {
        if (!Guid.TryParse(user.FindFirstValue("sucursal_id"), out var sucursalId)) return query.Where(_ => false);
        var visible = query.Where(x => x.Deposito.SucursalId == sucursalId);
        return requestedDepositId.HasValue ? visible.Where(x => x.DepositoId == requestedDepositId.Value) : visible;
    }

    internal static bool CanSeeBarcodeDeposit(ClaimsPrincipal user, Guid? ownDepositId, Guid depositId) =>
        SucursalDepositoService.CanSeeDeposit(user, ownDepositId, depositId);

    private static async Task<IResult> GetStock(ClaimsPrincipal currentUser, AppDbContext db, CancellationToken ct)
    {
        var ownDepositId = await SucursalDepositoService.GetOwnDepositId(currentUser, db, ct);
        var isAdmin = currentUser.IsInRole("Administrador");
        // Los depósitos que no controlan stock no se listan: su historial queda en /api/stock/movimientos.
        var depositQuery = VisibleDepositQuery(db.Depositos.AsNoTracking().Where(x => x.Activo && x.ControlaStock), currentUser, ownDepositId);
        var deposits = await depositQuery.OrderBy(x => x.Nombre).Select(x => new
        {
            x.Id, x.Nombre, x.ControlaStock, usaImportaciones = x.SucursalId == null || x.Sucursal!.UsaImportaciones,
            productos = db.TiposCesped.AsNoTracking().Where(p => (p.DepositoId == x.Id || p.Depositos.Any(d => d.DepositoId == x.Id)) && p.Activo).OrderBy(p => p.Nombre).Select(p => new
            {
                tipoCespedId = p.Id, nombre = p.Nombre, p.ControlPorLotes, p.EsImportado, p.ColoresJson,
                stockActualM2 = db.MovimientosStock.Where(m => m.DepositoId == x.Id && m.TipoCespedId == p.Id).Sum(m => (decimal?)(m.Tipo == TipoMovimientoStock.SalidaPorVenta || m.Tipo == TipoMovimientoStock.AjusteSalida ? -m.CantidadM2 : m.CantidadM2)) ?? 0m,
                baldes = db.MovimientosStock.Where(m => m.DepositoId == x.Id && m.TipoCespedId == p.Id)
                    .GroupBy(m => new { m.ImportacionId, m.Color, Codigo = m.Importacion != null ? m.Importacion.Codigo : null })
                    .Select(g => new { g.Key.ImportacionId, g.Key.Color, g.Key.Codigo, saldoM2 = g.Sum(m => m.Tipo == TipoMovimientoStock.SalidaPorVenta || m.Tipo == TipoMovimientoStock.AjusteSalida ? -m.CantidadM2 : m.CantidadM2) }).Where(g => g.saldoM2 != 0).ToList(),
                variantes = db.MovimientosStock.Where(m => m.DepositoId == x.Id && m.TipoCespedId == p.Id)
                    .GroupBy(m => m.Color)
                    .Select(g => new { Color = g.Key, saldoM2 = g.Sum(m => m.Tipo == TipoMovimientoStock.SalidaPorVenta || m.Tipo == TipoMovimientoStock.AjusteSalida ? -m.CantidadM2 : m.CantidadM2) })
                    .Where(g => g.saldoM2 != 0).ToList()
            }).ToList()
        }).ToListAsync(ct);
        return Results.Ok(deposits.Select(x => new { x.Id, x.Nombre, x.ControlaStock, x.usaImportaciones, productos = x.productos.Select(p => new {
            p.tipoCespedId, p.nombre, p.ControlPorLotes, esImportado = p.EsImportado && x.usaImportaciones,
            colores = DeserializeColors(p.ColoresJson), p.stockActualM2,
            baldes = p.EsImportado && x.usaImportaciones ? p.baldes : [],
            variantes = !x.usaImportaciones ? p.variantes
                .Select(b => new { b.Color, b.saldoM2, sinVariante = b.Color == null }).ToArray() : []
        }), permiteRegistrarIngreso = true }));
    }

    private static async Task<IResult> GetMovimientos(Guid? depositoId, Guid? tipoCespedId, DateTime? desde, DateTime? hasta, int page, int pageSize, ClaimsPrincipal currentUser, AppDbContext db, CancellationToken ct)
    {
        if (desde.HasValue && hasta.HasValue && desde.Value.Date > hasta.Value.Date) return Results.ValidationProblem(new Dictionary<string, string[]> { ["desde"] = ["La fecha desde no puede ser posterior a la fecha hasta."] });
        page = Math.Max(1, page); pageSize = Math.Clamp(pageSize == 0 ? 50 : pageSize, 1, 200);
        var ownDepositId = await SucursalDepositoService.GetOwnDepositId(currentUser, db, ct);
        var query = VisibleMovementQuery(db.MovimientosStock.AsNoTracking().Include(x => x.Deposito).Include(x => x.TipoCesped), currentUser, ownDepositId, depositoId);
        if (tipoCespedId.HasValue) query = query.Where(x => x.TipoCespedId == tipoCespedId.Value);
        if (desde.HasValue) query = query.Where(x => x.Fecha >= desde.Value.Date);
        if (hasta.HasValue) { var end = hasta.Value.Date.AddDays(1); query = query.Where(x => x.Fecha < end); }
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(x => x.Fecha).Skip((page - 1) * pageSize).Take(pageSize).Select(x => new { x.Id, x.DepositoId, depositoNombre = x.Deposito.Nombre, x.TipoCespedId, tipoCespedNombre = x.TipoCesped.Nombre, x.Color, tipo = x.Tipo == TipoMovimientoStock.AjusteSalida ? TipoMovimientoStock.Ajuste : x.Tipo, x.CantidadM2, cantidadConSigno = x.Tipo == TipoMovimientoStock.SalidaPorVenta || x.Tipo == TipoMovimientoStock.AjusteSalida ? -x.CantidadM2 : x.CantidadM2, x.Fecha, x.Usuario, x.Observaciones, x.VentaId }).ToListAsync(ct);
        return Results.Ok(new { items, total, page, pageSize, totalPages = (int)Math.Ceiling(total / (double)pageSize) });
    }

    private static async Task<IResult> RegisterIngreso(IngresoStockRequest request, ClaimsPrincipal currentUser, AppDbContext db, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(); var observations = request.Observaciones?.Trim();
        if (request.CantidadM2 <= 0) errors["cantidadM2"] = ["La cantidad debe ser mayor que cero."];
        if (observations?.Length > 500) errors["observaciones"] = ["Las observaciones no pueden superar 500 caracteres."];
        if (errors.Count > 0) return Results.ValidationProblem(errors);
        var deposit = await db.Depositos.SingleOrDefaultAsync(x => x.Id == request.DepositoId && x.Activo, ct);
        if (deposit is null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["depositoId"] = ["Seleccioná un depósito activo."] });
        if (!deposit.ControlaStock && await SucursalDepositoService.CanUseDeposit(currentUser, db, request.DepositoId, ct))
            return Results.Conflict(new { message = SucursalConfigService.DepositoSinControlDeStock });
        var product = await db.TiposCesped.SingleOrDefaultAsync(x => x.Id == request.TipoCespedId && (x.DepositoId == request.DepositoId || x.Depositos.Any(d => d.DepositoId == request.DepositoId)) && x.Activo, ct);
        if (product is null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["tipoCespedId"] = ["Seleccioná un producto activo."] });
        if (product.ControlPorLotes) return Results.ValidationProblem(new Dictionary<string, string[]> { ["tipoCespedId"] = ["Este producto se controla por lotes. Usá el ingreso por lote con sus tres rollos."] });
        if (!await SucursalDepositoService.CanUseDeposit(currentUser, db, request.DepositoId, ct))
            return Results.Problem(statusCode: 403, title: "Acceso denegado", detail: RestrictedDepositMessage);
        if (await RejectIfNoStockControl(db, request.DepositoId, ct) is { } noStockControl) return noStockControl;
        var usaImportaciones = await SucursalConfigService.UsaImportaciones(db, request.DepositoId, ct);
        var importError = await ValidateImportacion(product, request.ImportacionId, usaImportaciones, db, ct);
        if (importError is not null) return importError;
        var (color, colorError) = NormalizeBucketColor(product, request.ImportacionId, request.Color, usaImportaciones);
        if (colorError is not null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["color"] = [colorError] });
        var movement = new MovimientoStock { DepositoId = deposit.Id, TipoCespedId = product.Id, ImportacionId = request.ImportacionId, Color = color, Tipo = TipoMovimientoStock.Ingreso, CantidadM2 = request.CantidadM2, Fecha = DateTime.UtcNow, Usuario = UserName(currentUser), Observaciones = string.IsNullOrWhiteSpace(observations) ? null : observations };
        db.MovimientosStock.Add(movement); await db.SaveChangesAsync(ct);
        return Results.Created($"/api/stock/movimientos/{movement.Id}", new { movement.Id, movement.DepositoId, movement.TipoCespedId, movement.CantidadM2, movement.Fecha });
    }

    private static async Task<IResult> RegisterAjuste(AjusteStockRequest request, ClaimsPrincipal currentUser, AppDbContext db, CancellationToken ct)
    {
        var observations = request.Observaciones?.Trim();
        var errors = new Dictionary<string, string[]>();
        if (request.NuevoStockM2 < 0) errors["nuevoStockM2"] = ["El stock resultante no puede ser negativo."];
        if (string.IsNullOrWhiteSpace(observations)) errors["observaciones"] = ["Indicá el motivo del ajuste."];
        else if (observations.Length > 500) errors["observaciones"] = ["Las observaciones no pueden superar 500 caracteres."];
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        var deposit = await db.Depositos.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.DepositoId && x.Activo, ct);
        if (deposit is null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["depositoId"] = ["Seleccioná un depósito activo."] });
        if (!deposit.ControlaStock && await SucursalDepositoService.CanUseDeposit(currentUser, db, request.DepositoId, ct))
            return Results.Conflict(new { message = SucursalConfigService.DepositoSinControlDeStock });
        var product = await db.TiposCesped.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.TipoCespedId && (x.DepositoId == request.DepositoId || x.Depositos.Any(d => d.DepositoId == request.DepositoId)) && x.Activo, ct);
        if (product is null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["tipoCespedId"] = ["Seleccioná un producto activo."] });
        if (product.ControlPorLotes) return Results.ValidationProblem(new Dictionary<string, string[]> { ["tipoCespedId"] = ["El stock de este producto se controla mediante lotes y no admite ajustes manuales."] });

        if (!await SucursalDepositoService.CanUseDeposit(currentUser, db, request.DepositoId, ct))
            return Results.Problem(statusCode: 403, title: "Acceso denegado", detail: RestrictedDepositMessage);
        if (await RejectIfNoStockControl(db, request.DepositoId, ct) is { } noStockControl) return noStockControl;

        var usaImportaciones = await SucursalConfigService.UsaImportaciones(db, request.DepositoId, ct);
        var importError = await ValidateImportacion(product, request.ImportacionId, usaImportaciones, db, ct, allowNullBucket: true);
        if (importError is not null) return importError;
        var (color, colorError) = NormalizeBucketColor(product, request.ImportacionId, request.Color, usaImportaciones);
        if (colorError is not null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["color"] = [colorError] });

        var strategy = db.Database.CreateExecutionStrategy();
        var attempt = 0;
        MovimientoStock? movement = null;
        decimal currentStock = 0;
        await strategy.ExecuteAsync(async () =>
        {
            if (attempt++ > 0) db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            currentStock = await db.MovimientosStock
                .Where(x => x.DepositoId == request.DepositoId && x.TipoCespedId == request.TipoCespedId &&
                    (usaImportaciones && product.EsImportado
                        ? x.ImportacionId == request.ImportacionId && (!request.ImportacionId.HasValue || x.Color == color)
                        : x.Color == color))
                .SumAsync(x => (decimal?)(x.Tipo == TipoMovimientoStock.SalidaPorVenta || x.Tipo == TipoMovimientoStock.AjusteSalida ? -x.CantidadM2 : x.CantidadM2), ct) ?? 0m;
            movement = CreateAdjustment(request.DepositoId, request.TipoCespedId, currentStock,
                request.NuevoStockM2, UserName(currentUser), observations!, DateTime.UtcNow,
                usaImportaciones && product.EsImportado ? request.ImportacionId : null,
                usaImportaciones && product.EsImportado || !usaImportaciones ? color : null);
            if (movement is null) return;
            db.MovimientosStock.Add(movement);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        });
        if (movement is null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["nuevoStockM2"] = ["El nuevo stock debe ser diferente del stock actual."] });
        return Results.Created($"/api/stock/movimientos/{movement.Id}", new
        {
            movement.Id,
            movement.DepositoId,
            movement.TipoCespedId,
            stockAnteriorM2 = currentStock,
            stockActualM2 = request.NuevoStockM2,
            diferenciaM2 = SignedQuantity(movement.Tipo, movement.CantidadM2),
            movement.Fecha
        });
    }

    private static async Task<IResult> RegisterLote(IngresoLoteRequest request, ClaimsPrincipal currentUser, AppDbContext db, CancellationToken ct)
    {
        var errors = ValidateRolls(request.Rollos);
        if (request.Observaciones?.Trim().Length > 500) errors["observaciones"] = ["Las observaciones no pueden superar 500 caracteres."];
        if (errors.Count > 0) return Results.ValidationProblem(errors);
        var deposit = await db.Depositos.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.DepositoId && x.Activo, ct);
        if (deposit is null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["depositoId"] = ["Seleccioná un depósito activo."] });
        if (!deposit.ControlaStock && await SucursalDepositoService.CanUseDeposit(currentUser, db, request.DepositoId, ct))
            return Results.Conflict(new { message = SucursalConfigService.DepositoSinControlDeStock });
        var product = await db.TiposCesped.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.TipoCespedId && (x.DepositoId == request.DepositoId || x.Depositos.Any(d => d.DepositoId == request.DepositoId)) && x.Activo, ct);
        if (product is null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["tipoCespedId"] = ["Seleccioná un producto activo."] });
        if (!product.ControlPorLotes) return Results.ValidationProblem(new Dictionary<string, string[]> { ["tipoCespedId"] = ["Este producto no se controla por lotes. Usá el ingreso normal de stock."] });
        var colors = DeserializeColors(product.ColoresJson); var color = request.Color?.Trim();
        if (colors.Length > 0 && (string.IsNullOrWhiteSpace(color) || !colors.Contains(color, StringComparer.OrdinalIgnoreCase))) return Results.ValidationProblem(new Dictionary<string, string[]> { ["color"] = ["Seleccioná uno de los colores configurados para el producto."] });
        if (!await SucursalDepositoService.CanUseDeposit(currentUser, db, request.DepositoId, ct))
            return Results.Problem(statusCode: 403, title: "Acceso denegado", detail: RestrictedDepositMessage);
        if (await RejectIfNoStockControl(db, request.DepositoId, ct) is { } noStockControl) return noStockControl;
        var usaImportaciones = await SucursalConfigService.UsaImportaciones(db, request.DepositoId, ct);
        var importError = await ValidateImportacion(product, request.ImportacionId, usaImportaciones, db, ct);
        if (importError is not null) return importError;
        var codes = request.Rollos!.Select(x => x.CodigoBarra.Trim()).ToArray();
        var existingCodes = await db.Rollos.Where(x => codes.Contains(x.CodigoBarra)).Select(x => x.CodigoBarra).ToListAsync(ct);
        if (HasPreviouslyUsedBarcode(codes, existingCodes)) return Results.Conflict(new { message = "Uno o más códigos de barra ya están registrados en otro lote." });
        var registration = CreateLotRegistration(request, UserName(currentUser), DateTime.UtcNow, usaImportaciones);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.LotesStock.Add(registration.Lote); db.MovimientosStock.Add(registration.Movimiento);
        try { await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct); }
        catch (DbUpdateException) { await transaction.RollbackAsync(ct); return Results.Conflict(new { message = "No se pudo registrar el lote. Verificá que los códigos de barra no estén repetidos." }); }
        return Results.Created($"/api/stock/lotes/{registration.Lote.Id}", LotDto(registration.Lote, deposit.Nombre, product.Nombre));
    }

    private static async Task<IResult?> ValidateImportacion(TipoCesped product, Guid? importacionId, bool usaImportaciones, AppDbContext db, CancellationToken ct,
        bool allowNullBucket = false)
    {
        if (!usaImportaciones && importacionId.HasValue)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["importacionId"] = [SucursalConfigService.ImportacionesDeshabilitadas] });
        if (!usaImportaciones) return null;
        if (product.EsImportado && !importacionId.HasValue && !allowNullBucket)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["importacionId"] = ["Seleccioná el código de importación."] });
        if (!product.EsImportado && importacionId.HasValue)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["importacionId"] = ["Este producto no es importado y no admite código de importación."] });
        if (importacionId.HasValue && !await db.Importaciones.AnyAsync(x => x.Id == importacionId.Value, ct))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["importacionId"] = ["Seleccioná una importación de la sucursal activa."] });
        return null;
    }

    private static async Task<IResult> ReasignarImportacion(ReasignarImportacionRequest request,
        ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        if (request.CantidadM2 <= 0) return Results.ValidationProblem(new Dictionary<string, string[]> { ["cantidadM2"] = ["La cantidad debe ser mayor que cero."] });
        if (!await SucursalDepositoService.CanUseDeposit(user, db, request.DepositoId, ct)) return Results.NotFound();
        if (await RejectIfNoStockControl(db, request.DepositoId, ct) is { } noStockControl) return noStockControl;
        if (!await SucursalConfigService.UsaImportaciones(db, request.DepositoId, ct))
            return Results.Conflict(new { message = SucursalConfigService.ImportacionesDeshabilitadas });
        var product = await db.TiposCesped.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.TipoCespedId && x.EsImportado && (x.DepositoId == request.DepositoId || x.Depositos.Any(d => d.DepositoId == request.DepositoId)), ct);
        if (product is null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["tipoCespedId"] = ["Seleccioná un producto importado del depósito."] });
        foreach (var id in new[] { request.DesdeImportacionId, request.HaciaImportacionId }.Where(x => x.HasValue))
            if (!await db.Importaciones.AnyAsync(x => x.Id == id!.Value, ct)) return Results.ValidationProblem(new Dictionary<string, string[]> { ["importacionId"] = ["La importación no pertenece a la sucursal activa."] });
        var (sourceColor, sourceColorError) = NormalizeBucketColor(product, request.DesdeImportacionId, request.DesdeColor);
        var (targetColor, targetColorError) = NormalizeBucketColor(product, request.HaciaImportacionId, request.HaciaColor);
        if (sourceColorError is not null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["desdeColor"] = [sourceColorError] });
        if (targetColorError is not null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["haciaColor"] = [targetColorError] });
        if (request.DesdeImportacionId == request.HaciaImportacionId && string.Equals(sourceColor, targetColor, StringComparison.OrdinalIgnoreCase))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["haciaImportacionId"] = ["El origen y el destino deben ser diferentes."] });
        var note = "Reasignación de importación" + (string.IsNullOrWhiteSpace(request.Observaciones) ? "" : $": {request.Observaciones.Trim()}");
        var strategy = db.Database.CreateExecutionStrategy();
        var attempt = 0;
        MovimientoStock? output = null, input = null;
        var insufficient = false;
        await strategy.ExecuteAsync(async () =>
        {
            if (attempt++ > 0) db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var sourceBalance = await db.MovimientosStock.Where(x => x.DepositoId == request.DepositoId && x.TipoCespedId == request.TipoCespedId && x.ImportacionId == request.DesdeImportacionId && (!request.DesdeImportacionId.HasValue || x.Color == sourceColor))
                .SumAsync(x => (decimal?)(x.Tipo == TipoMovimientoStock.SalidaPorVenta || x.Tipo == TipoMovimientoStock.AjusteSalida ? -x.CantidadM2 : x.CantidadM2), ct) ?? 0;
            if (sourceBalance < request.CantidadM2) { insufficient = true; return; }
            insufficient = false;
            var now = DateTime.UtcNow; var actor = UserName(user);
            output = new MovimientoStock { DepositoId = request.DepositoId, TipoCespedId = request.TipoCespedId, ImportacionId = request.DesdeImportacionId, Color = sourceColor, Tipo = TipoMovimientoStock.AjusteSalida, CantidadM2 = request.CantidadM2, Fecha = now, Usuario = actor, Observaciones = note };
            input = new MovimientoStock { DepositoId = request.DepositoId, TipoCespedId = request.TipoCespedId, ImportacionId = request.HaciaImportacionId, Color = targetColor, Tipo = TipoMovimientoStock.Ajuste, CantidadM2 = request.CantidadM2, Fecha = now, Usuario = actor, Observaciones = note };
            db.AddRange(output, input);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        });
        if (insufficient) return Results.Conflict(new { message = "La reasignación supera el saldo disponible del código de origen." });
        return Results.Created("/api/stock/movimientos", new { salidaId = output!.Id, ingresoId = input!.Id });
    }

    private static async Task<IResult> ReasignarVariante(ReasignarVarianteRequest request,
        ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        if (request.CantidadM2 <= 0)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["cantidadM2"] = ["La cantidad debe ser mayor que cero."] });
        if (!await SucursalDepositoService.CanUseDeposit(user, db, request.DepositoId, ct)) return Results.NotFound();
        if (await RejectIfNoStockControl(db, request.DepositoId, ct) is { } noStockControl) return noStockControl;
        if (await SucursalConfigService.UsaImportaciones(db, request.DepositoId, ct))
            return Results.Conflict(new { message = "La reasignación por variante sólo está disponible en sucursales sin importaciones." });
        var product = await db.TiposCesped.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.TipoCespedId &&
            (x.DepositoId == request.DepositoId || x.Depositos.Any(d => d.DepositoId == request.DepositoId)), ct);
        if (product is null) return Results.NotFound();
        var (color, colorError) = NormalizeBucketColor(product, null, request.ColorDestino, false);
        if (colorError is not null)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["colorDestino"] = [colorError] });
        if (color is null)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["colorDestino"] = ["El producto no tiene variantes configuradas."] });

        var strategy = db.Database.CreateExecutionStrategy();
        var attempt = 0; MovimientoStock? output = null, input = null; var insufficient = false;
        await strategy.ExecuteAsync(async () =>
        {
            if (attempt++ > 0) db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var sourceBalance = await db.MovimientosStock.Where(x => x.DepositoId == request.DepositoId &&
                x.TipoCespedId == request.TipoCespedId && x.Color == null)
                .SumAsync(x => (decimal?)(x.Tipo == TipoMovimientoStock.SalidaPorVenta || x.Tipo == TipoMovimientoStock.AjusteSalida
                    ? -x.CantidadM2 : x.CantidadM2), ct) ?? 0m;
            if (sourceBalance < request.CantidadM2) { insufficient = true; return; }
            insufficient = false;
            var now = DateTime.UtcNow; var actor = UserName(user);
            var note = "Asignación de stock anterior a variante" + (string.IsNullOrWhiteSpace(request.Observaciones) ? "" : $": {request.Observaciones.Trim()}");
            output = new MovimientoStock { DepositoId = request.DepositoId, TipoCespedId = request.TipoCespedId,
                Tipo = TipoMovimientoStock.AjusteSalida, CantidadM2 = request.CantidadM2, Fecha = now, Usuario = actor, Observaciones = note };
            input = new MovimientoStock { DepositoId = request.DepositoId, TipoCespedId = request.TipoCespedId,
                Color = color, Tipo = TipoMovimientoStock.Ajuste, CantidadM2 = request.CantidadM2, Fecha = now, Usuario = actor, Observaciones = note };
            db.AddRange(output, input); await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        });
        if (insufficient) return Results.Conflict(new { message = "La cantidad supera el saldo sin variante disponible." });
        return Results.Created("/api/stock/movimientos", new { salidaId = output!.Id, ingresoId = input!.Id });
    }

    private static async Task<IResult> GetLotes(Guid? depositoId, Guid? tipoCespedId, EstadoLoteStock? estado, ClaimsPrincipal currentUser, AppDbContext db, CancellationToken ct)
    {
        var ownDepositId = await SucursalDepositoService.GetOwnDepositId(currentUser, db, ct);
        var query = VisibleLotQuery(db.LotesStock.AsNoTracking().Include(x => x.Deposito).Include(x => x.TipoCesped).Include(x => x.Rollos), currentUser, ownDepositId, depositoId);
        if (tipoCespedId.HasValue) query = query.Where(x => x.TipoCespedId == tipoCespedId.Value);
        if (estado.HasValue) query = query.Where(x => x.Estado == estado.Value);
        var lots = await query.OrderByDescending(x => x.FechaIngreso).ToListAsync(ct);
        return Results.Ok(lots.Select(x => LotDto(x, x.Deposito.Nombre, x.TipoCesped.Nombre)));
    }

    private static async Task<IResult> SearchByBarcode(string? codigoBarra, ClaimsPrincipal currentUser, AppDbContext db, CancellationToken ct)
    {
        var code = codigoBarra?.Trim();
        if (string.IsNullOrWhiteSpace(code)) return Results.ValidationProblem(new Dictionary<string, string[]> { ["codigoBarra"] = ["Ingresá un código de barra."] });
        var ownDepositId = await SucursalDepositoService.GetOwnDepositId(currentUser, db, ct);
        var roll = await db.Rollos.Include(x => x.LoteStock).ThenInclude(x => x.Rollos).Include(x => x.LoteStock.Deposito).Include(x => x.LoteStock.TipoCesped)
            .SingleOrDefaultAsync(x => x.CodigoBarra == code, ct);
        if (roll is null || !await SucursalDepositoService.CanUseDeposit(currentUser, db, roll.LoteStock.DepositoId, ct))
            return Results.NotFound(new { message = "No se encontró ningún rollo con ese código de barra." });
        object? sale = null;
        if (roll.LoteStock.VentaId.HasValue) sale = await db.Ventas.AsNoTracking().Where(x => x.Id == roll.LoteStock.VentaId.Value).Select(x => new { x.Id, x.FechaVenta, cliente = x.Cliente.Nombre + " " + x.Cliente.Apellido }).SingleOrDefaultAsync(ct);
        return Results.Ok(new { rollo = new { roll.Id, roll.Posicion, roll.CodigoBarra, roll.CantidadM2 }, lote = LotDto(roll.LoteStock, roll.LoteStock.Deposito.Nombre, roll.LoteStock.TipoCesped.Nombre), venta = sale });
    }

    private static object LotDto(LoteStock lot, string depositName, string productName) => new { lot.Id, lot.DepositoId, depositoNombre = depositName, lot.TipoCespedId, tipoCespedNombre = productName, lot.Color, lot.FechaIngreso, lot.Usuario, lot.Observaciones, lot.VentaId, lot.Estado, cantidadM2 = lot.Rollos.Sum(x => x.CantidadM2), rollos = lot.Rollos.OrderBy(x => x.Posicion).Select(x => new { x.Id, x.Posicion, x.CodigoBarra, x.CantidadM2 }) };
    private static string[] DeserializeColors(string json) => JsonSerializer.Deserialize<string[]>(json) ?? [];
    private static (string? Color, string? Error) NormalizeBucketColor(TipoCesped product, Guid? importacionId, string? requested, bool usaImportaciones = true)
    {
        if (usaImportaciones && (!product.EsImportado || !importacionId.HasValue)) return (null, null);
        var colors = DeserializeColors(product.ColoresJson);
        if (colors.Length == 0) return (null, null);
        var color = colors.FirstOrDefault(x => string.Equals(x, requested?.Trim(), StringComparison.OrdinalIgnoreCase));
        return color is null ? (null, $"Seleccioná un color configurado para {product.Nombre}.") : (color, null);
    }
    private static async Task<IResult?> RejectIfNoStockControl(AppDbContext db, Guid depositoId, CancellationToken ct) =>
        await SucursalConfigService.ControlaStock(db, depositoId, ct)
            ? null
            : Results.Conflict(new { message = SucursalConfigService.DepositoSinControlDeStock });

    private static string UserName(ClaimsPrincipal user) => user.Identity?.Name ?? user.FindFirstValue("usuario") ?? "sistema";
}
