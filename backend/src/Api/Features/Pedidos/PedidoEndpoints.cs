using System.Data;
using System.Globalization;
using System.Security.Claims;
using Api.Features.Auth;
using Api.Shared.Common;
using Api.Shared.Database;
using Microsoft.EntityFrameworkCore;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace Api.Features.Pedidos;

public sealed record PedidoLineaRequest(Guid TipoCespedId, string? Color, decimal CantidadM2, string? Nota);
public sealed record PedidoRequest(DateOnly Fecha, string? Proveedor, string? Observaciones, IReadOnlyList<PedidoLineaRequest>? Lineas);
public sealed record CancelarPedidoRequest(string? Motivo);
/// <summary>
/// Una fila recibida. Con PedidoLineaId corresponde a esa línea del pedido (producto y color deben coincidir);
/// sin PedidoLineaId es un ingreso que no estaba pedido.
/// </summary>
public sealed record RecepcionPedidoLinea(Guid TipoCespedId, string? Color, decimal CantidadM2, Guid? PedidoLineaId = null);
public sealed record RecepcionPedidoRequest(Guid DepositoId, string? Observaciones, IReadOnlyList<RecepcionPedidoLinea>? Lineas);

/// <summary>
/// Pedidos de mercadería al proveedor. Se habilitan por sucursal (Sucursal.UsaPedidos) y, en esta primera versión,
/// solo en sucursales sin importaciones: al recibir se ingresa stock por depósito + producto + color.
/// </summary>
public static class PedidoEndpoints
{
    internal const int MaxLineas = 100;
    internal const decimal MaxCantidadM2 = 1_000_000m;
    internal const string SinLineasParaEnviar = "Agregá al menos un producto antes de enviar el pedido.";
    internal const string SoloAbiertoSinEnviar = "Solo se pueden eliminar pedidos abiertos que nunca se enviaron. Podés cancelarlo.";
    internal const string SinCantidadesRecibidas = "Ingresá al menos una cantidad recibida.";
    internal const string PedidoCambio = "El pedido cambió. Volvé a abrir la recepción.";

