using Api.Features.Auth;
using Api.Features.Presupuestos;
using Api.Shared.Common;
using Api.Shared.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Api.Features.Sucursales;

/// <summary>ControlaStock null = no cambiar (en el alta, true).</summary>
public record DepositoRequest(string Nombre, bool Activo = true, bool? ControlaStock = null);
public record SucursalRequest(string Nombre, Guid? DepositoPropioId, int? PuntoVentaAfip, bool Activo = true,
    string? NombreDeposito = null, string? RazonSocial = null, string? Cuit = null,
    string? CondicionIva = null, string? DomicilioFiscal = null, string? Localidad = null,
    string? Telefono = null, string? Email = null, DateOnly? InicioActividades = null,
    string? IngresosBrutos = null, bool UsaImportaciones = true, bool? UsaCuentasCaja = null,
    string? PresupuestoTextoFinanciacion = null, string? PresupuestoTextoEntrega = null,
    string? PresupuestoTextoGarantia = null, string? PresupuestoTextoValidez = null, bool? UsaPedidos = null,
    bool? UsaSeguimientoPresupuestos = null, bool? UsaContabilidad = null);
public record EstadoMaestroRequest(bool Activo);

public static class SucursalEndpoints
{
    internal static readonly Guid HistoricalSucursalId = Guid.Parse("7B100000-0000-0000-0000-FFFFFFFFFFFF");
    private static readonly HashSet<string> CondicionesIva = new(StringComparer.OrdinalIgnoreCase)
        { "Responsable Inscripto", "Monotributo", "Exento" };

