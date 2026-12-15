using Api.Shared.Common;
using Api.Shared.Database;
using Api.Features.Auth;
using Microsoft.EntityFrameworkCore;
using System.Data;
using System.Security.Claims;

namespace Api.Features.Caja;

// SucursalId se conserva por compatibilidad con clientes anteriores, pero se ignora:
// todo movimiento se registra en la sucursal activa del usuario.
// Monto se interpreta en la moneda de la caja (o en Moneda, si no se elige caja). El equivalente USD se calcula en el servidor.
public record MovimientoRequest(TipoMovimiento Tipo, decimal Monto, string? Concepto, Guid? SucursalId = null,
    MonedaCaja? Moneda = null, decimal? Cotizacion = null, Guid? CuentaCajaId = null);
public record ActualizarObservacionRequest(string? Observacion);
/// <summary>Importe en la moneda de la caja de origen.</summary>
public record TransferenciaRequest(Guid OrigenId, Guid DestinoId, decimal Importe, decimal? Cotizacion, string? Observacion);
public record CuentaCajaRequest(string? Nombre, MonedaCaja? Moneda = null, TipoCuentaCaja? Tipo = null);
public record EstadoCuentaCajaRequest(bool Activa);

public static class CajaEndpoints
{
    internal static string? ValidateWithdrawal(TipoMovimiento tipo, decimal monto, decimal saldo, MonedaCaja moneda = MonedaCaja.USD) =>
        tipo == TipoMovimiento.Retiro && monto > saldo
            ? moneda == MonedaCaja.ARS
                ? FormatoArgentina.Texto($"El retiro supera los pesos disponibles en caja ({saldo:N2}).")
                : FormatoArgentina.Texto($"El retiro supera los dólares disponibles en caja ({saldo:N2}).")
            : null;

    internal static string RetiroSuperaSaldo(string caja, decimal saldo) =>
        FormatoArgentina.Texto($"El retiro supera el saldo disponible en {caja} ({saldo:N2}).");