    public static void MapPedidoEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/pedidos").WithTags("Pedidos");
        g.AddEndpointFilter(RequirePedidosActivos);
        g.MapGet("/", List).RequirePermiso("stock", "ver");
        g.MapGet("/{id:guid}", Detail).RequirePermiso("stock", "ver");
        g.MapGet("/{id:guid}/pdf", Pdf).RequirePermiso("stock", "ver");
        g.MapPost("/", Create).RequirePermiso("stock", "crear");
        g.MapPut("/{id:guid}", Update).RequirePermiso("stock", "editar");
        g.MapPost("/{id:guid}/enviar", Enviar).RequirePermiso("stock", "editar");
        g.MapPost("/{id:guid}/reabrir", Reabrir).RequirePermiso("stock", "editar");
        g.MapPost("/{id:guid}/cancelar", Cancelar).RequirePermiso("stock", "editar");
        g.MapDelete("/{id:guid}", Delete).RequirePermiso("stock", "eliminar");
        // Recibir es un ingreso de stock: exige el mismo permiso que el ingreso manual.
        g.MapPost("/{id:guid}/recepcion", Recibir).RequirePermiso("stock", "crear");
    }

    private static async ValueTask<object?> RequirePedidosActivos(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var sucursalId = context.HttpContext.User.SucursalId();
        var db = context.HttpContext.RequestServices.GetRequiredService<AppDbContext>();
        if (!sucursalId.HasValue || !await SucursalConfigService.UsaPedidos(db, sucursalId.Value, context.HttpContext.RequestAborted))
            return Results.Conflict(new { message = SucursalConfigService.PedidosDeshabilitados });
        return await next(context);
    }

    // ── Reglas puras ───────────────────────────────────────────────────────────
    internal static bool TieneMasDeDosDecimales(decimal value) => decimal.Round(value, 2) != value;

    internal static string? EstadoError(EstadoPedido estado) => estado switch
    {
        EstadoPedido.Recibido => "El pedido ya fue recibido.",
        EstadoPedido.Cancelado => "El pedido ya fue cancelado.",
        _ => null
    };

    /// <summary>Observación del movimiento de ingreso: número de pedido, nota de la línea (para quién es) y observaciones de la recepción.</summary>
    internal static string ObservacionRecepcion(int numero, string? observaciones, string? nota = null)
    {
        var text = $"Recepción de pedido N° {numero}" + (string.IsNullOrWhiteSpace(nota) ? "" : $" · {nota.Trim()}") +
            (string.IsNullOrWhiteSpace(observaciones) ? "" : $": {observaciones.Trim()}");
        return text.Length <= 500 ? text : text[..499] + "…";
    }

    /// <summary>Lo recibido en una fila de la recepción, ya validado.</summary>
    internal sealed record LineaRecibida(Guid? PedidoLineaId, Guid TipoCespedId, string? Color, decimal Cantidad);

    /// <summary>Producto y color (sin distinguir mayúsculas) de la fila coinciden con los de la línea del pedido.</summary>
    internal static bool CoincideConLinea(PedidoLinea linea, Guid tipoCespedId, string? color) =>
        linea.TipoCespedId == tipoCespedId && string.Equals(linea.Color ?? "", Clean(color) ?? "", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Aplica lo recibido línea por línea: cada línea del pedido toma la cantidad de la fila con su id (0 si no vino),
    /// aunque haya otras líneas con el mismo producto y color. Las filas sin id se agregan como líneas nuevas con
    /// pedido 0, una por fila, sin fusionarse entre sí ni con las líneas pedidas.
    /// </summary>
    internal static List<PedidoLinea> AplicarRecepcion(List<PedidoLinea> lineas, IReadOnlyList<LineaRecibida> recibidas)
    {
        var porLinea = recibidas.Where(x => x.PedidoLineaId.HasValue).ToDictionary(x => x.PedidoLineaId!.Value, x => x.Cantidad);
        foreach (var linea in lineas) linea.CantidadRecibidaM2 = porLinea.GetValueOrDefault(linea.Id, 0m);
        var orden = lineas.Count == 0 ? 0 : lineas.Max(x => x.Orden) + 1;
        var agregadas = new List<PedidoLinea>();
        foreach (var r in recibidas.Where(x => !x.PedidoLineaId.HasValue && x.Cantidad > 0))
            agregadas.Add(new PedidoLinea { TipoCespedId = r.TipoCespedId, Color = r.Color, CantidadPedidaM2 = 0, CantidadRecibidaM2 = r.Cantidad, Orden = orden++ });
        return agregadas;
    }

    // ── Validación de pedido ───────────────────────────────────────────────────
    private sealed record LineaValida(Guid TipoCespedId, string? Color, decimal CantidadM2, string? Nota);

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Productos que se pueden pedir: activos, de un depósito de la sucursal que controla stock y sin lotes.</summary>
    private static IQueryable<TipoCesped> ProductosDeLaSucursal(AppDbContext db, ClaimsPrincipal user)
    {
        var depositos = SucursalDepositoService.VisibleDeposits(db.Depositos.AsNoTracking(), user)
            .Where(d => d.Activo && d.ControlaStock).Select(d => d.Id);
        return db.TiposCesped.AsNoTracking().Where(p => p.Activo &&
            (depositos.Contains(p.DepositoId) || p.Depositos.Any(d => depositos.Contains(d.DepositoId))));
    }

    private static async Task<(List<LineaValida> Lineas, Dictionary<string, string[]> Errors)> ValidarPedido(PedidoRequest r,
        ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (r.Fecha == default) errors["fecha"] = ["Indicá la fecha del pedido."];
        if (Clean(r.Proveedor)?.Length > 150) errors["proveedor"] = ["El proveedor no puede superar 150 caracteres."];
        if (Clean(r.Observaciones)?.Length > 500) errors["observaciones"] = ["Las observaciones no pueden superar 500 caracteres."];
        var lineas = r.Lineas ?? [];
        if (lineas.Count > MaxLineas) { errors["lineas"] = [$"El pedido admite hasta {MaxLineas} líneas."]; return ([], errors); }
        var ids = lineas.Select(x => x.TipoCespedId).Distinct().ToArray();
        var productos = await ProductosDeLaSucursal(db, user).Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
        // Se permiten varias líneas del mismo producto y color: cada una lleva su nota (para quién es).
        var validas = new List<LineaValida>();
        for (var i = 0; i < lineas.Count; i++)
        {
            var l = lineas[i]; var key = $"lineas[{i}]";
            if (l.CantidadM2 <= 0) errors[$"{key}.cantidadM2"] = ["La cantidad debe ser mayor que cero."];
            else if (TieneMasDeDosDecimales(l.CantidadM2)) errors[$"{key}.cantidadM2"] = ["La cantidad admite hasta 2 decimales."];
            else if (l.CantidadM2 > MaxCantidadM2) errors[$"{key}.cantidadM2"] = ["La cantidad es demasiado grande."];
            var nota = Clean(l.Nota);
            if (nota?.Length > 200) errors[$"{key}.nota"] = ["La nota no puede superar 200 caracteres."];
            if (!productos.TryGetValue(l.TipoCespedId, out var producto))
            { errors[$"{key}.tipoCespedId"] = ["Seleccioná un producto activo de la sucursal."]; continue; }
            // Futuro: los productos por lotes (rollos con código de barras) se pedirían acá y se recibirían
            // con StockEndpoints.CreateLotRegistration. Por ahora no se usan en Pedidos.
            if (producto.ControlPorLotes)
            { errors[$"{key}.tipoCespedId"] = [$"{producto.Nombre} se controla por lotes y por ahora no se puede pedir desde Pedidos."]; continue; }
            var (color, colorError) = StockColorRules.NormalizeVariantColor(producto, l.Color);
            if (colorError is not null) { errors[$"{key}.color"] = [colorError]; continue; }
            validas.Add(new LineaValida(producto.Id, color, l.CantidadM2, nota));
        }
        return (validas, errors);
    }

    private static void ReemplazarLineas(Pedido p, List<LineaValida> lineas, AppDbContext db)
    {
        db.PedidoLineas.RemoveRange(p.Lineas);
        var nuevas = lineas.Select((x, i) => new PedidoLinea
        {
            PedidoId = p.Id, TipoCespedId = x.TipoCespedId, Color = x.Color, CantidadPedidaM2 = x.CantidadM2, Nota = x.Nota, Orden = i
        }).ToList();
        p.Lineas = nuevas;
        db.PedidoLineas.AddRange(nuevas);
    }

    private static IQueryable<Pedido> Visibles(AppDbContext db, ClaimsPrincipal user) => db.Pedidos.WhereVisibleParaUsuario(user);

    // ── Consultas ──────────────────────────────────────────────────────────────
    private static async Task<IResult> List(string? buscar, EstadoPedido? estado, int? page, int? pageSize, ClaimsPrincipal user,
        AppDbContext db, CancellationToken ct)
    {
        var pagina = Math.Max(1, page ?? 1); var tamano = Math.Clamp(pageSize is null or 0 ? 20 : pageSize.Value, 1, 100);
        var query = Visibles(db, user).AsNoTracking();
        if (estado.HasValue) query = query.Where(x => x.Estado == estado.Value);
        if (!string.IsNullOrWhiteSpace(buscar))
        {
            var term = buscar.Trim();
            var numero = int.TryParse(term, out var n) ? n : (int?)null;
            var like = $"%{term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
            query = query.Where(x => (numero.HasValue && x.Numero == numero.Value) ||
                EF.Functions.ILike(x.Proveedor, like) ||
                x.Lineas.Any(l => (l.Nota != null && EF.Functions.ILike(l.Nota, like)) || EF.Functions.ILike(l.TipoCesped.Nombre, like)));
        }
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(x => x.Numero).Skip((pagina - 1) * tamano).Take(tamano)
            .Select(x => new
            {
                x.Id, x.Numero, x.Fecha, x.Proveedor, estado = x.Estado.ToString(), x.FechaEnvio, x.FechaRecepcion,
                totalM2 = x.Lineas.Sum(l => (decimal?)l.CantidadPedidaM2) ?? 0m,
                totalRecibidoM2 = x.Lineas.Sum(l => l.CantidadRecibidaM2),
                cantidadLineas = x.Lineas.Count(l => l.CantidadPedidaM2 > 0)
            }).ToListAsync(ct);
        return Results.Ok(new { items, total, page = pagina, pageSize = tamano, totalPages = (int)Math.Ceiling(total / (double)tamano) });
    }

    private static async Task<IResult> Detail(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var p = await Visibles(db, user).AsNoTracking().Include(x => x.Lineas).ThenInclude(l => l.TipoCesped)
            .Include(x => x.DepositoRecepcion).SingleOrDefaultAsync(x => x.Id == id, ct);
        return p is null ? Results.NotFound() : Results.Ok(DetailDto(p));
    }

    private static object DetailDto(Pedido p) => new
    {
        p.Id, p.Numero, p.Fecha, p.Proveedor, p.Observaciones, estado = p.Estado.ToString(), p.FechaEnvio, p.FechaRecepcion,
        p.MotivoCancelacion, p.DepositoRecepcionId, depositoRecepcionNombre = p.DepositoRecepcion?.Nombre,
        fueEnviado = p.FechaEnvio.HasValue,
        totalM2 = p.Lineas.Sum(l => l.CantidadPedidaM2),
        totalRecibidoM2 = p.Estado == EstadoPedido.Recibido ? p.Lineas.Sum(l => l.CantidadRecibidaM2 ?? 0) : (decimal?)null,
        lineas = p.Lineas.OrderBy(l => l.Orden).Select(l => new
        {
            l.Id, l.TipoCespedId, producto = l.TipoCesped.Nombre, l.Color, l.Nota, l.Orden,
            cantidadPedidaM2 = l.CantidadPedidaM2, cantidadRecibidaM2 = l.CantidadRecibidaM2,
            diferenciaM2 = l.CantidadRecibidaM2.HasValue ? l.CantidadRecibidaM2.Value - l.CantidadPedidaM2 : (decimal?)null
        })
    };

    // ── Alta, edición y estados ────────────────────────────────────────────────
    private static async Task<IResult> Create(PedidoRequest r, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var (lineas, errors) = await ValidarPedido(r, user, db, ct);
        if (errors.Count > 0) return Results.ValidationProblem(errors);
        var sucursalId = user.SucursalId()!.Value;
        Pedido? created = null; var attempt = 0;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            if (attempt++ > 0) db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            // Serializa las altas de la sucursal aunque todavía no haya pedidos (mismo patrón que presupuestos).
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Sucursales\" WHERE \"Id\" = {sucursalId} FOR UPDATE", ct);
            var max = await db.Pedidos.IgnoreQueryFilters().Where(x => x.SucursalId == sucursalId).MaxAsync(x => (int?)x.Numero, ct) ?? 0;
            var p = new Pedido
            {
                SucursalId = sucursalId, Numero = max + 1, Fecha = r.Fecha,
                Proveedor = Clean(r.Proveedor) ?? Pedido.ProveedorPorDefecto, Observaciones = Clean(r.Observaciones)
            };
            p.Lineas = lineas.Select((x, i) => new PedidoLinea { TipoCespedId = x.TipoCespedId, Color = x.Color, CantidadPedidaM2 = x.CantidadM2, Nota = x.Nota, Orden = i }).ToList();
            db.Pedidos.Add(p);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            created = p;
        });
        return Results.Created($"/api/pedidos/{created!.Id}", new { created.Id, created.Numero });
    }

    private static async Task<IResult> Update(Guid id, PedidoRequest r, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var p = await Visibles(db, user).Include(x => x.Lineas).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (p is null) return Results.NotFound();
        if (EstadoError(p.Estado) is { } estadoError) return Results.Conflict(new { message = estadoError });
        var (lineas, errors) = await ValidarPedido(r, user, db, ct);
        if (errors.Count > 0) return Results.ValidationProblem(errors);
        if (p.Estado == EstadoPedido.Enviado && lineas.Count == 0)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["lineas"] = [SinLineasParaEnviar] });
        p.Fecha = r.Fecha; p.Proveedor = Clean(r.Proveedor) ?? Pedido.ProveedorPorDefecto; p.Observaciones = Clean(r.Observaciones);
        ReemplazarLineas(p, lineas, db);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> CambiarEstado(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct,
        Func<Pedido, string?> cambiar)
    {
        var p = await Visibles(db, user).Include(x => x.Lineas).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (p is null) return Results.NotFound();
        if (EstadoError(p.Estado) is { } estadoError) return Results.Conflict(new { message = estadoError });
        if (cambiar(p) is { } error) return Results.Conflict(new { message = error });
        await db.SaveChangesAsync(ct);
        return Results.Ok(new { p.Id, p.Numero, estado = p.Estado.ToString(), p.FechaEnvio });
    }

    private static Task<IResult> Enviar(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
        CambiarEstado(id, user, db, ct, p =>
        {
            if (p.Estado != EstadoPedido.Abierto) return "El pedido ya fue enviado.";
            if (p.Lineas.Count == 0) return SinLineasParaEnviar;
            p.Estado = EstadoPedido.Enviado; p.FechaEnvio = DateTimeOffset.UtcNow;
            return null;
        });

    private static Task<IResult> Reabrir(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
        CambiarEstado(id, user, db, ct, p =>
        {
            if (p.Estado != EstadoPedido.Enviado) return "Solo se pueden reabrir pedidos enviados.";
            // FechaEnvio se conserva: indica que el pedido ya salió alguna vez (no se puede eliminar).
            p.Estado = EstadoPedido.Abierto;
            return null;
        });

    private static async Task<IResult> Cancelar(Guid id, CancelarPedidoRequest? r, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var motivo = Clean(r?.Motivo);
        if (motivo?.Length > 500) return Results.ValidationProblem(new Dictionary<string, string[]> { ["motivo"] = ["El motivo no puede superar 500 caracteres."] });
        return await CambiarEstado(id, user, db, ct, p => { p.Estado = EstadoPedido.Cancelado; p.MotivoCancelacion = motivo; return null; });
    }

    private static async Task<IResult> Delete(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var p = await Visibles(db, user).Include(x => x.Lineas).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (p is null) return Results.NotFound();
        if (p.Estado != EstadoPedido.Abierto || p.FechaEnvio.HasValue) return Results.Conflict(new { message = SoloAbiertoSinEnviar });
        db.Pedidos.Remove(p);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    // ── Recepción ──────────────────────────────────────────────────────────────
    private sealed class EstadoConflict(string message) : Exception(message);

    private static async Task<IResult> Recibir(Guid id, RecepcionPedidoRequest r, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var pedido = await Visibles(db, user).AsNoTracking().Include(x => x.Lineas).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (pedido is null) return Results.NotFound();
        if (EstadoError(pedido.Estado) is { } estadoError) return Results.Conflict(new { message = estadoError });

        var errors = new Dictionary<string, string[]>();
        var observaciones = Clean(r.Observaciones);
        if (observaciones?.Length > 500) errors["observaciones"] = ["Las observaciones no pueden superar 500 caracteres."];
        var lineas = r.Lineas ?? [];
        if (lineas.Count > MaxLineas * 2) errors["lineas"] = [$"La recepción admite hasta {MaxLineas * 2} líneas."];
        for (var i = 0; i < lineas.Count && !errors.ContainsKey("lineas"); i++)
        {
            var l = lineas[i];
            if (l.CantidadM2 < 0) errors[$"lineas[{i}].cantidadM2"] = ["La cantidad no puede ser negativa."];
            else if (TieneMasDeDosDecimales(l.CantidadM2)) errors[$"lineas[{i}].cantidadM2"] = ["La cantidad admite hasta 2 decimales."];
            else if (l.CantidadM2 > MaxCantidadM2) errors[$"lineas[{i}].cantidadM2"] = ["La cantidad es demasiado grande."];
        }
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        // Filas vinculadas a una línea del pedido: la línea tiene que ser de este pedido, aparecer una sola vez y
        // coincidir en producto y color. Un id que ya no existe significa que el pedido se editó (las líneas se reemplazan).
        var lineasPedido = pedido.Lineas.ToDictionary(x => x.Id);
        var ajenas = lineas.Where(l => l.PedidoLineaId is { } lid && !lineasPedido.ContainsKey(lid)).Select(l => l.PedidoLineaId!.Value).Distinct().ToArray();
        var deOtroPedido = ajenas.Length == 0 ? [] : (await db.PedidoLineas.IgnoreQueryFilters().AsNoTracking()
            .Where(x => ajenas.Contains(x.Id)).Select(x => x.Id).ToListAsync(ct)).ToHashSet();
        var idsVistos = new Dictionary<Guid, int>();
        var pedidoCambio = false;
        for (var i = 0; i < lineas.Count; i++)
        {
            if (lineas[i].PedidoLineaId is not { } lid) continue;
            var key = $"lineas[{i}].pedidoLineaId";
            if (idsVistos.TryGetValue(lid, out var previa)) { errors[key] = [$"La línea del pedido ya figura en la fila {previa + 1} de la recepción."]; continue; }
            idsVistos[lid] = i;
            if (!lineasPedido.TryGetValue(lid, out var lp))
            {
                if (deOtroPedido.Contains(lid)) errors[key] = ["La línea no pertenece a este pedido."];
                else pedidoCambio = true;
                continue;
            }
            if (!CoincideConLinea(lp, lineas[i].TipoCespedId, lineas[i].Color))
                errors[key] = ["El producto o el color no coinciden con la línea del pedido. Para recibir otro producto, quitá la fila y agregá una nueva."];
        }
        if (errors.Count > 0) return Results.ValidationProblem(errors);
        if (pedidoCambio) return Results.Conflict(new { message = PedidoCambio });

        // Las filas en 0 representan lo que no llegó: no generan ingreso (la línea del pedido queda con recibido 0).
        var conCantidad = lineas.Select((l, i) => (Linea: l, Index: i)).Where(x => x.Linea.CantidadM2 > 0).ToList();
        if (conCantidad.Count == 0) return Results.ValidationProblem(new Dictionary<string, string[]> { ["lineas"] = [SinCantidadesRecibidas] });

        if (!await SucursalDepositoService.CanUseDeposit(user, db, r.DepositoId, ct))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["depositoId"] = ["Seleccioná un depósito de la sucursal activa."] });
        if (await StockColorRules.RejectIfNoStockControl(db, r.DepositoId, ct) is { } sinControl) return sinControl;

        var ids = conCantidad.Select(x => x.Linea.TipoCespedId).Distinct().ToArray();
        var productos = await db.TiposCesped.AsNoTracking().Where(p => ids.Contains(p.Id) && p.Activo &&
            (p.DepositoId == r.DepositoId || p.Depositos.Any(d => d.DepositoId == r.DepositoId))).ToDictionaryAsync(p => p.Id, ct);
        // Un ingreso por fila: las filas no se agrupan por variante, así cada línea conserva su cantidad y su nota.
        var recibidas = new List<LineaRecibida>();
        foreach (var (l, i) in conCantidad)
        {
            if (!productos.TryGetValue(l.TipoCespedId, out var producto))
            { errors[$"lineas[{i}].tipoCespedId"] = ["Seleccioná un producto activo del depósito."]; continue; }
            // Futuro: acá se enchufaría la recepción de productos por lotes (rollos A/B/C con código de barras).
            if (producto.ControlPorLotes)
            { errors[$"lineas[{i}].tipoCespedId"] = [$"{producto.Nombre} se controla por lotes y por ahora no se puede recibir desde Pedidos."]; continue; }
            var (color, colorError) = StockColorRules.NormalizeVariantColor(producto, l.Color);
            if (colorError is not null) { errors[$"lineas[{i}].color"] = [colorError]; continue; }
            recibidas.Add(new LineaRecibida(l.PedidoLineaId, producto.Id, color, l.CantidadM2));
        }
        if (errors.Count > 0) return Results.ValidationProblem(errors);
        var idsEnviados = idsVistos.Keys.ToList();

        var usuario = user.Identity?.Name ?? user.FindFirstValue("usuario") ?? "sistema";
        var strategy = db.Database.CreateExecutionStrategy();
        var attempt = 0;
        Pedido? recibidoPedido = null;
        try
        {
            await strategy.ExecuteAsync(async () =>
            {
                if (attempt++ > 0) db.ChangeTracker.Clear();
                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                // Bloquea el pedido: dos recepciones simultáneas se ordenan y la segunda ve el estado Recibido.
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Pedidos\" WHERE \"Id\" = {id} FOR UPDATE", ct);
                var p = await Visibles(db, user).Include(x => x.Lineas).SingleAsync(x => x.Id == id, ct);
                if (EstadoError(p.Estado) is { } conflicto) throw new EstadoConflict(conflicto);
                // Revalida contra las líneas recargadas: si alguien editó el pedido entre la carga y la confirmación, no se ingresa nada.
                var actuales = p.Lineas.ToDictionary(x => x.Id);
                if (idsEnviados.Any(x => !actuales.ContainsKey(x)) ||
                    recibidas.Any(x => x.PedidoLineaId is { } lid && !CoincideConLinea(actuales[lid], x.TipoCespedId, x.Color)))
                    throw new EstadoConflict(PedidoCambio);
                var ahora = DateTime.UtcNow;
                foreach (var v in recibidas)
                    db.MovimientosStock.Add(new MovimientoStock
                    {
                        DepositoId = r.DepositoId, TipoCespedId = v.TipoCespedId, ImportacionId = null, Color = v.Color,
                        PedidoId = p.Id, Tipo = TipoMovimientoStock.Ingreso, CantidadM2 = v.Cantidad, Fecha = ahora, Usuario = usuario,
                        Observaciones = ObservacionRecepcion(p.Numero, observaciones, v.PedidoLineaId is { } lid ? actuales[lid].Nota : null)
                    });
                var nuevas = AplicarRecepcion(p.Lineas, recibidas);
                foreach (var linea in nuevas) { linea.PedidoId = p.Id; p.Lineas.Add(linea); db.PedidoLineas.Add(linea); }
                p.Estado = EstadoPedido.Recibido; p.DepositoRecepcionId = r.DepositoId; p.FechaRecepcion = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                recibidoPedido = p;
            });
        }
        catch (EstadoConflict ex) { return Results.Conflict(new { message = ex.Message }); }

        var recibido = recibidoPedido!;
        var nombres = await db.TiposCesped.AsNoTracking().Where(x => recibido.Lineas.Select(l => l.TipoCespedId).Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.Nombre, ct);
        // Diferencias por línea (no por variante): dos líneas del mismo color con distinta nota se informan por separado.
        var diferencias = recibido.Lineas.OrderBy(l => l.Orden)
            .Where(l => (l.CantidadRecibidaM2 ?? 0) != l.CantidadPedidaM2)
            .Select(l => new
            {
                lineaId = l.Id, l.TipoCespedId, producto = nombres.GetValueOrDefault(l.TipoCespedId, ""), l.Color, l.Nota,
                pedidoM2 = l.CantidadPedidaM2, recibidoM2 = l.CantidadRecibidaM2 ?? 0, diferenciaM2 = (l.CantidadRecibidaM2 ?? 0) - l.CantidadPedidaM2
            });
        return Results.Ok(new
        {
            pedidoId = recibido.Id, numero = recibido.Numero, totalM2 = recibidas.Sum(x => x.Cantidad),
            lineasIngresadas = recibidas.Count, diferencias
        });
    }

    // ── PDF ────────────────────────────────────────────────────────────────────
    private static async Task<IResult> Pdf(Guid id, ClaimsPrincipal user, AppDbContext db, SucursalBrandingService brandingService,
        ILoggerFactory loggerFactory, HttpContext http, CancellationToken ct)
    {
        var p = await Visibles(db, user).AsNoTracking().Include(x => x.Lineas).ThenInclude(l => l.TipoCesped).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (p is null) return Results.NotFound();
        var branding = await brandingService.GetAsync(p.SucursalId, ct);
        if (branding is null) return Results.NotFound();
        byte[] bytes;
        try { bytes = PedidoPdf.Generate(p, branding); }
        catch (Exception ex) when (branding.Logo is not null)
        {
            loggerFactory.CreateLogger("PedidoPdf").LogWarning(ex, "No se pudo usar el logo de la sucursal {SucursalId} en el pedido.", p.SucursalId);
            bytes = PedidoPdf.Generate(p, branding with { Logo = null, LogoContentType = null });
        }
        http.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        return Results.File(bytes, "application/pdf", $"Pedido-{p.Numero:00000}.pdf");
    }
}