    public static void MapSucursalEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/sucursales").WithTags("Administración - Sucursales");
        g.MapGet("/depositos", ListDepositos).RequireAuthorization("Administrador");
        g.MapPost("/depositos", CreateDeposito).RequireAuthorization("Administrador");
        g.MapPut("/depositos/{id:guid}", UpdateDeposito).RequireAuthorization("Administrador");
        g.MapPatch("/depositos/{id:guid}/estado", SetDepositoEstado).RequireAuthorization("Administrador");
        g.MapGet("/depositos/{id:guid}/resumen", ResumenDeposito).RequireAuthorization("Administrador");
        g.MapDelete("/depositos/{id:guid}", DeleteDeposito).RequireAuthorization("Administrador");
        g.MapGet("/", ListSucursales).RequireAuthorization("Administrador");
        g.MapPost("/", CreateSucursal).RequireAuthorization("Administrador");
        g.MapPut("/{id:guid}", UpdateSucursal).RequireAuthorization("Administrador");
        g.MapPatch("/{id:guid}/estado", SetSucursalEstado).RequireAuthorization("Administrador");
        g.MapDelete("/{id:guid}", DeleteSucursal).RequireAuthorization("Administrador");
        g.MapPut("/{id:guid}/logo", PutLogo).DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute(2 * 1024 * 1024))
            .RequireAuthorization("Administrador");
        g.MapDelete("/{id:guid}/logo", DeleteLogo).RequireAuthorization("Administrador");
        g.MapGet("/{id:guid}/logo", GetLogo).RequireAuthorization();
    }

    internal const string DepositoPropioDebeControlarStock = "El depósito propio de la sucursal tiene que controlar stock.";
    internal const string DepositoConVentasSinStock = "Este depósito tiene ventas cargadas sin control de stock: no puede volver a controlar stock.";
    private static object DepositoDto(Deposito x, bool esPropio) => new { x.Id, x.SucursalId, x.Nombre, x.Activo, x.ControlaStock, esPropio };
    private static Task<bool> EsDepositoPropio(AppDbContext db, Guid id, CancellationToken ct) =>
        db.Sucursales.AnyAsync(s => s.DepositoPropioId == id, ct);
    private sealed record SucursalResponse(Guid Id, string Nombre, Guid DepositoPropioId,
        string DepositoPropioNombre, int? PuntoVentaAfip, bool Activo, string? RazonSocial,
        string? Cuit, string? CondicionIva, string? DomicilioFiscal, string? Localidad,
        string? Telefono, string? Email, DateOnly? InicioActividades, string? IngresosBrutos,
        int UsuariosAsignados, bool TieneLogo, DateTimeOffset? LogoActualizado, bool UsaImportaciones, bool UsaCuentasCaja,
        string? PresupuestoTextoFinanciacion, string? PresupuestoTextoEntrega,
        string? PresupuestoTextoGarantia, string? PresupuestoTextoValidez, bool UsaPedidos,
        bool UsaSeguimientoPresupuestos, DateOnly? SeguimientoPresupuestosDesde, bool UsaContabilidad);
    private static SucursalResponse SucursalDto(Sucursal x, int usuariosAsignados = 0,
        bool tieneLogo = false, DateTimeOffset? logoActualizado = null) => new(
        x.Id, x.Nombre, x.DepositoPropioId, x.DepositoPropio.Nombre, x.PuntoVentaAfip,
        x.Activo, x.RazonSocial, x.Cuit, x.CondicionIva, x.DomicilioFiscal, x.Localidad,
        x.Telefono, x.Email, x.InicioActividades, x.IngresosBrutos, usuariosAsignados,
        tieneLogo, logoActualizado, x.UsaImportaciones, x.UsaCuentasCaja,
        x.PresupuestoTextoFinanciacion, x.PresupuestoTextoEntrega, x.PresupuestoTextoGarantia, x.PresupuestoTextoValidez,
        x.UsaPedidos, x.UsaSeguimientoPresupuestos, x.SeguimientoPresupuestosDesde, x.UsaContabilidad);
    private static string? Clean(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    internal static string? NormalizeCuit(string? value)
    {
        value = Clean(value);
        if (value is null) return null;
        return value.All(c => char.IsDigit(c) || c is ' ' or '-')
            ? new string(value.Where(char.IsDigit).ToArray()) : value;
    }
    internal static bool IsValidCuit(string value)
    {
        if (value.Length != 11 || !value.All(char.IsDigit)) return false;
        int[] weights = [5, 4, 3, 2, 7, 6, 5, 4, 3, 2];
        var sum = value.Take(10).Select((c, i) => (c - '0') * weights[i]).Sum();
        var verifier = 11 - sum % 11;
        verifier = verifier == 11 ? 0 : verifier == 10 ? 9 : verifier;
        return verifier == value[10] - '0';
    }
    internal static Dictionary<string, string[]> Validate(SucursalRequest r)
    {
        var e = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(r.Nombre)) e["nombre"] = ["El nombre es obligatorio."];
        else if (r.Nombre.Trim().Length > 150) e["nombre"] = ["El nombre no puede superar 150 caracteres."];
        var cuit = NormalizeCuit(r.Cuit);
        if (cuit is not null && !IsValidCuit(cuit)) e["cuit"] = ["Ingresá un CUIT válido de 11 dígitos."];
        if (r.PuntoVentaAfip is < 1 or > 99999) e["puntoVentaAfip"] = ["El punto de venta debe estar entre 1 y 99999."];
        var condicion = Clean(r.CondicionIva);
        if (condicion is not null && !CondicionesIva.Contains(condicion)) e["condicionIva"] = ["Seleccioná una condición de IVA válida."];
        if (Clean(r.NombreDeposito)?.Length > 150) e["nombreDeposito"] = ["El nombre del depósito no puede superar 150 caracteres."];
        AddMax(e, "razonSocial", r.RazonSocial, 200);
        AddMax(e, "domicilioFiscal", r.DomicilioFiscal, 250);
        AddMax(e, "localidad", r.Localidad, 150);
        AddMax(e, "telefono", r.Telefono, 50);
        AddMax(e, "email", r.Email, 200);
        AddMax(e, "ingresosBrutos", r.IngresosBrutos, 50);
        AddMaxTexto(e, "presupuestoTextoFinanciacion", r.PresupuestoTextoFinanciacion, SucursalTextosPresupuesto.MaxFinanciacion, "de financiación");
        AddMaxTexto(e, "presupuestoTextoEntrega", r.PresupuestoTextoEntrega, SucursalTextosPresupuesto.MaxEntrega, "de entrega");
        AddMaxTexto(e, "presupuestoTextoGarantia", r.PresupuestoTextoGarantia, SucursalTextosPresupuesto.MaxGarantia, "de garantía");
        AddMaxTexto(e, "presupuestoTextoValidez", r.PresupuestoTextoValidez, SucursalTextosPresupuesto.MaxValidez, "de validez");
        return e;
    }
    private static void AddMax(Dictionary<string, string[]> errors, string field, string? value, int max)
    {
        if (Clean(value)?.Length > max) errors[field] = [$"No puede superar {max} caracteres."];
    }
    private static void AddMaxTexto(Dictionary<string, string[]> errors, string field, string? value, int max, string nombre)
    {
        if (SucursalTextosPresupuesto.Normalize(value)?.Length > max) errors[field] = [$"El texto {nombre} admite hasta {max} caracteres."];
    }
    private static Dictionary<string, string[]>? ValidateName(string? n) =>
        string.IsNullOrWhiteSpace(n) ? new() { ["nombre"] = ["El nombre es obligatorio."] } :
        n.Trim().Length > 150 ? new() { ["nombre"] = ["El nombre no puede superar 150 caracteres."] } : null;
    private static void Apply(Sucursal x, SucursalRequest r)
    {
        x.Nombre = r.Nombre.Trim(); x.PuntoVentaAfip = r.PuntoVentaAfip; x.Activo = r.Activo;
        x.RazonSocial = Clean(r.RazonSocial); x.Cuit = NormalizeCuit(r.Cuit);
        x.CondicionIva = Clean(r.CondicionIva); x.DomicilioFiscal = Clean(r.DomicilioFiscal);
        x.Localidad = Clean(r.Localidad); x.Telefono = Clean(r.Telefono); x.Email = Clean(r.Email);
        x.InicioActividades = r.InicioActividades; x.IngresosBrutos = Clean(r.IngresosBrutos);
        x.UsaImportaciones = r.UsaImportaciones;
        // null = no cambiar (clientes anteriores a las cajas).
        if (r.UsaCuentasCaja.HasValue) x.UsaCuentasCaja = r.UsaCuentasCaja.Value;
        // null = no cambiar (clientes anteriores a los pedidos).
        if (r.UsaPedidos.HasValue) x.UsaPedidos = r.UsaPedidos.Value;
        // null = no cambiar. Al activarlo, PrepararActivacion fija la fecha de inicio y los estados iniciales.
        if (r.UsaSeguimientoPresupuestos.HasValue) x.UsaSeguimientoPresupuestos = r.UsaSeguimientoPresupuestos.Value;
        // null = no cambiar (clientes anteriores a Contabilidad). Se activa a mano por sucursal.
        if (r.UsaContabilidad.HasValue) x.UsaContabilidad = r.UsaContabilidad.Value;
        // Textos del presupuesto: null = no cambiar (clientes que no los envían); vacío o en blanco = volver al texto estándar.
        if (r.PresupuestoTextoFinanciacion is not null) x.PresupuestoTextoFinanciacion = SucursalTextosPresupuesto.Normalize(r.PresupuestoTextoFinanciacion);
        if (r.PresupuestoTextoEntrega is not null) x.PresupuestoTextoEntrega = SucursalTextosPresupuesto.Normalize(r.PresupuestoTextoEntrega);
        if (r.PresupuestoTextoGarantia is not null) x.PresupuestoTextoGarantia = SucursalTextosPresupuesto.Normalize(r.PresupuestoTextoGarantia);
        if (r.PresupuestoTextoValidez is not null) x.PresupuestoTextoValidez = SucursalTextosPresupuesto.Normalize(r.PresupuestoTextoValidez);
    }

    private static async Task<IReadOnlyList<object>> ListDepositos(ClaimsPrincipal u, AppDbContext db, CancellationToken ct) =>
        (await SucursalDepositoService.VisibleDeposits(db.Depositos.AsNoTracking(), u).OrderBy(x => x.Nombre)
            .Select(x => new { Deposito = x, EsPropio = x.Sucursales.Any() }).ToListAsync(ct))
            .Select(x => DepositoDto(x.Deposito, x.EsPropio)).ToList();
    private static async Task<IResult> CreateDeposito(DepositoRequest r, ClaimsPrincipal u, AppDbContext db, CancellationToken ct)
    {
        var e = ValidateName(r.Nombre); if (e is not null) return Results.ValidationProblem(e);
        var sid = u.SucursalId(); if (!sid.HasValue) return Results.ValidationProblem(new Dictionary<string, string[]> { ["sucursal"] = ["Seleccioná una sucursal activa."] });
        var name = r.Nombre.Trim();
        if (await db.Depositos.AnyAsync(x => x.SucursalId == sid && x.Nombre == name, ct)) return Results.Conflict(new { message = "Ya existe un depósito con ese nombre." });
        var x = new Deposito { SucursalId = sid, Nombre = name, Activo = r.Activo, ControlaStock = r.ControlaStock ?? true }; db.Add(x); await db.SaveChangesAsync(ct);
        return Results.Created($"/api/sucursales/depositos/{x.Id}", DepositoDto(x, false));
    }
    private static async Task<IResult> UpdateDeposito(Guid id, DepositoRequest r, ClaimsPrincipal u, AppDbContext db, CancellationToken ct)
    {
        var e = ValidateName(r.Nombre); if (e is not null) return Results.ValidationProblem(e);
        var x = await SucursalDepositoService.VisibleDeposits(db.Depositos, u).SingleOrDefaultAsync(x => x.Id == id, ct); if (x is null) return Results.NotFound();
        var name = r.Nombre.Trim();
        if (await db.Depositos.AnyAsync(d => d.Id != id && d.SucursalId == x.SucursalId && d.Nombre == name, ct)) return Results.Conflict(new { message = "Ya existe un depósito con ese nombre." });
        if (!r.Activo && await db.Sucursales.AnyAsync(s => s.DepositoPropioId == id && s.Activo, ct)) return Results.Conflict(new { message = "El depósito pertenece a una sucursal activa." });
        var esPropio = await EsDepositoPropio(db, id, ct);
        if (r.ControlaStock.HasValue && r.ControlaStock.Value != x.ControlaStock)
        {
            // true → false: permitido; el historial queda congelado y las ventas viejas siguen su propio MueveStock.
            if (!r.ControlaStock.Value && esPropio) return Results.Conflict(new { message = DepositoPropioDebeControlarStock });
            // false → true: no, si ya hay ventas que no movieron stock (no se mezclan ventas con y sin stock).
            if (r.ControlaStock.Value && await db.Ventas.IgnoreQueryFilters().AnyAsync(v => v.DepositoId == id && !v.MueveStock, ct))
                return Results.Conflict(new { message = DepositoConVentasSinStock });
            x.ControlaStock = r.ControlaStock.Value;
        }
        x.Nombre = name; x.Activo = r.Activo; await db.SaveChangesAsync(ct); return Results.Ok(DepositoDto(x, esPropio));
    }
    private static async Task<IResult> SetDepositoEstado(Guid id, EstadoMaestroRequest r, ClaimsPrincipal u, AppDbContext db, CancellationToken ct)
    {
        var x = await SucursalDepositoService.VisibleDeposits(db.Depositos, u).SingleOrDefaultAsync(x => x.Id == id, ct); if (x is null) return Results.NotFound();
        if (!r.Activo && await db.Sucursales.AnyAsync(s => s.DepositoPropioId == id && s.Activo, ct)) return Results.Conflict(new { message = "El depósito pertenece a una sucursal activa." });
        x.Activo = r.Activo; await db.SaveChangesAsync(ct); return Results.Ok(DepositoDto(x, await EsDepositoPropio(db, id, ct)));
    }
    /// <summary>
    /// Resumen para avisar antes de pasar un depósito a "sin control de stock": ventas, movimientos y
    /// saldo actual por producto / importación / color (solo saldos distintos de cero).
    /// </summary>
    private static async Task<IResult> ResumenDeposito(Guid id, ClaimsPrincipal u, AppDbContext db, CancellationToken ct)
    {
        var x = await SucursalDepositoService.VisibleDeposits(db.Depositos.AsNoTracking(), u).SingleOrDefaultAsync(d => d.Id == id, ct);
        if (x is null) return Results.NotFound();
        var ventas = db.Ventas.IgnoreQueryFilters().AsNoTracking().Where(v => v.DepositoId == id && v.Estado != EstadoVenta.Cancelada);
        var saldos = await db.MovimientosStock.AsNoTracking().Where(m => m.DepositoId == id)
            .GroupBy(m => new { Producto = m.TipoCesped.Nombre, Importacion = m.Importacion != null ? m.Importacion.Codigo : null, m.Color })
            .Select(g => new
            {
                producto = g.Key.Producto, codigoImportacion = g.Key.Importacion, color = g.Key.Color,
                saldoM2 = g.Sum(m => m.Tipo == TipoMovimientoStock.SalidaPorVenta || m.Tipo == TipoMovimientoStock.AjusteSalida ? -m.CantidadM2 : m.CantidadM2)
            })
            .Where(g => g.saldoM2 != 0).OrderBy(g => g.producto).ThenBy(g => g.codigoImportacion).ThenBy(g => g.color).ToListAsync(ct);
        return Results.Ok(new
        {
            depositoId = x.Id, x.Nombre, x.ControlaStock, esPropio = await EsDepositoPropio(db, id, ct),
            ventas = await ventas.CountAsync(ct),
            ultimaVenta = await ventas.MaxAsync(v => (DateOnly?)v.FechaVenta, ct),
            ventasSinStock = await db.Ventas.IgnoreQueryFilters().CountAsync(v => v.DepositoId == id && !v.MueveStock, ct),
            movimientos = await db.MovimientosStock.CountAsync(m => m.DepositoId == id, ct),
            saldoTotalM2 = saldos.Where(s => s.saldoM2 > 0).Sum(s => s.saldoM2),
            saldos
        });
    }
    private static async Task<IResult> DeleteDeposito(Guid id, ClaimsPrincipal u, AppDbContext db, CancellationToken ct)
    {
        var x = await SucursalDepositoService.VisibleDeposits(db.Depositos, u).SingleOrDefaultAsync(x => x.Id == id, ct); if (x is null) return Results.NotFound();
        if (await db.MovimientosStock.AnyAsync(m => m.DepositoId == id, ct) || await db.Sucursales.AnyAsync(s => s.DepositoPropioId == id, ct))
            return Results.Conflict(new { message = "El depósito tiene datos asociados. Podés desactivarlo en lugar de eliminarlo." });
        db.Remove(x); await db.SaveChangesAsync(ct); return Results.NoContent();
    }

    private static async Task<List<SucursalResponse>> ListSucursales(AppDbContext db, CancellationToken ct) =>
        await db.Sucursales.AsNoTracking().OrderBy(x => x.Nombre)
            .Select(x => new SucursalResponse(
                x.Id, x.Nombre, x.DepositoPropioId, x.DepositoPropio.Nombre, x.PuntoVentaAfip,
                x.Activo, x.RazonSocial, x.Cuit, x.CondicionIva, x.DomicilioFiscal, x.Localidad,
                x.Telefono, x.Email, x.InicioActividades, x.IngresosBrutos, x.Usuarios.Count,
                x.Logo != null, x.Logo == null ? null : x.Logo.UpdatedAt, x.UsaImportaciones, x.UsaCuentasCaja,
                x.PresupuestoTextoFinanciacion, x.PresupuestoTextoEntrega, x.PresupuestoTextoGarantia, x.PresupuestoTextoValidez,
                x.UsaPedidos, x.UsaSeguimientoPresupuestos, x.SeguimientoPresupuestosDesde, x.UsaContabilidad))
            .ToListAsync(ct);
    private static async Task<IResult?> CommonValidation(SucursalRequest r, Guid? except, AppDbContext db, CancellationToken ct)
    {
        var e = Validate(r); if (e.Count > 0) return Results.ValidationProblem(e);
        if (await db.Sucursales.AnyAsync(x => x.Id != except && x.Nombre == r.Nombre.Trim(), ct)) return Results.Conflict(new { message = "Ya existe una sucursal con ese nombre." });
        var cuit = NormalizeCuit(r.Cuit);
        if (cuit is not null && r.PuntoVentaAfip.HasValue &&
            await db.Sucursales.AnyAsync(x => x.Id != except && x.Cuit == cuit && x.PuntoVentaAfip == r.PuntoVentaAfip, ct))
            return Results.Conflict(new { message = "Ya existe una sucursal con ese CUIT y punto de venta." });
        return null;
    }
    private static IResult? ValidatePedidos(bool usaPedidos, bool usaImportaciones) =>
        SucursalConfigService.PedidosCompatibles(usaPedidos, usaImportaciones) ? null
            : Results.ValidationProblem(new Dictionary<string, string[]> { ["usaPedidos"] = [SucursalConfigService.PedidosSoloSinImportaciones] });
    private static async Task<IResult> CreateSucursal(SucursalRequest r, AppDbContext db, CancellationToken ct)
    {
        var invalid = await CommonValidation(r, null, db, ct); if (invalid is not null) return invalid;
        if (ValidatePedidos(r.UsaPedidos ?? false, r.UsaImportaciones) is { } pedidos) return pedidos;
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            try
            {
                Deposito d;
                if (r.DepositoPropioId.HasValue)
                {
                    d = await db.Depositos.SingleOrDefaultAsync(x => x.Id == r.DepositoPropioId && x.Activo, ct) ?? null!;
                    if (d is null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["depositoPropioId"] = ["Seleccioná un depósito activo."] });
                    if (d.SucursalId.HasValue) return Results.Conflict(new { message = "El depósito seleccionado ya pertenece a otra sucursal." });
                }
                else
                {
                    d = new Deposito { Nombre = Clean(r.NombreDeposito) ?? r.Nombre.Trim(), Activo = true };
                    db.Add(d); await db.SaveChangesAsync(ct);
                }
                var x = new Sucursal { DepositoPropioId = d.Id, DepositoPropio = d }; Apply(x, r);
                db.Add(x); await SeguimientoEndpoints.PrepararActivacion(db, x, ct); await db.SaveChangesAsync(ct); d.SucursalId = x.Id; await db.SaveChangesAsync(ct);
                await CuentasCajaService.EnsureDefaults(db, x.Id, ct);
                await tx.CommitAsync(ct); return Results.Created($"/api/sucursales/{x.Id}", SucursalDto(x));
            }
            catch (DbUpdateException)
            {
                await tx.RollbackAsync(ct);
                return Results.Conflict(new { message = "Ya existe una sucursal o depósito con esos datos." });
            }
        });
    }
    private static async Task<IResult> UpdateSucursal(Guid id, SucursalRequest r, AppDbContext db, CancellationToken ct)
    {
        var x = await db.Sucursales.Include(s => s.DepositoPropio).SingleOrDefaultAsync(s => s.Id == id, ct); if (x is null) return Results.NotFound();
        if (id == HistoricalSucursalId) return Results.Conflict(new { message = "La sucursal histórica no puede editarse fiscalmente." });
        var invalid = await CommonValidation(r, id, db, ct); if (invalid is not null) return invalid;
        if (ValidatePedidos(r.UsaPedidos ?? x.UsaPedidos, r.UsaImportaciones) is { } pedidos) return pedidos;
        if (r.DepositoPropioId.HasValue && r.DepositoPropioId != x.DepositoPropioId)
        {
            var d = await db.Depositos.SingleOrDefaultAsync(d => d.Id == r.DepositoPropioId && d.Activo, ct);
            if (d is null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["depositoPropioId"] = ["Seleccioná un depósito activo."] });
            if (d.SucursalId.HasValue && d.SucursalId != id) return Results.Conflict(new { message = "El depósito seleccionado pertenece a otra sucursal." });
            d.SucursalId = id; x.DepositoPropioId = d.Id; x.DepositoPropio = d;
        }
        if (x.UsaCuentasCaja && r.UsaCuentasCaja == false)
        {
            var saldos = await CuentasCajaService.Saldos(db, id, ct);
            var adicionales = await db.CuentasCaja.IgnoreQueryFilters().Where(c => c.SucursalId == id && !c.EsPredeterminada)
                .Select(c => c.Id).ToListAsync(ct);
            if (adicionales.Any(c => saldos.GetValueOrDefault(c).Saldo != 0))
                return Results.Conflict(new { message = "Hay cajas adicionales con saldo. Transferilo a las cajas de efectivo antes de dejar de usar varias cajas." });
        }
        Apply(x, r);
        await SeguimientoEndpoints.PrepararActivacion(db, x, ct);
        // Un solo SaveChanges: la sucursal, la fecha de inicio y los estados iniciales se guardan juntos (o nada).
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { return Results.Conflict(new { message = "Ya existe una sucursal con ese CUIT, punto de venta o nombre." }); }
        var usuariosAsignados = await db.Usuarios.CountAsync(u => u.SucursalId == id, ct);
        var logoActualizado = await db.SucursalesLogos.Where(l => l.SucursalId == id).Select(l => (DateTimeOffset?)l.UpdatedAt).SingleOrDefaultAsync(ct);
        return Results.Ok(SucursalDto(x, usuariosAsignados, logoActualizado.HasValue, logoActualizado));
    }
    private static async Task<IResult> SetSucursalEstado(Guid id, EstadoMaestroRequest r, AppDbContext db, CancellationToken ct)
    {
        var x = await db.Sucursales.Include(s => s.DepositoPropio).SingleOrDefaultAsync(s => s.Id == id, ct); if (x is null) return Results.NotFound();
        if (id == HistoricalSucursalId) return Results.Conflict(new { message = "La sucursal histórica no puede modificarse." });
        if (r.Activo && !x.DepositoPropio.Activo) return Results.Conflict(new { message = "No se puede activar una sucursal cuyo depósito está inactivo." });
        x.Activo = r.Activo; await db.SaveChangesAsync(ct);
        var usuariosAsignados = await db.Usuarios.CountAsync(u => u.SucursalId == id, ct);
        var logoActualizado = await db.SucursalesLogos.Where(l => l.SucursalId == id).Select(l => (DateTimeOffset?)l.UpdatedAt).SingleOrDefaultAsync(ct);
        return Results.Ok(SucursalDto(x, usuariosAsignados, logoActualizado.HasValue, logoActualizado));
    }
    private static async Task<IResult> PutLogo(Guid id, HttpRequest request, AppDbContext db, CancellationToken ct)
    {
        if (!await db.Sucursales.AnyAsync(x => x.Id == id, ct)) return Results.NotFound();
        if (!request.HasFormContentType)
            return Results.BadRequest(new { message = "Enviá el logo como multipart/form-data." });
        var form = await request.ReadFormAsync(ct);
        var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
        if (file is null) return Results.BadRequest(new { message = "Seleccioná un logo PNG o JPEG." });
        if (file.Length > SucursalLogoValidator.MaxBytes)
            return Results.BadRequest(new { message = "El logo no puede superar 1 MB." });
        await using var stream = file.OpenReadStream();
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, ct);
        var bytes = memory.ToArray();
        var error = SucursalLogoValidator.Validate(bytes, out var contentType, out _, out _);
        if (error is not null) return Results.BadRequest(new { message = error });
        var logo = await db.SucursalesLogos.SingleOrDefaultAsync(x => x.SucursalId == id, ct);
        if (logo is null)
        {
            logo = new SucursalLogo { SucursalId = id };
            db.SucursalesLogos.Add(logo);
        }
        logo.Contenido = bytes;
        logo.ContentType = contentType!;
        logo.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return Results.Ok(new { tieneLogo = true, logoActualizado = logo.UpdatedAt });
    }

    private static async Task<IResult> DeleteLogo(Guid id, AppDbContext db, CancellationToken ct)
    {
        if (!await db.Sucursales.AnyAsync(x => x.Id == id, ct)) return Results.NotFound();
        var logo = await db.SucursalesLogos.SingleOrDefaultAsync(x => x.SucursalId == id, ct);
        if (logo is null) return Results.NoContent();
        db.Remove(logo);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> GetLogo(Guid id, ClaimsPrincipal user, AppDbContext db, HttpContext http, CancellationToken ct)
    {
        if (!user.IsInRole("Administrador") && user.SucursalId() != id) return Results.NotFound();
        var logo = await db.SucursalesLogos.AsNoTracking().SingleOrDefaultAsync(x => x.SucursalId == id, ct);
        if (logo is null) return Results.NotFound();
        var etag = $"\"{logo.UpdatedAt.UtcTicks:x}\"";
        http.Response.Headers.ETag = etag;
        http.Response.Headers.CacheControl = "private";
        if (http.Request.Headers.IfNoneMatch.Any(x => x == etag || x == "*"))
            return Results.StatusCode(StatusCodes.Status304NotModified);
        return Results.File(logo.Contenido, logo.ContentType);
    }

    private static async Task<IResult> DeleteSucursal(Guid id, AppDbContext db, CancellationToken ct)
    {
        var x = await db.Sucursales.Include(s => s.Depositos).SingleOrDefaultAsync(s => s.Id == id, ct); if (x is null) return Results.NotFound();
        if (id == HistoricalSucursalId) return Results.Conflict(new { message = "La sucursal histórica no puede eliminarse." });
        var depositIds = x.Depositos.Select(d => d.Id).ToList();
        var hasData = await db.Usuarios.AnyAsync(u => u.SucursalId == id, ct)
            || await db.MovimientosStock.AnyAsync(m => depositIds.Contains(m.DepositoId), ct)
            || await db.TiposCesped.AnyAsync(p => depositIds.Contains(p.DepositoId), ct)
            || await db.TiposCespedDepositos.AnyAsync(p => depositIds.Contains(p.DepositoId), ct)
            || await db.Clientes.IgnoreQueryFilters().AnyAsync(v => v.SucursalId == id, ct)
            || await db.Ventas.IgnoreQueryFilters().AnyAsync(v => v.SucursalId == id, ct)
            || await db.Cuotas.IgnoreQueryFilters().AnyAsync(v => v.SucursalId == id, ct)
            || await db.MovimientosCaja.IgnoreQueryFilters().AnyAsync(v => v.SucursalId == id, ct)
            || await db.Presupuestos.IgnoreQueryFilters().AnyAsync(v => v.SucursalId == id, ct)
            || await db.Gastos.IgnoreQueryFilters().AnyAsync(v => v.SucursalId == id, ct)
            || await db.RegistrosAuditoria.AnyAsync(v => v.SucursalId == id, ct);
        if (hasData) return Results.Conflict(new { message = "La sucursal tiene datos asociados. Podés desactivarla en lugar de eliminarla." });
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            foreach (var d in x.Depositos) d.SucursalId = null;
            await db.SaveChangesAsync(ct);
            db.Remove(x);
            await db.SaveChangesAsync(ct);
            db.Depositos.RemoveRange(x.Depositos);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        });
    }
}