    public static void MapCajaEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/caja").WithTags("Caja");
        group.MapGet("/", Get).RequirePermiso("caja", "ver");
        group.MapPost("/movimientos", RegistrarMovimiento).RequirePermiso("caja", "crear");
        group.MapPut("/movimientos/{id:guid}/observacion", ActualizarObservacion).RequirePermiso("caja", "editar");
        group.MapPost("/transferencias", Transferir).RequirePermiso("caja", "transferir");
        // Cajas activas para elegir al cobrar (ventas, cuotas): cualquier usuario con sucursal activa.
        group.MapGet("/cuentas/disponibles", Disponibles).RequireAuthorization();
        group.MapGet("/cuentas", ListCuentas).RequireAuthorization("Administrador");
        group.MapPost("/cuentas", CrearCuenta).RequireAuthorization("Administrador");
        group.MapPut("/cuentas/{id:guid}", ActualizarCuenta).RequireAuthorization("Administrador");
        group.MapPatch("/cuentas/{id:guid}/estado", EstadoCuenta).RequireAuthorization("Administrador");
    }

    internal static IQueryable<MovimientoCaja> VisibleQuery(IQueryable<MovimientoCaja> query, ClaimsPrincipal user,
        Guid? sucursalId = null) => query.WhereVisibleParaUsuario(user, sucursalId);

    private static async Task<IResult> Get(Guid? cuentaId, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var activeSucursalId = user.SucursalId();
        var query = VisibleQuery(db.MovimientosCaja, user);
        var esAdmin = user.IsInRole("Administrador");
        var cuentas = new List<object>();
        decimal? saldoCajas = null;
        if (activeSucursalId.HasValue)
        {
            await CuentasCajaService.EnsureDefaults(db, activeSucursalId.Value, ct);
            var saldos = await CuentasCajaService.Saldos(db, activeSucursalId.Value, ct);
            var rows = await db.CuentasCaja.AsNoTracking().Where(x => x.SucursalId == activeSucursalId.Value)
                .OrderBy(x => x.Orden).ThenBy(x => x.Nombre).ToListAsync(ct);
            foreach (var x in rows)
            {
                var (saldo, saldoUsd) = saldos.GetValueOrDefault(x.Id);
                if (!x.Activa && saldo == 0 && !esAdmin) continue;
                cuentas.Add(new { x.Id, x.Nombre, x.Moneda, x.Tipo, x.Activa, x.EsPredeterminada, saldo, saldoUsdEquivalente = saldoUsd });
            }
            // Con varias cajas el total es la suma de las cajas (todas, también las inactivas con movimientos):
            // dólares por su importe y pesos a costo promedio. Sin varias cajas (Buenos Aires) queda como siempre.
            if (await CuentasCajaService.UsaCuentasCaja(db, activeSucursalId.Value, ct))
                saldoCajas = rows.Sum(x => saldos.GetValueOrDefault(x.Id).SaldoUsd);
        }
        var movimientos = VisibleQuery(db.MovimientosCaja.AsNoTracking(), user);
        if (cuentaId.HasValue) movimientos = movimientos.Where(x => x.CuentaCajaId == cuentaId.Value);
        return Results.Ok(new
        {
            saldo = saldoCajas ?? await query.SumAsync(x => x.Tipo == TipoMovimiento.Ingreso ? x.Monto : -x.Monto, ct),
            saldoUsd = await query.Where(x => x.MonedaCobro == MonedaCaja.USD)
                .SumAsync(x => x.Tipo == TipoMovimiento.Ingreso ? x.ImporteMonedaCobro : -x.ImporteMonedaCobro, ct),
            saldoArs = await query.Where(x => x.MonedaCobro == MonedaCaja.ARS)
                .SumAsync(x => x.Tipo == TipoMovimiento.Ingreso ? x.ImporteMonedaCobro : -x.ImporteMonedaCobro, ct),
            cuentas,
            movimientos = await movimientos.OrderByDescending(x => x.Fecha).Take(100)
                .Select(x => new
                {
                    x.Id, x.SucursalId, x.Tipo, x.Fecha, x.Monto, x.NumeroRecibo, x.MonedaCobro, x.ImporteMonedaCobro,
                    x.CotizacionAplicada, x.Concepto, x.Usuario, x.VentaId, x.CuotaId, x.CobroVentaId, x.CreatedAt, x.UpdatedAt,
                    x.CuentaCajaId, cuentaNombre = x.CuentaCaja!.Nombre, x.TransferenciaCajaId,
                    esTransferencia = x.TransferenciaCajaId != null
                }).ToListAsync(ct),
            sucursales = esAdmin && activeSucursalId.HasValue
                ? await db.Sucursales.AsNoTracking()
                    .Where(x => x.Id == activeSucursalId.Value && x.Activo)
                    .Select(x => new { x.Id, x.Nombre }).ToListAsync(ct)
                : []
        });
    }

    private static async Task<IResult> RegistrarMovimiento(MovimientoRequest request, ClaimsPrincipal currentUser, AppDbContext db, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var concepto = request.Concepto?.Trim();
        if (request.Monto <= 0) errors["monto"] = ["El monto debe ser mayor que cero."];
        if (string.IsNullOrWhiteSpace(concepto)) errors["concepto"] = ["La observación es obligatoria."];
        if (concepto?.Length > 500) errors["concepto"] = ["La observación no puede superar 500 caracteres."];
        var sucursalId = currentUser.SucursalId();
        if (!sucursalId.HasValue) errors["sucursalId"] = ["Elegí una sucursal activa antes de registrar un movimiento."];
        else if (!await db.Sucursales.AnyAsync(x => x.Id == sucursalId.Value && x.Activo, ct))
            errors["sucursalId"] = ["La sucursal seleccionada no existe o está inactiva."];
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        var resuelta = await CuentasCajaService.ResolverCaja(db, sucursalId!.Value, request.CuentaCajaId, request.Moneda, ct);
        if (resuelta.Error is not null)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["cuentaCajaId"] = [resuelta.Error] });
        var cuenta = resuelta.Cuenta!;
        if (CuentasCajaService.MotivoBloqueoManual(currentUser, cuenta, request.Tipo) is { } bloqueo)
            return Results.Json(new { message = bloqueo }, statusCode: StatusCodes.Status403Forbidden);
        var moneda = cuenta.Moneda;
        var currencyError = MonedaCajaService.Validate(moneda, request.Cotizacion);
        if (currencyError is not null)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["cotizacion"] = [currencyError] });
        var cotizacion = moneda == MonedaCaja.ARS ? request.Cotizacion : null;
        var montoUsd = MonedaCajaService.MontoUsd(request.Monto, moneda, cotizacion);
        if (db.Entry(cuenta).State == EntityState.Added) await db.SaveChangesAsync(ct);
        var cuentaId = cuenta.Id; var cuentaNombre = cuenta.Nombre;
        var usaCuentas = await CuentasCajaService.UsaCuentasCaja(db, sucursalId.Value, ct);

        var executionStrategy = db.Database.CreateExecutionStrategy();
        var attempt = 0;
        return await executionStrategy.ExecuteAsync(async () =>
        {
            if (attempt++ > 0) db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            // Serializa movimientos de una misma sucursal para que retiros concurrentes no consuman el mismo saldo.
            await LockSucursal(db, sucursalId.Value, ct);
            if (request.Tipo == TipoMovimiento.Retiro)
            {
                var saldo = await CuentasCajaService.Saldo(db, cuentaId, ct);
                if (request.Monto > saldo)
                    // Sin varias cajas el mensaje sigue siendo el de siempre (dólares / pesos en caja).
                    return (IResult)Results.Conflict(new
                    {
                        message = usaCuentas ? RetiroSuperaSaldo(cuentaNombre, saldo) : ValidateWithdrawal(request.Tipo, request.Monto, saldo, moneda)
                    });
            }

            var movement = new MovimientoCaja
            {
                Tipo = request.Tipo, Monto = montoUsd, Concepto = concepto!,
                MonedaCobro = moneda, ImporteMonedaCobro = CuentasCajaService.Redondear(request.Monto),
                CotizacionAplicada = cotizacion, CuentaCajaId = cuentaId,
                Usuario = UserName(currentUser), Fecha = DateTimeOffset.UtcNow, SucursalId = sucursalId.Value
            };
            db.MovimientosCaja.Add(movement);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return (IResult)Results.Created($"/api/caja/movimientos/{movement.Id}", new
            {
                movement.Id, movement.SucursalId, movement.Tipo, movement.Fecha, movement.Monto, movement.NumeroRecibo,
                movement.MonedaCobro, movement.ImporteMonedaCobro, movement.CotizacionAplicada, movement.Concepto,
                movement.Usuario, movement.VentaId, movement.CuotaId, movement.CobroVentaId, movement.CreatedAt,
                movement.CuentaCajaId, cuentaNombre, movement.TransferenciaCajaId, esTransferencia = false
            });
        });
    }

    private static async Task<IResult> Transferir(TransferenciaRequest request, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var observacion = request.Observacion?.Trim();
        var observationError = ValidateObservation(observacion);
        if (observationError is not null) errors["observacion"] = [observationError];
        if (request.Importe <= 0) errors["importe"] = ["El importe debe ser mayor que cero."];
        if (request.OrigenId == request.DestinoId) errors["destinoId"] = ["Elegí cajas de origen y destino distintas."];
        var sucursalId = user.SucursalId();
        if (!sucursalId.HasValue) errors["sucursalId"] = ["Elegí una sucursal activa antes de transferir."];
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        var origenResuelto = await CuentasCajaService.ResolverCaja(db, sucursalId!.Value, request.OrigenId, null, ct);
        if (origenResuelto.Error is not null)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["origenId"] = [origenResuelto.Error] });
        var destinoResuelto = await CuentasCajaService.ResolverCaja(db, sucursalId.Value, request.DestinoId, null, ct);
        if (destinoResuelto.Error is not null)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["destinoId"] = [destinoResuelto.Error] });
        var origen = origenResuelto.Cuenta!; var destino = destinoResuelto.Cuenta!;
        // Las transferencias (también desde o hacia Banco) las hace cualquiera con caja/crear: no cambian el saldo total.
        // El equivalente USD es obligatorio y debe coincidir en las dos patas: con pesos de por medio hace falta cotización.
        var usaPesos = origen.Moneda == MonedaCaja.ARS || destino.Moneda == MonedaCaja.ARS;
        var currencyError = usaPesos ? MonedaCajaService.Validate(MonedaCaja.ARS, request.Cotizacion) : null;
        if (currencyError is not null)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["cotizacion"] = [currencyError] });
        var cotizacion = usaPesos ? request.Cotizacion : null;
        var importes = CuentasCajaService.CalcularTransferencia(origen.Moneda, destino.Moneda, request.Importe, cotizacion);
        if (importes.MontoUsd <= 0 || importes.ImporteDestino <= 0)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["importe"] = ["El importe es demasiado chico para transferir."] });

        var strategy = db.Database.CreateExecutionStrategy();
        var attempt = 0;
        var o = (origen.Id, origen.Nombre, origen.Moneda); var d = (destino.Id, destino.Nombre, destino.Moneda);
        return await strategy.ExecuteAsync(async () =>
        {
            if (attempt++ > 0) db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await LockSucursal(db, sucursalId.Value, ct);
            var saldo = await CuentasCajaService.Saldo(db, o.Id, ct);
            if (importes.ImporteOrigen > saldo)
                return (IResult)Results.Conflict(new { message = RetiroSuperaSaldo(o.Nombre, saldo) });
            var transferenciaId = Guid.NewGuid();
            var usuario = UserName(user); var fecha = DateTimeOffset.UtcNow;
            var salida = new MovimientoCaja
            {
                SucursalId = sucursalId.Value, CuentaCajaId = o.Id, TransferenciaCajaId = transferenciaId,
                Tipo = TipoMovimiento.Retiro, Fecha = fecha, Monto = importes.MontoUsd,
                MonedaCobro = o.Moneda, ImporteMonedaCobro = importes.ImporteOrigen,
                CotizacionAplicada = o.Moneda == MonedaCaja.ARS ? cotizacion : null,
                Concepto = Concepto($"Transferencia a {d.Nombre}: ", observacion!), Usuario = usuario
            };
            var entrada = new MovimientoCaja
            {
                SucursalId = sucursalId.Value, CuentaCajaId = d.Id, TransferenciaCajaId = transferenciaId,
                Tipo = TipoMovimiento.Ingreso, Fecha = fecha, Monto = importes.MontoUsd,
                MonedaCobro = d.Moneda, ImporteMonedaCobro = importes.ImporteDestino,
                CotizacionAplicada = d.Moneda == MonedaCaja.ARS ? cotizacion : null,
                Concepto = Concepto($"Transferencia desde {o.Nombre}: ", observacion!), Usuario = usuario
            };
            db.MovimientosCaja.AddRange(salida, entrada);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return (IResult)Results.Created($"/api/caja/transferencias/{transferenciaId}", new
            {
                id = transferenciaId, montoUsd = importes.MontoUsd,
                origen = new { o.Id, o.Nombre, moneda = o.Moneda, importe = importes.ImporteOrigen },
                destino = new { d.Id, d.Nombre, moneda = d.Moneda, importe = importes.ImporteDestino }
            });
        });
    }

    /// <summary>El concepto queda dentro de los 500 caracteres de la columna aunque la observación ya use todo el límite.</summary>
    private static string Concepto(string prefijo, string observacion)
    {
        var texto = prefijo + observacion;
        return texto.Length <= 500 ? texto : texto[..500];
    }

    private static async Task<IResult> ActualizarObservacion(Guid id, ActualizarObservacionRequest request,
        ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var observacion = request.Observacion?.Trim();
        var errors = ValidateObservation(observacion);
        if (errors is not null)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["observacion"] = [errors] });

        var movement = await VisibleQuery(db.MovimientosCaja, user).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (movement is null) return Results.NotFound();
        // En una transferencia cada pata conserva su observación: se edita solo la pata elegida (sin tocar importes).
        movement.Concepto = observacion!;
        await db.SaveChangesAsync(ct);
        return Results.Ok(new { movement.Id, observacion = movement.Concepto });
    }

    internal static string? ValidateObservation(string? observacion)
    {
        if (string.IsNullOrWhiteSpace(observacion)) return "La observación es obligatoria.";
        return observacion.Length > 500 ? "La observación no puede superar 500 caracteres." : null;
    }

    // ── Cajas de la sucursal ────────────────────────────────────────────────────

    private static object CuentaDto(CuentaCaja x, decimal saldo = 0, bool tieneMovimientos = false) => new
    {
        x.Id, x.Nombre, x.Moneda, x.Tipo, x.Activa, x.EsPredeterminada, x.Orden, saldo, tieneMovimientos
    };

    private static async Task<IResult> Disponibles(ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var sucursalId = user.SucursalId();
        if (!sucursalId.HasValue) return Results.Ok(new { usaCuentasCaja = false, cuentas = Array.Empty<object>() });
        await CuentasCajaService.EnsureDefaults(db, sucursalId.Value, ct);
        var usa = await CuentasCajaService.UsaCuentasCaja(db, sucursalId.Value, ct);
        var cuentas = await db.CuentasCaja.AsNoTracking()
            .Where(x => x.SucursalId == sucursalId.Value && x.Activa && (usa || x.EsPredeterminada))
            .OrderBy(x => x.Orden).ThenBy(x => x.Nombre)
            .Select(x => new { x.Id, x.Nombre, x.Moneda, x.Tipo, x.EsPredeterminada }).ToListAsync(ct);
        return Results.Ok(new { usaCuentasCaja = usa, cuentas });
    }

    /// <summary>La administración de cajas requiere sucursal activa con varias cajas.</summary>
    private static async Task<(Guid? SucursalId, IResult? Error)> SucursalConCuentas(ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var sucursalId = user.SucursalId();
        if (!sucursalId.HasValue)
            return (null, Results.ValidationProblem(new Dictionary<string, string[]> { ["sucursal"] = ["Seleccioná una sucursal activa."] }));
        if (!await CuentasCajaService.UsaCuentasCaja(db, sucursalId.Value, ct))
            return (null, Results.Conflict(new { message = CuentasCajaService.SucursalSinCuentas }));
        return (sucursalId, null);
    }

    private static async Task<IResult> ListCuentas(ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var (sucursalId, error) = await SucursalConCuentas(user, db, ct); if (error is not null) return error;
        await CuentasCajaService.EnsureDefaults(db, sucursalId!.Value, ct);
        var saldos = await CuentasCajaService.Saldos(db, sucursalId.Value, ct);
        var rows = await db.CuentasCaja.AsNoTracking().Where(x => x.SucursalId == sucursalId.Value)
            .OrderBy(x => x.Orden).ThenBy(x => x.Nombre).ToListAsync(ct);
        return Results.Ok(rows.Select(x => CuentaDto(x, saldos.GetValueOrDefault(x.Id).Saldo, saldos.ContainsKey(x.Id))));
    }

    private static Dictionary<string, string[]>? ValidarNombre(string? nombre) =>
        string.IsNullOrWhiteSpace(nombre) ? new() { ["nombre"] = ["El nombre es obligatorio."] }
        : nombre.Trim().Length > 80 ? new() { ["nombre"] = ["El nombre no puede superar 80 caracteres."] } : null;

    private static async Task<IResult> CrearCuenta(CuentaCajaRequest request, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var (sucursalId, error) = await SucursalConCuentas(user, db, ct); if (error is not null) return error;
        var e = ValidarNombre(request.Nombre) ?? new Dictionary<string, string[]>();
        if (request.Moneda is null) e["moneda"] = ["Elegí la moneda de la caja."];
        if (request.Tipo is null) e["tipo"] = ["Elegí si la caja es de efectivo o de banco."];
        if (e.Count > 0) return Results.ValidationProblem(e);
        await CuentasCajaService.EnsureDefaults(db, sucursalId!.Value, ct);
        var nombre = request.Nombre!.Trim();
        if (await db.CuentasCaja.AnyAsync(x => x.SucursalId == sucursalId && x.Nombre == nombre, ct))
            return Results.Conflict(new { message = "Ya existe una caja con ese nombre." });
        var orden = (await db.CuentasCaja.Where(x => x.SucursalId == sucursalId).MaxAsync(x => (int?)x.Orden, ct) ?? 0) + 1;
        var cuenta = new CuentaCaja
        {
            SucursalId = sucursalId.Value, Nombre = nombre, Moneda = request.Moneda!.Value, Tipo = request.Tipo!.Value,
            Activa = true, EsPredeterminada = false, Orden = orden
        };
        db.CuentasCaja.Add(cuenta);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { return Results.Conflict(new { message = "Ya existe una caja con ese nombre." }); }
        return Results.Created($"/api/caja/cuentas/{cuenta.Id}", CuentaDto(cuenta));
    }

    private static async Task<IResult> ActualizarCuenta(Guid id, CuentaCajaRequest request, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var (sucursalId, error) = await SucursalConCuentas(user, db, ct); if (error is not null) return error;
        var e = ValidarNombre(request.Nombre); if (e is not null) return Results.ValidationProblem(e);
        var cuenta = await db.CuentasCaja.SingleOrDefaultAsync(x => x.Id == id && x.SucursalId == sucursalId, ct);
        if (cuenta is null) return Results.NotFound();
        var nombre = request.Nombre!.Trim();
        if (await db.CuentasCaja.AnyAsync(x => x.SucursalId == sucursalId && x.Id != id && x.Nombre == nombre, ct))
            return Results.Conflict(new { message = "Ya existe una caja con ese nombre." });
        var tieneMovimientos = await db.MovimientosCaja.IgnoreQueryFilters().AnyAsync(x => x.CuentaCajaId == id, ct);
        if (request.Moneda.HasValue && request.Moneda != cuenta.Moneda)
        {
            if (cuenta.EsPredeterminada) return Results.Conflict(new { message = "La moneda de una caja predeterminada no se puede cambiar." });
            if (tieneMovimientos) return Results.Conflict(new { message = "La caja ya tiene movimientos: no se puede cambiar su moneda." });
            cuenta.Moneda = request.Moneda.Value;
        }
        if (request.Tipo.HasValue && request.Tipo != cuenta.Tipo)
        {
            if (cuenta.EsPredeterminada) return Results.Conflict(new { message = "El tipo de una caja predeterminada no se puede cambiar." });
            if (tieneMovimientos) return Results.Conflict(new { message = "La caja ya tiene movimientos: no se puede cambiar su tipo." });
            cuenta.Tipo = request.Tipo.Value;
        }
        cuenta.Nombre = nombre;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { return Results.Conflict(new { message = "Ya existe una caja con ese nombre." }); }
        return Results.Ok(CuentaDto(cuenta, await CuentasCajaService.Saldo(db, id, ct), tieneMovimientos));
    }

    private static async Task<IResult> EstadoCuenta(Guid id, EstadoCuentaCajaRequest request, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var (sucursalId, error) = await SucursalConCuentas(user, db, ct); if (error is not null) return error;
        var cuenta = await db.CuentasCaja.SingleOrDefaultAsync(x => x.Id == id && x.SucursalId == sucursalId, ct);
        if (cuenta is null) return Results.NotFound();
        var saldo = await CuentasCajaService.Saldo(db, id, ct);
        if (!request.Activa)
        {
            if (cuenta.EsPredeterminada) return Results.Conflict(new { message = "Una caja predeterminada no se puede desactivar." });
            if (saldo != 0) return Results.Conflict(new { message = FormatoArgentina.Texto($"La caja tiene saldo ({saldo:N2}). Transferilo a otra caja antes de desactivarla.") });
        }
        cuenta.Activa = request.Activa;
        await db.SaveChangesAsync(ct);
        return Results.Ok(CuentaDto(cuenta, saldo, await db.MovimientosCaja.IgnoreQueryFilters().AnyAsync(x => x.CuentaCajaId == id, ct)));
    }

    private static Task LockSucursal(AppDbContext db, Guid sucursalId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Sucursales\" WHERE \"Id\" = {sucursalId} FOR UPDATE", ct);

    private static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirstValue("usuario") ?? "sistema";
}
