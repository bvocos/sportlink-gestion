using System.Security.Claims;
using Api.Features.Auth;
using Api.Shared.Common;
using Api.Shared.Database;
using Microsoft.EntityFrameworkCore;

namespace Api.Features.Presupuestos;

public record ContactoRequest(Guid EstadoId, string? Nota, DateOnly? ProximoContacto);
public record EstadoSeguimientoRequest(string Nombre, TipoEstadoSeguimiento? Tipo);
public record EstadoSeguimientoActivoRequest(bool Activo);
public record EstadosSeguimientoOrdenRequest(List<Guid> Ids);

/// <summary>
/// Seguimiento comercial de presupuestos (recontactos a los 7 y 20 días). Se habilita por sucursal
/// (Sucursal.UsaSeguimientoPresupuestos). El recontacto en sí se hace fuera del sistema; acá solo se ve
/// a quién contactar y se registra el resultado.
/// </summary>
public static class SeguimientoEndpoints
{
    public const int MaxNota = 500;
    public const int MaxNombreEstado = 60;

    public static void MapSeguimientoPresupuestoEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/presupuestos").WithTags("Seguimiento de presupuestos");
        g.AddEndpointFilter(RequireSeguimientoActivo);
        g.MapGet("/seguimiento/resumen", Resumen).RequirePermiso("presupuestos", "seguimiento");
        g.MapGet("/seguimiento/recontactos", Recontactos).RequirePermiso("presupuestos", "seguimiento");
        g.MapGet("/{id:guid}/seguimiento", Historial).RequirePermiso("presupuestos", "seguimiento");
        g.MapPost("/{id:guid}/contactos", RegistrarContacto).RequirePermiso("presupuestos", "seguimiento");
        g.MapPost("/{id:guid}/contactos/confirmar-compra", ConfirmarCompra).RequirePermiso("presupuestos", "seguimiento");
        g.MapGet("/seguimiento/estados", ListEstados).RequirePermiso("presupuestos", "seguimiento");
        // Administrar los estados es solo del administrador (no es un permiso asignable).
        g.MapPost("/seguimiento/estados", CrearEstado).RequireAuthorization("Administrador");
        g.MapPut("/seguimiento/estados/orden", OrdenarEstados).RequireAuthorization("Administrador");
        g.MapPut("/seguimiento/estados/{estadoId:guid}", ActualizarEstado).RequireAuthorization("Administrador");
        g.MapPatch("/seguimiento/estados/{estadoId:guid}/activo", ActivarEstado).RequireAuthorization("Administrador");
        g.MapDelete("/seguimiento/estados/{estadoId:guid}", EliminarEstado).RequireAuthorization("Administrador");
    }

    private static async ValueTask<object?> RequireSeguimientoActivo(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var sucursalId = context.HttpContext.User.SucursalId();
        var db = context.HttpContext.RequestServices.GetRequiredService<AppDbContext>();
        if (!sucursalId.HasValue || !await SucursalConfigService.UsaSeguimientoPresupuestos(db, sucursalId.Value, context.HttpContext.RequestAborted))
            return Results.Conflict(new { message = SucursalConfigService.SeguimientoPresupuestosDeshabilitado });
        return await next(context);
    }

    // ── Datos ──────────────────────────────────────────────────────────────────

    private sealed record ContactoFila(Guid Id, Guid PresupuestoId, DateOnly Fecha, DateTimeOffset FechaHora, Guid EstadoId, string Estado,
        TipoEstadoSeguimiento Tipo, string? Nota, string Usuario, DateOnly? ProximoContacto);
    private sealed record PresupuestoSeguible(Guid Id, int Numero, DateOnly Fecha, Guid ClienteId);
    private sealed record VentaCliente(Guid Id, Guid ClienteId, DateOnly FechaVenta);

    internal static Task<DateOnly?> Desde(AppDbContext db, Guid sucursalId, CancellationToken ct) =>
        db.Sucursales.AsNoTracking().Where(x => x.Id == sucursalId).Select(x => x.SeguimientoPresupuestosDesde).SingleOrDefaultAsync(ct);

    /// <summary>Contactos de los presupuestos indicados (o de todos los seguibles), en orden cronológico. Una sola consulta.</summary>
    private static async Task<Dictionary<Guid, List<ContactoFila>>> Contactos(AppDbContext db, IQueryable<Presupuesto> presupuestos, CancellationToken ct) =>
        (await db.PresupuestoContactos.AsNoTracking()
            .Where(c => presupuestos.Select(p => p.Id).Contains(c.PresupuestoId))
            .OrderBy(c => c.FechaHora).ThenBy(c => c.CreatedAt)
            .Select(c => new ContactoFila(c.Id, c.PresupuestoId, c.Fecha, c.FechaHora, c.EstadoSeguimientoId, c.EstadoSeguimiento.Nombre,
                c.EstadoSeguimiento.Tipo, c.Nota, c.Usuario, c.ProximoContacto))
            .ToListAsync(ct))
        .GroupBy(c => c.PresupuestoId).ToDictionary(x => x.Key, x => x.ToList());

    private static IReadOnlyList<ContactoSeguimiento> ParaRegla(IEnumerable<ContactoFila>? contactos) =>
        contactos?.Select(c => new ContactoSeguimiento(c.Fecha, c.Tipo, c.ProximoContacto)).ToList() ?? [];

    private static IQueryable<Presupuesto> Seguibles(AppDbContext db, ClaimsPrincipal user, DateOnly desde) =>
        db.Presupuestos.AsNoTracking().WhereVisibleParaUsuario(user).Where(p => p.Fecha >= desde);

    /// <summary>Venta no cancelada del mismo cliente con fecha igual o posterior al presupuesto (la más cercana).</summary>
    private static VentaCliente? VentaSugerida(PresupuestoSeguible p, IEnumerable<VentaCliente> ventas) =>
        ventas.Where(v => v.ClienteId == p.ClienteId && v.FechaVenta >= p.Fecha).OrderBy(v => v.FechaVenta).FirstOrDefault();

    private static async Task<List<VentaCliente>> VentasDeClientes(AppDbContext db, ClaimsPrincipal user, IEnumerable<Guid> clienteIds, DateOnly desde, CancellationToken ct)
    {
        var ids = clienteIds.Distinct().ToArray();
        if (ids.Length == 0) return [];
        return await db.Ventas.AsNoTracking().WhereVisibleParaUsuario(user)
            .Where(v => ids.Contains(v.ClienteId) && v.Estado != EstadoVenta.Cancelada && v.FechaVenta >= desde)
            .Select(v => new VentaCliente(v.Id, v.ClienteId, v.FechaVenta)).ToListAsync(ct);
    }

    private static object? VentaSugeridaDto(PresupuestoSeguible p, List<ContactoFila>? contactos, IEnumerable<VentaCliente> ventas)
    {
        if (contactos?.LastOrDefault()?.Tipo == TipoEstadoSeguimiento.Ganado) return null;
        var venta = VentaSugerida(p, ventas);
        return venta is null ? null : new { venta.Id, fecha = venta.FechaVenta, nota = SeguimientoRules.NotaVenta(venta.FechaVenta) };
    }

    private static object? UltimoContactoDto(List<ContactoFila>? contactos) =>
        contactos?.LastOrDefault() is { } c ? new { estado = c.Estado, tipo = c.Tipo.ToString(), c.Fecha, c.Nota } : null;

    /// <summary>Evalúa todos los presupuestos seguibles de la sucursal (2 consultas: presupuestos y contactos).</summary>
    private static async Task<List<(PresupuestoSeguible Presupuesto, EvaluacionSeguimiento Evaluacion, List<ContactoFila>? Contactos)>> Pendientes(
        AppDbContext db, ClaimsPrincipal user, DateOnly desde, DateOnly hoy, CancellationToken ct)
    {
        var query = Seguibles(db, user, desde);
        var presupuestos = await query.Select(p => new PresupuestoSeguible(p.Id, p.Numero, p.Fecha, p.ClienteId)).ToListAsync(ct);
        var contactos = await Contactos(db, query, ct);
        return presupuestos
            .Select(p => (p, SeguimientoRules.Evaluar(p.Fecha, ParaRegla(contactos.GetValueOrDefault(p.Id)), hoy), contactos.GetValueOrDefault(p.Id)))
            .Where(x => x.Item2.Pendiente).ToList();
    }

    // ── Endpoints ──────────────────────────────────────────────────────────────

    private static async Task<IResult> Resumen(ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var desde = await Desde(db, user.SucursalId()!.Value, ct);
        if (!desde.HasValue) return Results.Ok(new { pendientes = 0, atrasados = 0 });
        var pendientes = await Pendientes(db, user, desde.Value, FechaArgentina.Hoy(), ct);
        return Results.Ok(new { pendientes = pendientes.Count, atrasados = pendientes.Count(x => x.Evaluacion.Atrasado) });
    }

    private static async Task<IResult> Recontactos(string? motivo, string? buscar, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var desde = await Desde(db, user.SucursalId()!.Value, ct);
        if (!desde.HasValue) return Results.Ok(new { items = Array.Empty<object>(), conteos = new { todos = 0, siete = 0, veinte = 0, reprogramados = 0 } });
        var hoy = FechaArgentina.Hoy();
        var pendientes = await Pendientes(db, user, desde.Value, hoy, ct);

        var ids = pendientes.Select(x => x.Presupuesto.Id).ToArray();
        var entidades = await db.Presupuestos.AsNoTracking().Include(p => p.Cliente).Include(p => p.Lineas)
            .Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
        var ventas = await VentasDeClientes(db, user, pendientes.Select(x => x.Presupuesto.ClienteId), desde.Value, ct);

        var texto = buscar?.Trim();
        var filas = pendientes.Where(x => entidades.ContainsKey(x.Presupuesto.Id)).Select(x =>
        {
            var p = entidades[x.Presupuesto.Id];
            var cliente = $"{p.Cliente.Nombre} {p.Cliente.Apellido}".Trim();
            return (x, p, cliente);
        }).ToList();
        var conteos = new
        {
            todos = filas.Count,
            siete = filas.Count(f => f.x.Evaluacion.Motivo == MotivoRecontacto.SieteDias),
            veinte = filas.Count(f => f.x.Evaluacion.Motivo == MotivoRecontacto.VeinteDias),
            reprogramados = filas.Count(f => f.x.Evaluacion.Motivo == MotivoRecontacto.Reprogramado)
        };
        if (!string.IsNullOrEmpty(texto))
        {
            var numero = new string(texto.Where(char.IsDigit).ToArray()).TrimStart('0');
            filas = filas.Where(f => f.cliente.Contains(texto, StringComparison.CurrentCultureIgnoreCase) ||
                (numero.Length > 0 && f.p.Numero.ToString().Contains(numero))).ToList();
        }
        if (!string.IsNullOrWhiteSpace(motivo))
            filas = filas.Where(f => SeguimientoRules.MotivoClave(f.x.Evaluacion.Motivo!.Value) == motivo.Trim().ToLowerInvariant()).ToList();

        var items = filas.OrderByDescending(f => f.x.Evaluacion.Atraso).ThenBy(f => f.p.Fecha).Select(f =>
        {
            var totales = PresupuestoCalculator.Calculate(f.p);
            return new
            {
                presupuesto = new { f.p.Id, f.p.Numero, f.p.Fecha, cliente = f.cliente, telefono = f.p.Cliente.Telefono, correo = f.p.Cliente.Correo,
                    totales.TotalContado, totales.TotalFinanciado },
                motivo = SeguimientoRules.MotivoClave(f.x.Evaluacion.Motivo!.Value),
                motivoTexto = SeguimientoRules.MotivoTexto(f.x.Evaluacion.Motivo!.Value),
                vencimiento = f.x.Evaluacion.Vencimiento,
                atraso = f.x.Evaluacion.Atraso,
                atrasado = f.x.Evaluacion.Atrasado,
                contactos = f.x.Contactos?.Count ?? 0,
                ultimoContacto = UltimoContactoDto(f.x.Contactos),
                ventaSugerida = VentaSugeridaDto(f.x.Presupuesto, f.x.Contactos, ventas)
            };
        }).ToList();
        return Results.Ok(new { items, conteos, diasParaAtrasado = SeguimientoRules.DiasParaAtrasado });
    }

    private static async Task<IResult> Historial(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var p = await db.Presupuestos.AsNoTracking().Include(x => x.Cliente).WhereVisibleParaUsuario(user).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (p is null) return Results.NotFound();
        var desde = await Desde(db, p.SucursalId, ct);
        var hoy = FechaArgentina.Hoy();
        var contactos = (await Contactos(db, db.Presupuestos.Where(x => x.Id == id), ct)).GetValueOrDefault(id);
        var seguible = SeguimientoRules.EsSeguible(p.Fecha, desde);
        var evaluacion = SeguimientoRules.Evaluar(p.Fecha, ParaRegla(contactos), hoy);
        var datos = new PresupuestoSeguible(p.Id, p.Numero, p.Fecha, p.ClienteId);
        var ventas = seguible ? await VentasDeClientes(db, user, [p.ClienteId], p.Fecha, ct) : [];
        var ultimo = contactos?.LastOrDefault();
        return Results.Ok(new
        {
            presupuesto = new { p.Id, p.Numero, p.Fecha, cliente = $"{p.Cliente.Nombre} {p.Cliente.Apellido}".Trim(), telefono = p.Cliente.Telefono, correo = p.Cliente.Correo },
            seguible,
            estadoActual = ultimo is null ? new { estado = "Sin contactar", tipo = (string?)null } : new { estado = ultimo.Estado, tipo = (string?)ultimo.Tipo.ToString() },
            pendiente = seguible && evaluacion.Pendiente,
            motivo = seguible && evaluacion.Motivo is { } m ? SeguimientoRules.MotivoClave(m) : null,
            ventaSugerida = seguible ? VentaSugeridaDto(datos, contactos, ventas) : null,
            contactos = (contactos ?? []).AsEnumerable().Reverse().Select(c => new
            {
                c.Id, c.Fecha, c.FechaHora, estadoId = c.EstadoId, estado = c.Estado, tipo = c.Tipo.ToString(), c.Nota, c.Usuario, c.ProximoContacto
            })
        });
    }

    private static string UsuarioActual(ClaimsPrincipal user) => user.Identity?.Name ?? user.FindFirstValue("usuario") ?? "sistema";

    private static async Task<(Presupuesto? Presupuesto, IResult? Error)> PresupuestoSeguibleParaContacto(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var p = await db.Presupuestos.WhereVisibleParaUsuario(user).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (p is null) return (null, Results.NotFound());
        if (!SeguimientoRules.EsSeguible(p.Fecha, await Desde(db, p.SucursalId, ct)))
            return (null, Results.Conflict(new { message = "Este presupuesto es anterior al inicio del seguimiento." }));
        return (p, null);
    }

    private static async Task<IResult> RegistrarContacto(Guid id, ContactoRequest r, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var (p, error) = await PresupuestoSeguibleParaContacto(id, user, db, ct);
        if (error is not null) return error;
        var errores = new Dictionary<string, string[]>();
        var estado = await db.EstadosSeguimiento.AsNoTracking().SingleOrDefaultAsync(x => x.Id == r.EstadoId && x.SucursalId == p!.SucursalId, ct);
        if (estado is null) errores["estadoId"] = ["Elegí un estado de seguimiento."];
        else if (!estado.Activo) errores["estadoId"] = ["Ese estado está desactivado. Elegí otro."];
        var nota = string.IsNullOrWhiteSpace(r.Nota) ? null : r.Nota.Trim();
        if (nota?.Length > MaxNota) errores["nota"] = [$"La nota admite hasta {MaxNota} caracteres."];
        var hoy = FechaArgentina.Hoy();
        if (r.ProximoContacto.HasValue && estado is not null)
        {
            if (estado.Tipo != TipoEstadoSeguimiento.Abierto) errores["proximoContacto"] = ["El próximo contacto solo se usa cuando el seguimiento sigue abierto."];
            else if (r.ProximoContacto.Value <= hoy) errores["proximoContacto"] = ["El próximo contacto tiene que ser a partir de mañana."];
            else if (r.ProximoContacto.Value > hoy.AddYears(1)) errores["proximoContacto"] = ["El próximo contacto puede ser como máximo dentro de un año."];
        }
        if (errores.Count > 0) return Results.ValidationProblem(errores);

        var contacto = Nuevo(p!.Id, estado!.Id, nota, r.ProximoContacto, user, hoy);
        db.PresupuestoContactos.Add(contacto);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/presupuestos/{id}/seguimiento", new { contacto.Id, cerrado = estado.Tipo != TipoEstadoSeguimiento.Abierto });
    }

    private static PresupuestoContacto Nuevo(Guid presupuestoId, Guid estadoId, string? nota, DateOnly? proximo, ClaimsPrincipal user, DateOnly hoy) => new()
    {
        PresupuestoId = presupuestoId, EstadoSeguimientoId = estadoId, Nota = nota, ProximoContacto = proximo,
        Fecha = hoy, FechaHora = DateTimeOffset.UtcNow, Usuario = UsuarioActual(user)
    };

    /// <summary>Confirmación de la sugerencia "Compró": registra un contacto Ganado con la nota de la venta. Nunca se hace solo.</summary>
    private static async Task<IResult> ConfirmarCompra(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var (p, error) = await PresupuestoSeguibleParaContacto(id, user, db, ct);
        if (error is not null) return error;
        var contactos = (await Contactos(db, db.Presupuestos.Where(x => x.Id == id), ct)).GetValueOrDefault(id);
        if (contactos?.LastOrDefault()?.Tipo == TipoEstadoSeguimiento.Ganado)
            return Results.Conflict(new { message = "El presupuesto ya está marcado como compra." });
        var venta = VentaSugerida(new PresupuestoSeguible(p!.Id, p.Numero, p.Fecha, p.ClienteId),
            await VentasDeClientes(db, user, [p.ClienteId], p.Fecha, ct));
        if (venta is null) return Results.Conflict(new { message = "El cliente no tiene una venta posterior al presupuesto." });
        var ganado = await db.EstadosSeguimiento.AsNoTracking()
            .Where(x => x.SucursalId == p.SucursalId && x.Activo && x.Tipo == TipoEstadoSeguimiento.Ganado)
            .OrderBy(x => x.Orden).ThenBy(x => x.Nombre).FirstOrDefaultAsync(ct);
        if (ganado is null) return Results.Conflict(new { message = "No hay un estado activo de tipo Ganado." });
        var contacto = Nuevo(p.Id, ganado.Id, SeguimientoRules.NotaVenta(venta.FechaVenta), null, user, FechaArgentina.Hoy());
        db.PresupuestoContactos.Add(contacto);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/presupuestos/{id}/seguimiento", new { contacto.Id, cerrado = true, estado = ganado.Nombre, contacto.Nota });
    }

    // ── Estados ────────────────────────────────────────────────────────────────

    private static object EstadoDto(EstadoSeguimiento x, bool usado) => new { x.Id, x.Nombre, tipo = x.Tipo.ToString(), x.Orden, x.Activo, x.EsDelSistema, usado };

    private static async Task<IResult> ListEstados(bool? incluirInactivos, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var sucursalId = user.SucursalId()!.Value;
        var estados = await db.EstadosSeguimiento.AsNoTracking().Where(x => x.SucursalId == sucursalId && (incluirInactivos == true || x.Activo))
            .OrderByDescending(x => x.Activo).ThenBy(x => x.Orden).ThenBy(x => x.Nombre)
            .Select(x => new { Estado = x, Usado = db.PresupuestoContactos.Any(c => c.EstadoSeguimientoId == x.Id) })
            .ToListAsync(ct);
        return Results.Ok(estados.Select(x => EstadoDto(x.Estado, x.Usado)));
    }

    private static Dictionary<string, string[]>? ValidarNombre(string? nombre)
    {
        if (string.IsNullOrWhiteSpace(nombre)) return new() { ["nombre"] = ["El nombre es obligatorio."] };
        if (nombre.Trim().Length > MaxNombreEstado) return new() { ["nombre"] = [$"El nombre admite hasta {MaxNombreEstado} caracteres."] };
        return null;
    }

    private static Task<bool> NombreRepetido(AppDbContext db, Guid sucursalId, string nombre, Guid? excepto, CancellationToken ct) =>
        db.EstadosSeguimiento.AnyAsync(x => x.SucursalId == sucursalId && x.Id != excepto && x.Nombre.ToLower() == nombre.ToLower(), ct);

    private const string NombreRepetidoMensaje = "Ya existe un estado con ese nombre.";

    /// <summary>Tiene que quedar al menos un estado activo de tipo Ganado y uno de tipo Perdido.</summary>
    private static async Task<IResult?> ValidarQuedaActivo(AppDbContext db, EstadoSeguimiento estado, CancellationToken ct)
    {
        if (!estado.Activo || estado.Tipo == TipoEstadoSeguimiento.Abierto) return null;
        var otros = await db.EstadosSeguimiento.AnyAsync(x => x.SucursalId == estado.SucursalId && x.Id != estado.Id && x.Activo && x.Tipo == estado.Tipo, ct);
        return otros ? null : Results.Conflict(new { message = $"Tiene que quedar al menos un estado activo de tipo {estado.Tipo}." });
    }

    private static async Task<IResult> CrearEstado(EstadoSeguimientoRequest r, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var sucursalId = user.SucursalId()!.Value;
        var errores = ValidarNombre(r.Nombre) ?? new();
        if (!r.Tipo.HasValue) errores["tipo"] = ["Elegí el tipo del estado."];
        if (errores.Count > 0) return Results.ValidationProblem(errores);
        var nombre = r.Nombre.Trim();
        if (await NombreRepetido(db, sucursalId, nombre, null, ct)) return Results.Conflict(new { message = NombreRepetidoMensaje });
        var orden = (await db.EstadosSeguimiento.Where(x => x.SucursalId == sucursalId).MaxAsync(x => (int?)x.Orden, ct) ?? 0) + 1;
        var estado = new EstadoSeguimiento { SucursalId = sucursalId, Nombre = nombre, Tipo = r.Tipo!.Value, Orden = orden, Activo = true };
        db.EstadosSeguimiento.Add(estado);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { return Results.Conflict(new { message = NombreRepetidoMensaje }); }
        return Results.Created($"/api/presupuestos/seguimiento/estados/{estado.Id}", EstadoDto(estado, false));
    }

    private static async Task<IResult> ActualizarEstado(Guid estadoId, EstadoSeguimientoRequest r, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var estado = await db.EstadosSeguimiento.SingleOrDefaultAsync(x => x.Id == estadoId && x.SucursalId == user.SucursalId(), ct);
        if (estado is null) return Results.NotFound();
        if (ValidarNombre(r.Nombre) is { } errores) return Results.ValidationProblem(errores);
        var nombre = r.Nombre.Trim();
        if (await NombreRepetido(db, estado.SucursalId, nombre, estado.Id, ct)) return Results.Conflict(new { message = NombreRepetidoMensaje });
        if (r.Tipo.HasValue && r.Tipo.Value != estado.Tipo)
        {
            if (estado.EsDelSistema) return Results.Conflict(new { message = "No se puede cambiar el tipo de un estado del sistema." });
            if (await ValidarQuedaActivo(db, estado, ct) is { } conflicto) return conflicto;
            estado.Tipo = r.Tipo.Value;
        }
        estado.Nombre = nombre;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { return Results.Conflict(new { message = NombreRepetidoMensaje }); }
        return Results.Ok(EstadoDto(estado, await db.PresupuestoContactos.AnyAsync(c => c.EstadoSeguimientoId == estado.Id, ct)));
    }

    private static async Task<IResult> ActivarEstado(Guid estadoId, EstadoSeguimientoActivoRequest r, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var estado = await db.EstadosSeguimiento.SingleOrDefaultAsync(x => x.Id == estadoId && x.SucursalId == user.SucursalId(), ct);
        if (estado is null) return Results.NotFound();
        if (!r.Activo && await ValidarQuedaActivo(db, estado, ct) is { } conflicto) return conflicto;
        estado.Activo = r.Activo;
        await db.SaveChangesAsync(ct);
        return Results.Ok(EstadoDto(estado, await db.PresupuestoContactos.AnyAsync(c => c.EstadoSeguimientoId == estado.Id, ct)));
    }

    private static async Task<IResult> OrdenarEstados(EstadosSeguimientoOrdenRequest r, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var sucursalId = user.SucursalId()!.Value;
        var estados = await db.EstadosSeguimiento.Where(x => x.SucursalId == sucursalId).ToListAsync(ct);
        var ids = r.Ids ?? [];
        if (ids.Distinct().Count() != ids.Count || ids.Any(id => estados.All(e => e.Id != id)))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["ids"] = ["La lista de estados no es válida."] });
        // Los que no vienen en la lista quedan al final, en su orden actual.
        var ordenados = ids.Select(id => estados.Single(e => e.Id == id))
            .Concat(estados.Where(e => !ids.Contains(e.Id)).OrderBy(e => e.Orden)).ToList();
        for (var i = 0; i < ordenados.Count; i++) ordenados[i].Orden = i + 1;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> EliminarEstado(Guid estadoId, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var estado = await db.EstadosSeguimiento.SingleOrDefaultAsync(x => x.Id == estadoId && x.SucursalId == user.SucursalId(), ct);
        if (estado is null) return Results.NotFound();
        if (estado.EsDelSistema) return Results.Conflict(new { message = "Los estados del sistema no se eliminan: podés renombrarlos o desactivarlos." });
        if (await db.PresupuestoContactos.AnyAsync(c => c.EstadoSeguimientoId == estado.Id, ct))
            return Results.Conflict(new { message = "Este estado ya se usó en contactos: podés desactivarlo, pero no eliminarlo." });
        if (await ValidarQuedaActivo(db, estado, ct) is { } conflicto) return conflicto;
        db.EstadosSeguimiento.Remove(estado);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    // ── Listado de presupuestos y activación ──────────────────────────────────

    /// <summary>
    /// Bloque "seguimiento" por presupuesto para el listado (una sola consulta de contactos).
    /// null para los presupuestos anteriores al inicio del seguimiento.
    /// </summary>
    internal static async Task<Dictionary<Guid, object?>> BloquesListado(AppDbContext db, IReadOnlyCollection<Presupuesto> presupuestos,
        DateOnly? desde, CancellationToken ct)
    {
        var hoy = FechaArgentina.Hoy();
        var ids = presupuestos.Where(p => SeguimientoRules.EsSeguible(p.Fecha, desde)).Select(p => p.Id).ToArray();
        var contactos = ids.Length == 0 ? [] : await Contactos(db, db.Presupuestos.Where(p => ids.Contains(p.Id)), ct);
        return presupuestos.ToDictionary(p => p.Id, p =>
        {
            if (!SeguimientoRules.EsSeguible(p.Fecha, desde)) return (object?)null;
            var lista = contactos.GetValueOrDefault(p.Id);
            var ultimo = lista?.LastOrDefault();
            var evaluacion = SeguimientoRules.Evaluar(p.Fecha, ParaRegla(lista), hoy);
            return new
            {
                estado = ultimo?.Estado ?? "Sin contactar",
                tipo = ultimo?.Tipo.ToString(),
                ultimoContactoFecha = ultimo?.Fecha,
                contactos = lista?.Count ?? 0,
                pendienteMotivo = evaluacion.Motivo is { } m ? SeguimientoRules.MotivoClave(m) : null,
                atrasado = evaluacion.Atrasado
            };
        });
    }

    /// <summary>
    /// Al activar el seguimiento: fija la fecha de inicio (hoy − 30) si no tenía y crea los estados iniciales si la
    /// sucursal no tiene ninguno. Idempotente; no guarda (lo hace quien llama, en la misma transacción).
    /// </summary>
    internal static async Task PrepararActivacion(AppDbContext db, Sucursal sucursal, CancellationToken ct)
    {
        if (!sucursal.UsaSeguimientoPresupuestos) return;
        sucursal.SeguimientoPresupuestosDesde ??= FechaArgentina.Hoy().AddDays(-SeguimientoRules.DiasIncluidosAlActivar);
        var tieneEstados = db.EstadosSeguimiento.Local.Any(x => x.SucursalId == sucursal.Id) ||
            await db.EstadosSeguimiento.IgnoreQueryFilters().AnyAsync(x => x.SucursalId == sucursal.Id, ct);
        if (tieneEstados) return;
        var orden = 1;
        foreach (var (nombre, tipo) in SeguimientoRules.EstadosIniciales)
            db.EstadosSeguimiento.Add(new EstadoSeguimiento { SucursalId = sucursal.Id, Nombre = nombre, Tipo = tipo, Orden = orden++, Activo = true, EsDelSistema = true });
    }
}