internal static class PedidoPdf
{
    private const string Green = "#173F32";
    private static readonly CultureInfo Argentina = CultureInfo.GetCultureInfo("es-AR");
    internal static string M2(decimal value) => $"{value.ToString("N2", Argentina)} m²";

    /// <summary>
    /// Totales por producto y color, en orden de primera aparición. Vacío si ninguna variante se repite:
    /// en ese caso el PDF no muestra el cuadro de resumen.
    /// </summary>
    internal static IReadOnlyList<(string Producto, string? Color, decimal TotalM2)> ResumenPorVariante(IEnumerable<PedidoLinea> lineas)
    {
        var grupos = lineas.GroupBy(l => (l.TipoCespedId, (l.Color ?? "").ToUpperInvariant())).ToList();
        if (!grupos.Any(g => g.Count() > 1)) return [];
        return grupos.Select(g => (g.First().TipoCesped?.Nombre ?? "", g.First().Color, g.Sum(x => x.CantidadPedidaM2))).ToList();
    }

    internal static byte[] Generate(Pedido p, SucursalBranding branding)
    {
        QuestPDF.Settings.License = LicenseType.Evaluation;
        var lineas = p.Lineas.Where(l => l.CantidadPedidaM2 > 0).OrderBy(l => l.Orden).ToList();
        return Document.Create(document => document.Page(page =>
        {
            page.Size(PageSizes.A4); page.Margin(32);
            page.DefaultTextStyle(x => x.FontFamily("Arial").FontSize(9).FontColor(Colors.Grey.Darken4));
            page.Header().BorderBottom(2).BorderColor(Green).PaddingBottom(10).Row(row =>
            {
                if (branding.Logo is not null) row.ConstantItem(130).Height(48).AlignMiddle().Image(branding.Logo).FitArea();
                else row.ConstantItem(200).AlignMiddle().Text(branding.RazonSocial).FontSize(14).Bold().FontColor(Green);
                row.RelativeItem().AlignRight().Column(c =>
                {
                    c.Item().AlignRight().Text("PEDIDO").FontSize(16).Bold().FontColor(Green);
                    c.Item().AlignRight().Text($"N.º {p.Numero:00000}").FontSize(11);
                    c.Item().AlignRight().Text($"Fecha: {p.Fecha:dd/MM/yyyy}");
                });
            });
            page.Content().PaddingTop(14).Column(c =>
            {
                c.Spacing(10);
                c.Item().Text(t => { t.Span("Proveedor: ").Bold(); t.Span(p.Proveedor); });
                if (!string.IsNullOrWhiteSpace(p.Observaciones))
                    c.Item().Text(t => { t.Span("Observaciones: ").Bold(); t.Span(p.Observaciones); });
                c.Item().Table(t =>
                {
                    t.ColumnsDefinition(x => { x.RelativeColumn(3); x.RelativeColumn(2); x.RelativeColumn(1.4f); x.RelativeColumn(3); });
                    t.Header(h =>
                    {
                        foreach (var s in new[] { "Producto", "Color", "Cantidad", "Nota" })
                            h.Cell().Background(Green).Padding(5).Text(s).FontColor(Colors.White).Bold();
                    });
                    foreach (var l in lineas)
                    {
                        t.Cell().BorderBottom(1).BorderColor("#DDE5DF").Padding(5).Text(l.TipoCesped.Nombre);
                        t.Cell().BorderBottom(1).BorderColor("#DDE5DF").Padding(5).Text(l.Color ?? "—");
                        t.Cell().BorderBottom(1).BorderColor("#DDE5DF").Padding(5).AlignRight().Text(M2(l.CantidadPedidaM2)).Bold();
                        t.Cell().BorderBottom(1).BorderColor("#DDE5DF").Padding(5).Text(l.Nota ?? "");
                    }
                });
                c.Item().AlignRight().Text($"Total: {M2(lineas.Sum(l => l.CantidadPedidaM2))}").FontSize(11).Bold().FontColor(Green);
                var resumen = ResumenPorVariante(lineas);
                if (resumen.Count > 0)
                {
                    c.Item().PaddingTop(6).Text("Resumen por producto y color").FontSize(10).Bold().FontColor(Green);
                    c.Item().Table(t =>
                    {
                        t.ColumnsDefinition(x => { x.RelativeColumn(3); x.RelativeColumn(2); x.RelativeColumn(1.4f); x.RelativeColumn(3); });
                        t.Header(h =>
                        {
                            foreach (var s in new[] { "Producto", "Color", "Total" })
                                h.Cell().Background(Green).Padding(5).Text(s).FontColor(Colors.White).Bold();
                            h.Cell();
                        });
                        foreach (var (producto, color, total) in resumen)
                        {
                            t.Cell().BorderBottom(1).BorderColor("#DDE5DF").Padding(5).Text(producto);
                            t.Cell().BorderBottom(1).BorderColor("#DDE5DF").Padding(5).Text(color ?? "—");
                            t.Cell().BorderBottom(1).BorderColor("#DDE5DF").Padding(5).AlignRight().Text(M2(total)).Bold();
                            t.Cell();
                        }
                    });
                }
            });
            var footer = string.Join(" · ", new[] { branding.RazonSocial, branding.Domicilio, branding.Telefono, branding.Email }
                .Where(x => !string.IsNullOrWhiteSpace(x)));
            page.Footer().AlignCenter().Text(footer).FontSize(7).FontColor(Colors.Grey.Darken1);
        })).GeneratePdf();
    }
}
