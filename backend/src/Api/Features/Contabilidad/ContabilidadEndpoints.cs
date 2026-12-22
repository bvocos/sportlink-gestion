using System.Globalization;
using System.Security.Claims;
using System.Text;
using Api.Features.Auth;
using Api.Features.Contabilidad.Importador;
using Api.Shared.Common;
using Api.Shared.Database;
using Microsoft.EntityFrameworkCore;

namespace Api.Features.Contabilidad;

/// <summary>Rubro y Moneda llegan como texto para responder 400 con el campo exacto si el valor no existe.</summary>
public record PartidaRequest(string? Rubro, DateOnly? Fecha, string? Concepto, string? Detalle, string? Nota,
    string? Moneda, decimal Importe, decimal? Cotizacion,
    Guid? VentaId = null, Guid? CuotaId = null, Guid? ImportacionId = null, Guid? ClienteId = null,
    decimal? ImporteVenta = null, decimal? Comision = null)
{
    public RubroPartida? RubroValor => Enum.TryParse<RubroPartida>(Rubro, true, out var r) && Enum.IsDefined(r) && !int.TryParse(Rubro, out _) ? r : null;
    public MonedaCaja? MonedaValor => ContabilidadEndpoints.MonedaDe(Moneda);
}
/// <param name="PermitirDiferencia">Conciliar aunque el importe del movimiento no coincida: la diferencia queda en la nota y en la auditoría.</param>
public record ConciliarRequest(Guid MovimientoCajaId, bool PermitirDiferencia = false);
/// <summary>Cambio de moneda (F-22): lo que sale en una moneda y lo que entra en la otra, el mismo día.</summary>
public record CambioMonedaRequest(DateOnly? Fecha, string? Concepto, string? Nota, string? MonedaSale, decimal ImporteSale, string? MonedaEntra, decimal ImporteEntra);
public record UnirCambioRequest(IReadOnlyList<Guid>? PartidaIds);
public record ContabilidadConfigRequest(decimal? MinimoCajaArs, decimal? MinimoCajaUsd);

/// <summary>
/// Contabilidad, Fase 1: partidas previstas, flujo diario por moneda, catálogo de fórmulas y conciliación con Caja.
/// Se habilita por sucursal (Sucursal.UsaContabilidad); apagado, todo responde 404.
/// No cambia nada de Caja, Ventas, Cuotas, Gastos ni Rentabilidad: solo los lee.
/// </summary>
public static class ContabilidadEndpoints
{
    public const int MaxDiasRango = 400;
    public const string NoSeEditaRealizada = "La partida ya está conciliada con Caja: no se puede cambiar su importe ni su moneda. Desconciliala primero.";
    public const string NoSeEliminaRealizada = "Una partida realizada no se puede eliminar. Anulala (eso la desvincula de Caja) o desconciliala primero.";
    public const string NoSeEditaAnulada = "La partida está anulada.";

    public static void MapContabilidadEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/contabilidad").WithTags("Contabilidad");
        g.AddEndpointFilter(RequireContabilidadActiva);
        g.MapGet("/flujo", Flujo).RequirePermiso("contabilidad", "ver");
        g.MapGet("/flujo/detalle", Detalle).RequirePermiso("contabilidad", "ver");
        g.MapGet("/formulas", Formulas).RequirePermiso("contabilidad", "ver");
        g.MapGet("/conceptos", Conceptos).RequirePermiso("contabilidad", "ver");
        g.MapGet("/partidas", ListPartidas).RequirePermiso("contabilidad", "ver");
        g.MapGet("/partidas/export", Exportar).RequirePermiso("contabilidad", "exportar");
        g.MapGet("/partidas/{id:guid}", GetPartida).RequirePermiso("contabilidad", "ver");
        g.MapPost("/partidas", CrearPartida).RequirePermiso("contabilidad", "crear");
        g.MapPost("/partidas/cambio-moneda", CrearCambio).RequirePermiso("contabilidad", "crear");
        g.MapPost("/partidas/unir-cambio", UnirCambio).RequirePermiso("contabilidad", "editar");
        g.MapPut("/partidas/{id:guid}", EditarPartida).RequirePermiso("contabilidad", "editar");
        g.MapPost("/partidas/{id:guid}/anular", AnularPartida).RequirePermiso("contabilidad", "editar");
        g.MapDelete("/partidas/{id:guid}", EliminarPartida).RequirePermiso("contabilidad", "eliminar");
        g.MapGet("/partidas/{id:guid}/candidatos-caja", Candidatos).RequirePermiso("contabilidad", "conciliar");
        g.MapPost("/partidas/{id:guid}/conciliar", Conciliar).RequirePermiso("contabilidad", "conciliar");
        g.MapPost("/partidas/{id:guid}/desconciliar", Desconciliar).RequirePermiso("contabilidad", "conciliar");
        // Escribe en Caja: además de conciliar pide caja.crear (y caja.moverBanco en una caja de banco), en el handler.
        g.MapPost("/partidas/{id:guid}/registrar-caja", RegistrarEnCaja.Registrar).RequirePermiso("contabilidad", "conciliar");
        g.MapGet("/config", GetConfig).RequirePermiso("contabilidad", "ver");
        g.MapPut("/config", PutConfig).RequirePermiso("contabilidad", "configurar");
        g.MapImportadorPlanilla();
        g.MapMigracionGastos();
    }

    private static async ValueTask<object?> RequireContabilidadActiva(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var sucursalId = context.HttpContext.User.SucursalId();
        var db = context.HttpContext.RequestServices.GetRequiredService<AppDbContext>();
        if (!sucursalId.HasValue || !await SucursalConfigService.UsaContabilidad(db, sucursalId.Value, context.HttpContext.RequestAborted))
            return Results.NotFound(new { message = SucursalConfigService.ContabilidadDeshabilitada });
        return await next(context);
    }

    private static IResult Invalido(string campo, string mensaje) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [campo] = [mensaje] });

    public static MonedaCaja? MonedaDe(string? texto) =>
        Enum.TryParse<MonedaCaja>(texto, true, out var m) && Enum.IsDefined(m) && !int.TryParse(texto, out _) ? m : null;

    public const string NoSeCargaPataSuelta = "Un cambio de moneda se carga con \"Cambio de moneda\" (las dos patas juntas) o uniendo dos partidas existentes.";
    public const string NoSeEditaImporteCambio = "En una pata de cambio de moneda no se cambian el importe ni la moneda (definen la cotización del cambio). Anulá el cambio y cargalo de nuevo.";
    public const string NoSeCambiaRubroCambio = "Una partida no entra ni sale del rubro Cambio de moneda editándola: usá \"Cambio de moneda\" o \"Unir como cambio\".";

    /// <summary>Registro explícito en la auditoría para acciones que no son un simple cambio de campos.</summary>
    internal static void Auditar(AppDbContext db, ClaimsPrincipal user, string accion, string entidadId, object detalle)
    {
        db.RegistrosAuditoria.Add(new RegistroAuditoria
        {
            SucursalId = user.SucursalId(), FechaHora = DateTimeOffset.UtcNow,
            UsuarioId = Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null,
            Usuario = user.FindFirstValue("usuario") ?? user.Identity?.Name ?? "sistema",
            Modulo = "Contabilidad", Accion = accion, Entidad = "Partida", EntidadId = entidadId,
            DetalleJson = System.Text.Json.JsonSerializer.Serialize(detalle)
        });
    }

    // ── Flujo ─────────────────────────────────────────────────────────────────

    private static async Task<IResult> Flujo(ClaimsPrincipal user, AppDbContext db, CancellationToken ct,
        DateOnly? desde = null, DateOnly? hasta = null, bool incluirVencidosEnHoy = false)
    {
        var hoy = FechaArgentina.Hoy();
        var d = desde ?? new DateOnly(hoy.Year, hoy.Month, 1);
        var h = hasta ?? hoy.AddDays(180);
        if (d > h) return Invalido("desde", "La fecha desde no puede ser posterior a la fecha hasta.");
        if (h.DayNumber - d.DayNumber > MaxDiasRango) return Invalido("hasta", $"El rango no puede superar {MaxDiasRango} días.");
        var (r, fuera) = await FlujoDiarioService.Calcular(db, user, user.SucursalId()!.Value, d, h, incluirVencidosEnHoy, hoy, ct);
        return Results.Ok(new
        {
            desde = d, hasta = h, hoy, incluirVencidosEnHoy,
            columnas = FormulasContables.Columnas,
            indicadores = FormulasContables.Indicadores,
            resumen = new { ars = r.Ars, usd = r.Usd },
            registrosFueraDeCaja = new { fuera.Cantidad, fuera.Ars, fuera.Usd, formulaId = "F-19", leyenda = "Registros fuera de Caja (no suman a ningún saldo)" },
            filas = r.Filas.Select(f => new { f.Fecha, f.EsHoy, f.EsReal, f.Tramo, ars = MonedaDto(f.Ars), usd = MonedaDto(f.Usd) })
        });
    }

    private static object MonedaDto(MonedaDia m) => new
    {
        columnas = m.Columnas.ToDictionary(x => x.Key.ToString(), x => new { importe = x.Value.Importe, ids = x.Value.Ids }),
        m.TotalIngresosConfirmados, m.TotalEgresos, m.NetoDia, m.SaldoFinal, m.SaldoConProyectadas, m.Estado, m.EstadoConProyectadas
    };

    private static async Task<IResult> Detalle(ClaimsPrincipal user, AppDbContext db, CancellationToken ct,
        DateOnly? fecha = null, string? columna = null, MonedaCaja? moneda = null, bool incluirVencidosEnHoy = false)
    {
        if (fecha is null) return Invalido("fecha", "Indicá la fecha.");
        if (!Enum.TryParse<ColumnaFlujo>(columna, true, out var col) || !Enum.IsDefined(col)) return Invalido("columna", "La columna no existe en el flujo.");
        if (moneda is null) return Invalido("moneda", "Indicá la moneda.");
        var hoy = FechaArgentina.Hoy();
        var componentes = await FlujoDiarioService.Detalle(db, user, fecha.Value, col, moneda.Value, incluirVencidosEnHoy, hoy, ct);
        var meta = FormulasContables.Columnas.Single(x => x.Clave == col.ToString());
        return Results.Ok(new
        {
            fecha, columna = col.ToString(), etiqueta = meta.Etiqueta, moneda,
            tramo = fecha < hoy ? FlujoDiarioCalculo.TramoReal : fecha == hoy ? FlujoDiarioCalculo.TramoHoy : FlujoDiarioCalculo.TramoPrevisto,
            total = componentes.Sum(x => x.Importe),
            formula = FormulasContables.Buscar(meta.FormulaId),
            componentes
        });
    }

    private static IResult Formulas() => Results.Ok(new
    {
        formulas = FormulasContables.Todas,
        enlaces = FormulasContables.Enlaces,
        columnas = FormulasContables.Columnas,
        indicadores = FormulasContables.Indicadores,
        // Cambio de moneda no fija el tipo (cada pata guarda el suyo) ni se carga como partida suelta.
        rubros = Enum.GetValues<RubroPartida>().Select(r => new
        {
            clave = r.ToString(), etiqueta = PartidaRules.Etiqueta(r), tipo = PartidaRules.TipoFijo(r)?.ToString() ?? "Mixto",
            cargable = r != RubroPartida.CambioMoneda, admiteComision = PartidaRules.AdmiteComision(r)
        })
    });

    // ── Partidas ──────────────────────────────────────────────────────────────

    internal static object PartidaDto(Partida p, DateOnly hoy) => new
    {
        p.Id, p.Rubro, rubroEtiqueta = PartidaRules.Etiqueta(p.Rubro), p.Tipo, p.Fecha, p.Concepto, p.Detalle, p.Nota,
        p.Moneda, p.Importe, p.Cotizacion, p.ImporteUsd, p.Estado,
        vencida = PartidaRules.EstaVencida(p.Estado, p.MovimientoCajaId, p.Fecha, hoy, p.FueraDeCaja),
        p.MovimientoCajaId, p.FechaReal, p.VentaId, p.CuotaId, p.ImportacionId, p.ClienteId, p.ExternalKey, p.CreatedAt, p.UpdatedAt,
        p.ImporteVenta, p.Comision, p.GrupoCambioId,
        fueraDeCaja = PartidaRules.EsRegistroFueraDeCaja(p.Estado, p.MovimientoCajaId, p.FueraDeCaja)
    };

    /// <param name="fueraDeCaja">true: solo registros fuera de Caja (F-19); false: sin ellos; null: todo.</param>
    private static IQueryable<Partida> Filtrar(IQueryable<Partida> q, DateOnly hoy, RubroPartida? rubro, string? estado,
        DateOnly? desde, DateOnly? hasta, MonedaCaja? moneda, string? buscar, bool? fueraDeCaja = null)
    {
        if (rubro.HasValue) q = q.Where(x => x.Rubro == rubro.Value);
        if (moneda.HasValue) q = q.Where(x => x.Moneda == moneda.Value);
        if (desde.HasValue) q = q.Where(x => x.Fecha >= desde.Value);
        if (hasta.HasValue) q = q.Where(x => x.Fecha <= hasta.Value);
        if (fueraDeCaja == true) q = q.Where(x => x.FueraDeCaja && x.Estado == EstadoPartida.Realizada && x.MovimientoCajaId == null);
        else if (fueraDeCaja == false) q = q.Where(x => !(x.FueraDeCaja && x.Estado == EstadoPartida.Realizada && x.MovimientoCajaId == null));
        if (string.Equals(estado, "Vencida", StringComparison.OrdinalIgnoreCase))
            q = q.Where(x => (x.Estado == EstadoPartida.Pendiente || x.Estado == EstadoPartida.Realizada && x.MovimientoCajaId == null && !x.FueraDeCaja) && x.Fecha < hoy);
        else if (Enum.TryParse<EstadoPartida>(estado, true, out var e)) q = q.Where(x => x.Estado == e);
        var texto = buscar?.Trim();
        if (!string.IsNullOrEmpty(texto))
            q = q.Where(x => x.Concepto.Contains(texto) || (x.Detalle != null && x.Detalle.Contains(texto)) || (x.Nota != null && x.Nota.Contains(texto)));
        return q;
    }

    private static IQueryable<Partida> Ordenar(IQueryable<Partida> q, string? orden, bool desc) => (orden?.ToLowerInvariant()) switch
    {
        "importe" => desc ? q.OrderByDescending(x => x.Importe) : q.OrderBy(x => x.Importe),
        "rubro" => desc ? q.OrderByDescending(x => x.Rubro) : q.OrderBy(x => x.Rubro),
        "concepto" => desc ? q.OrderByDescending(x => x.Concepto) : q.OrderBy(x => x.Concepto),
        "estado" => desc ? q.OrderByDescending(x => x.Estado) : q.OrderBy(x => x.Estado),
        // Sin venta o sin comisión, siempre al final (Postgres pone los NULL primero al ordenar descendente).
        "importeventa" => desc ? q.OrderBy(x => x.ImporteVenta == null).ThenByDescending(x => x.ImporteVenta) : q.OrderBy(x => x.ImporteVenta == null).ThenBy(x => x.ImporteVenta),
        "comision" => desc ? q.OrderBy(x => x.Comision == null).ThenByDescending(x => x.Comision) : q.OrderBy(x => x.Comision == null).ThenBy(x => x.Comision),
        _ => desc ? q.OrderByDescending(x => x.Fecha).ThenByDescending(x => x.CreatedAt) : q.OrderBy(x => x.Fecha).ThenBy(x => x.CreatedAt)
    };

    private static bool EstadoValido(string? estado) =>
        string.IsNullOrWhiteSpace(estado) || string.Equals(estado, "Vencida", StringComparison.OrdinalIgnoreCase) || Enum.TryParse<EstadoPartida>(estado, true, out _);

    private static async Task<IResult> ListPartidas(ClaimsPrincipal user, AppDbContext db, CancellationToken ct,
        RubroPartida? rubro = null, string? estado = null, DateOnly? desde = null, DateOnly? hasta = null, MonedaCaja? moneda = null,
        string? buscar = null, string? orden = null, bool desc = false, int page = 1, int pageSize = 50, bool? fueraDeCaja = null)
    {
        if (!EstadoValido(estado)) return Invalido("estado", "El estado no es válido.");
        if (desde > hasta) return Invalido("desde", "La fecha desde no puede ser posterior a la fecha hasta.");
        page = Math.Max(page, 1); pageSize = Math.Clamp(pageSize == 0 ? 50 : pageSize, 1, 200);
        var hoy = FechaArgentina.Hoy();
        var q = Filtrar(db.Partidas.AsNoTracking().WhereVisibleParaUsuario(user), hoy, rubro, estado, desde, hasta, moneda, buscar, fueraDeCaja);
        var total = await q.CountAsync(ct);
        // Totales por moneda y tipo, sin las anuladas (no suman en ningún lado). Los registros fuera de Caja (F-19)
        // van en un renglón aparte: nunca se suman a los ingresos y egresos.
        var totales = await q.Where(x => x.Estado != EstadoPartida.Anulada)
            .GroupBy(x => new { x.Moneda, x.Tipo, Fuera = x.FueraDeCaja && x.Estado == EstadoPartida.Realizada && x.MovimientoCajaId == null })
            .Select(g => new { g.Key.Moneda, g.Key.Tipo, g.Key.Fuera, Importe = g.Sum(x => x.Importe), Cantidad = g.Count() }).ToListAsync(ct);
        object Totales(MonedaCaja m, bool fuera) => new
        {
            ingresos = totales.Where(x => x.Moneda == m && x.Fuera == fuera && x.Tipo == TipoPartida.Ingreso).Sum(x => x.Importe),
            egresos = totales.Where(x => x.Moneda == m && x.Fuera == fuera && x.Tipo == TipoPartida.Egreso).Sum(x => x.Importe),
            cantidad = totales.Where(x => x.Moneda == m && x.Fuera == fuera).Sum(x => x.Cantidad)
        };
        // F-21: comisiones del filtro (en USD, informativas), sin anuladas.
        var comisiones = await q.Where(x => x.Estado != EstadoPartida.Anulada && x.Comision != null).SumAsync(x => x.Comision ?? 0, ct);
        var items = await Ordenar(q, orden, desc).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return Results.Ok(new
        {
            items = items.Select(x => PartidaDto(x, hoy)), total, page, pageSize,
            totalPages = (int)Math.Ceiling(total / (double)pageSize),
            totales = new
            {
                ars = Totales(MonedaCaja.ARS, false), usd = Totales(MonedaCaja.USD, false), comisionesUsd = comisiones,
                fueraDeCaja = new { ars = Totales(MonedaCaja.ARS, true), usd = Totales(MonedaCaja.USD, true) }
            }
        });
    }

    private static async Task<IResult> GetPartida(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var p = await db.Partidas.AsNoTracking().WhereVisibleParaUsuario(user).SingleOrDefaultAsync(x => x.Id == id, ct);
        return p is null ? Results.NotFound() : Results.Ok(PartidaDto(p, FechaArgentina.Hoy()));
    }

    internal static Dictionary<string, string[]> Validar(PartidaRequest r)
    {
        var e = new Dictionary<string, string[]>();
        if (r.RubroValor is null) e["rubro"] = ["Elegí un rubro válido."];
        if (r.Fecha is null || r.Fecha.Value.Year is < 2000 or > 2100) e["fecha"] = ["Ingresá una fecha válida."];
        var concepto = r.Concepto?.Trim();
        if (string.IsNullOrEmpty(concepto)) e["concepto"] = ["El concepto es obligatorio."];
        else if (concepto.Length > PartidaRules.MaxConcepto) e["concepto"] = [$"El concepto no puede superar {PartidaRules.MaxConcepto} caracteres."];
        if (r.Detalle?.Trim().Length > PartidaRules.MaxDetalle) e["detalle"] = [$"El detalle no puede superar {PartidaRules.MaxDetalle} caracteres."];
        if (r.Nota?.Trim().Length > PartidaRules.MaxNota) e["nota"] = [$"La nota no puede superar {PartidaRules.MaxNota} caracteres."];
        if (r.MonedaValor is null) e["moneda"] = ["Elegí la moneda (pesos o dólares)."];
        if (r.Importe <= 0) e["importe"] = ["El importe debe ser mayor que cero."];
        else if (r.Importe > 999_999_999_999m) e["importe"] = ["El importe es demasiado grande."];
        if (r.Cotizacion is <= 0) e["cotizacion"] = ["La cotización debe ser mayor que cero."];
        foreach (var (campo, mensaje) in PartidaRules.ValidarComision(r.RubroValor, r.ImporteVenta, r.Comision)) e[campo] = [mensaje];
        if (r.ImporteVenta > 999_999_999_999m) e["importeVenta"] = ["El importe de venta es demasiado grande."];
        return e;
    }

    /// <summary>Los vínculos de referencia tienen que existir en la sucursal activa (los filtros globales lo garantizan).</summary>
    private static async Task<Dictionary<string, string[]>> ValidarVinculos(PartidaRequest r, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var e = new Dictionary<string, string[]>();
        if (r.VentaId is { } v && !await db.Ventas.WhereVisibleParaUsuario(user).AnyAsync(x => x.Id == v, ct)) e["ventaId"] = ["La venta no existe en esta sucursal."];
        if (r.CuotaId is { } c && !await db.Cuotas.WhereVisibleParaUsuario(user).AnyAsync(x => x.Id == c, ct)) e["cuotaId"] = ["La cuota no existe en esta sucursal."];
        if (r.ImportacionId is { } i && !await db.Importaciones.WhereVisibleParaUsuario(user).AnyAsync(x => x.Id == i, ct)) e["importacionId"] = ["La importación no existe en esta sucursal."];
        if (r.ClienteId is { } k && !await db.Clientes.WhereVisibleParaUsuario(user).AnyAsync(x => x.Id == k, ct)) e["clienteId"] = ["El cliente no existe en esta sucursal."];
        return e;
    }

    private static string? Limpio(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static void Aplicar(Partida p, PartidaRequest r, bool importeYMoneda)
    {
        p.Rubro = r.RubroValor!.Value;
        // Una pata de cambio de moneda conserva su tipo y su cotización (definidos por el cambio).
        var esCambio = p.Rubro == RubroPartida.CambioMoneda;
        if (!esCambio) p.Tipo = PartidaRules.TipoDe(p.Rubro);
        p.Fecha = r.Fecha!.Value; p.Concepto = r.Concepto!.Trim(); p.Detalle = Limpio(r.Detalle); p.Nota = Limpio(r.Nota);
        if (importeYMoneda && !esCambio) { p.Moneda = r.MonedaValor!.Value; p.Importe = PartidaRules.Redondear(r.Importe); }
        if (!esCambio) p.Cotizacion = r.Cotizacion;
        p.ImporteUsd = PartidaRules.ImporteUsd(p.Importe, p.Moneda, p.Cotizacion);
        p.VentaId = r.VentaId; p.CuotaId = r.CuotaId; p.ImportacionId = r.ImportacionId; p.ClienteId = r.ClienteId;
        p.ImporteVenta = r.ImporteVenta is { } v ? PartidaRules.Redondear(v) : null;
        p.Comision = r.Comision is { } c ? PartidaRules.Redondear(c) : null;
    }

    private static async Task<IResult> CrearPartida(PartidaRequest r, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var e = Validar(r); if (e.Count > 0) return Results.ValidationProblem(e);
        if (r.RubroValor == RubroPartida.CambioMoneda) return Invalido("rubro", NoSeCargaPataSuelta);
        e = await ValidarVinculos(r, user, db, ct); if (e.Count > 0) return Results.ValidationProblem(e);
        var p = new Partida { SucursalId = user.SucursalId()!.Value, Estado = EstadoPartida.Pendiente };
        Aplicar(p, r, importeYMoneda: true);
        db.Partidas.Add(p);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/contabilidad/partidas/{p.Id}", PartidaDto(p, FechaArgentina.Hoy()));
    }

    private static async Task<IResult> EditarPartida(Guid id, PartidaRequest r, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var e = Validar(r); if (e.Count > 0) return Results.ValidationProblem(e);
        var p = await db.Partidas.WhereVisibleParaUsuario(user).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (p is null) return Results.NotFound();
        if (p.Estado == EstadoPartida.Anulada) return Results.Conflict(new { message = NoSeEditaAnulada });
        if ((p.Rubro == RubroPartida.CambioMoneda) != (r.RubroValor == RubroPartida.CambioMoneda))
            return Results.Conflict(new { message = NoSeCambiaRubroCambio });
        if (p.Rubro == RubroPartida.CambioMoneda && (r.MonedaValor != p.Moneda || PartidaRules.Redondear(r.Importe) != p.Importe))
            return Results.Conflict(new { message = NoSeEditaImporteCambio });
        var conciliada = p.Estado == EstadoPartida.Realizada && p.MovimientoCajaId is not null;
        if (conciliada && (r.MonedaValor != p.Moneda || PartidaRules.Redondear(r.Importe) != p.Importe))
            return Results.Conflict(new { message = NoSeEditaRealizada });
        // Conciliada: el rubro solo puede cambiar dentro del mismo tipo (el movimiento es un ingreso o un retiro).
        if (conciliada && p.Rubro != RubroPartida.CambioMoneda && PartidaRules.TipoDe(r.RubroValor!.Value) != p.Tipo)
            return Results.Conflict(new { message = "La partida está conciliada: el rubro nuevo tiene que ser del mismo tipo (ingreso o egreso)." });
        e = await ValidarVinculos(r, user, db, ct); if (e.Count > 0) return Results.ValidationProblem(e);
        // Un registro fuera de Caja (F-19) no tiene movimiento que lo respalde: se puede corregir el importe o la moneda,
        // y el cambio queda además como entrada propia en la auditoría.
        var antes = new { moneda = p.Moneda.ToString(), importe = p.Importe };
        Aplicar(p, r, importeYMoneda: !conciliada);
        if (PartidaRules.EsRegistroFueraDeCaja(p.Estado, p.MovimientoCajaId, p.FueraDeCaja) && (antes.moneda != p.Moneda.ToString() || antes.importe != p.Importe))
            Auditar(db, user, "Corregir importe de un registro fuera de Caja", p.Id.ToString(),
                new { partidaId = p.Id, antes, despues = new { moneda = p.Moneda.ToString(), importe = p.Importe } });
        await db.SaveChangesAsync(ct);
        return Results.Ok(PartidaDto(p, FechaArgentina.Hoy()));
    }

    /// <summary>Anular desvincula el movimiento de Caja (si estaba conciliada): hace falta además el permiso de conciliar.</summary>
    private static async Task<IResult> AnularPartida(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var p = await db.Partidas.WhereVisibleParaUsuario(user).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (p is null) return Results.NotFound();
        if (p.Estado == EstadoPartida.Anulada) return Results.Conflict(new { message = "La partida ya está anulada." });
        if (p.MovimientoCajaId is not null && !PermisosMatriz.DesdeClaims(user).Puede("contabilidad", "conciliar"))
            return Results.Json(new { message = "La partida está conciliada: para anularla hace falta el permiso de conciliar." }, statusCode: StatusCodes.Status403Forbidden);
        p.Estado = EstadoPartida.Anulada; p.MovimientoCajaId = null; p.FechaReal = null;
        await db.SaveChangesAsync(ct);
        return Results.Ok(PartidaDto(p, FechaArgentina.Hoy()));
    }

    private static async Task<IResult> EliminarPartida(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var p = await db.Partidas.WhereVisibleParaUsuario(user).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (p is null) return Results.NotFound();
        if (p.Estado == EstadoPartida.Realizada) return Results.Conflict(new { message = NoSeEliminaRealizada });
        db.Partidas.Remove(p);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    // ── Cambio de moneda (F-22) ───────────────────────────────────────────────

    private static async Task<IResult> CrearCambio(CambioMonedaRequest r, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var e = new Dictionary<string, string[]>();
        if (r.Fecha is null || r.Fecha.Value.Year is < 2000 or > 2100) e["fecha"] = ["Ingresá una fecha válida."];
        var concepto = Limpio(r.Concepto) ?? CambioMonedaRules.ConceptoPorDefecto;
        if (concepto.Length > PartidaRules.MaxConcepto) e["concepto"] = [$"El concepto no puede superar {PartidaRules.MaxConcepto} caracteres."];
        if (r.Nota?.Trim().Length > PartidaRules.MaxNota) e["nota"] = [$"La nota no puede superar {PartidaRules.MaxNota} caracteres."];
        var monedaSale = MonedaDe(r.MonedaSale); var monedaEntra = MonedaDe(r.MonedaEntra);
        var calculo = CambioMonedaRules.Calcular(monedaSale, r.ImporteSale, monedaEntra, r.ImporteEntra);
        foreach (var (campo, mensaje) in calculo.Errores) e[campo] = [mensaje];
        if (e.Count > 0) return Results.ValidationProblem(e);

        var grupo = Guid.NewGuid();
        var sucursalId = user.SucursalId()!.Value;
        Partida Pata(TipoPartida tipo, MonedaCaja moneda, decimal importe) => new()
        {
            SucursalId = sucursalId, Rubro = RubroPartida.CambioMoneda, Tipo = tipo, Fecha = r.Fecha!.Value, Concepto = concepto,
            Detalle = tipo == TipoPartida.Egreso ? $"Sale {moneda}" : $"Entra {moneda}", Nota = Limpio(r.Nota),
            Moneda = moneda, Importe = importe, Cotizacion = calculo.Cotizacion,
            ImporteUsd = PartidaRules.ImporteUsd(importe, moneda, calculo.Cotizacion), Estado = EstadoPartida.Pendiente, GrupoCambioId = grupo
        };
        var sale = Pata(TipoPartida.Egreso, monedaSale!.Value, r.ImporteSale);
        var entra = Pata(TipoPartida.Ingreso, monedaEntra!.Value, r.ImporteEntra);
        db.Partidas.AddRange(sale, entra); // un solo SaveChanges: las dos patas o ninguna
        await db.SaveChangesAsync(ct);
        var hoy = FechaArgentina.Hoy();
        return Results.Created($"/api/contabilidad/partidas/{sale.Id}",
            new { grupoCambioId = grupo, cotizacion = calculo.Cotizacion, sale = PartidaDto(sale, hoy), entra = PartidaDto(entra, hoy) });
    }

    /// <summary>Une dos partidas pendientes (monedas distintas, sentidos opuestos) como las dos patas de un cambio.</summary>
    private static async Task<IResult> UnirCambio(UnirCambioRequest r, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var ids = r.PartidaIds ?? [];
        if (ids.Count != 2) return Invalido("partidaIds", "Elegí exactamente dos partidas.");
        var partidas = await db.Partidas.WhereVisibleParaUsuario(user).Where(x => ids.Contains(x.Id)).ToListAsync(ct);
        if (partidas.Count != 2) return ids[0] == ids[1] ? Invalido("partidaIds", "Elegí dos partidas distintas.") : Results.NotFound();
        if (CambioMonedaRules.ValidarUnion(partidas[0], partidas[1]) is { } error) return Results.Conflict(new { message = error });
        var ars = partidas.Single(x => x.Moneda == MonedaCaja.ARS); var usd = partidas.Single(x => x.Moneda == MonedaCaja.USD);
        var cotizacion = CambioMonedaRules.Cotizacion(ars.Importe, usd.Importe);
        var grupo = Guid.NewGuid();
        var antes = partidas.Select(x => new { x.Id, rubro = x.Rubro.ToString(), x.Cotizacion }).ToList();
        foreach (var p in partidas)
        {
            p.Rubro = RubroPartida.CambioMoneda; p.GrupoCambioId = grupo; p.Cotizacion = cotizacion; // el tipo se conserva
            p.ImporteUsd = PartidaRules.ImporteUsd(p.Importe, p.Moneda, cotizacion);
            p.ImporteVenta = null; p.Comision = null;
        }
        Auditar(db, user, "Unir como cambio de moneda", grupo.ToString(), new { grupo, cotizacion, antes });
        await db.SaveChangesAsync(ct);
        var hoy = FechaArgentina.Hoy();
        return Results.Ok(new { grupoCambioId = grupo, cotizacion, partidas = partidas.Select(x => PartidaDto(x, hoy)) });
    }

    // ── Conciliación ──────────────────────────────────────────────────────────

    /// <param name="conDiferencia">true: también movimientos de importe distinto (para "Conciliar con diferencia").</param>
    private static async Task<IResult> Candidatos(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct, bool conDiferencia = false)
    {
        var p = await db.Partidas.AsNoTracking().WhereVisibleParaUsuario(user).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (p is null) return Results.NotFound();
        var tipo = PartidaRules.MovimientoCoherente(p.Tipo);
        var esCambio = p.Rubro == RubroPartida.CambioMoneda;
        var desde = FlujoDiarioService.InicioDia(p.Fecha.AddDays(-PartidaRules.DiasCandidatos));
        var hasta = FlujoDiarioService.InicioDia(p.Fecha.AddDays(PartidaRules.DiasCandidatos + 1));
        var vinculados = db.Partidas.Where(x => x.MovimientoCajaId != null).Select(x => x.MovimientoCajaId);
        var minimo = p.Importe - PartidaRules.ToleranciaConciliacion; var maximo = p.Importe + PartidaRules.ToleranciaConciliacion;
        // Una pata de cambio solo con patas de transferencia; el resto, nunca con transferencias (F-15, F-22).
        var candidatos = await db.MovimientosCaja.AsNoTracking().WhereVisibleParaUsuario(user)
            .Where(m => m.CuentaCaja!.Moneda == p.Moneda && m.Tipo == tipo
                && (conDiferencia || m.ImporteMonedaCobro >= minimo && m.ImporteMonedaCobro <= maximo)
                && (esCambio ? m.TransferenciaCajaId != null : m.TransferenciaCajaId == null)
                && m.Fecha >= desde && m.Fecha < hasta && !vinculados.Contains(m.Id))
            .Select(m => new { m.Id, m.Fecha, m.Tipo, moneda = m.CuentaCaja!.Moneda, importe = m.ImporteMonedaCobro, m.Concepto,
                caja = m.CuentaCaja!.Nombre, m.VentaId, m.CuotaId, m.Usuario, m.TransferenciaCajaId })
            .ToListAsync(ct);
        return Results.Ok(candidatos
            .Select(m => new { m.Id, m.Fecha, fechaArgentina = FlujoDiarioService.DiaArgentino(m.Fecha), m.Tipo, m.moneda, m.importe, m.Concepto, m.caja, m.VentaId, m.CuotaId, m.Usuario,
                esTransferencia = m.TransferenciaCajaId != null, diferencia = PartidaRules.Redondear(m.importe - p.Importe) })
            .OrderBy(m => Math.Abs(m.diferencia)).ThenBy(m => Math.Abs(m.fechaArgentina.DayNumber - p.Fecha.DayNumber)).ThenBy(m => m.Fecha));
    }

    public static string ImporteDistinto(MonedaCaja moneda, decimal partida, decimal movimiento) =>
        $"El importe del movimiento ({moneda} {movimiento.ToString("N2", FormatoArgentina.Cultura)}) no coincide con el de la partida ({moneda} {partida.ToString("N2", FormatoArgentina.Cultura)}). Para conciliar igual usá \"Conciliar con diferencia\".";

    private static async Task<IResult> Conciliar(Guid id, ConciliarRequest r, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var p = await db.Partidas.WhereVisibleParaUsuario(user).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (p is null) return Results.NotFound();
        if (p.Estado == EstadoPartida.Anulada) return Results.Conflict(new { message = "Una partida anulada no se puede conciliar." });
        if (p.MovimientoCajaId is not null) return Results.Conflict(new { message = "La partida ya está conciliada. Desconciliala primero." });
        var m = await db.MovimientosCaja.AsNoTracking().WhereVisibleParaUsuario(user).Where(x => x.Id == r.MovimientoCajaId)
            .Select(x => new { x.Id, x.Tipo, x.Fecha, x.TransferenciaCajaId, x.ImporteMonedaCobro, Moneda = x.CuentaCaja!.Moneda }).SingleOrDefaultAsync(ct);
        if (m is null) return Invalido("movimientoCajaId", "El movimiento de Caja no existe en esta sucursal.");
        var yaVinculado = await db.Partidas.AnyAsync(x => x.MovimientoCajaId == m.Id && x.Id != p.Id, ct);
        if (PartidaRules.ValidarConciliacion(p.Tipo, p.Moneda, m.Moneda, m.Tipo, yaVinculado,
                esTransferencia: m.TransferenciaCajaId is not null, esCambioMoneda: p.Rubro == RubroPartida.CambioMoneda) is { } error)
            return Results.Conflict(new { message = error });
        var conDiferencia = !PartidaRules.ImportesCoinciden(p.Importe, m.ImporteMonedaCobro);
        if (conDiferencia && !r.PermitirDiferencia) return Results.Conflict(new { message = ImporteDistinto(p.Moneda, p.Importe, m.ImporteMonedaCobro) });
        if (conDiferencia)
        {
            var nota = PartidaRules.NotaDiferencia(p.Moneda, p.Importe, m.ImporteMonedaCobro);
            var completa = string.IsNullOrWhiteSpace(p.Nota) ? nota : $"{p.Nota}\n{nota}";
            p.Nota = completa.Length <= PartidaRules.MaxNota ? completa : completa[^PartidaRules.MaxNota..];
            Auditar(db, user, "Conciliar con diferencia", p.Id.ToString(), new
            {
                partidaId = p.Id, movimientoCajaId = m.Id, moneda = p.Moneda.ToString(), importePartida = p.Importe,
                importeMovimiento = m.ImporteMonedaCobro, diferencia = PartidaRules.Redondear(m.ImporteMonedaCobro - p.Importe)
            });
        }
        // Conciliar un registro fuera de Caja lo vuelve una partida conciliada normal (F-19).
        p.MovimientoCajaId = m.Id; p.FechaReal = FlujoDiarioService.DiaArgentino(m.Fecha); p.Estado = EstadoPartida.Realizada; p.FueraDeCaja = false;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            // Índice único: otra partida se concilió con el mismo movimiento al mismo tiempo.
            return Results.Conflict(new { message = "Ese movimiento de Caja ya está conciliado con otra partida." });
        }
        return Results.Ok(PartidaDto(p, FechaArgentina.Hoy()));
    }

    private static async Task<IResult> Desconciliar(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var p = await db.Partidas.WhereVisibleParaUsuario(user).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (p is null) return Results.NotFound();
        if (p.Estado != EstadoPartida.Realizada) return Results.Conflict(new { message = "La partida no está conciliada." });
        p.MovimientoCajaId = null; p.FechaReal = null; p.Estado = EstadoPartida.Pendiente;
        await db.SaveChangesAsync(ct);
        return Results.Ok(PartidaDto(p, FechaArgentina.Hoy()));
    }

    // ── Conceptos, configuración y exportación ───────────────────────────────

    /// <summary>Conceptos ya usados (reemplaza la hoja "Listas" de la planilla).</summary>
    private static async Task<IResult> Conceptos(ClaimsPrincipal user, AppDbContext db, CancellationToken ct, RubroPartida? rubro = null, string? buscar = null)
    {
        var q = db.Partidas.AsNoTracking().WhereVisibleParaUsuario(user);
        if (rubro.HasValue) q = q.Where(x => x.Rubro == rubro.Value);
        var texto = buscar?.Trim();
        if (!string.IsNullOrEmpty(texto)) q = q.Where(x => x.Concepto.Contains(texto));
        var conceptos = await q.GroupBy(x => x.Concepto).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Take(50).Select(g => g.Key).ToListAsync(ct);
        // Fase 3b: para gastos también sugiere las categorías ya usadas en el módulo Gastos (sin repetir).
        if (rubro is null or RubroPartida.GastoOperativo)
        {
            var g = db.Gastos.AsNoTracking().WhereVisibleParaUsuario(user);
            if (!string.IsNullOrEmpty(texto)) g = g.Where(x => x.Categoria.Contains(texto));
            var categorias = await g.GroupBy(x => x.Categoria).OrderByDescending(x => x.Count()).ThenBy(x => x.Key).Take(50).Select(x => x.Key).ToListAsync(ct);
            conceptos = conceptos.Concat(categorias.Where(c => !conceptos.Contains(c, StringComparer.OrdinalIgnoreCase))).Take(50).ToList();
        }
        return Results.Ok(conceptos);
    }

    private static async Task<IResult> GetConfig(ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var c = await db.SucursalesContabilidadConfig.AsNoTracking().WhereVisibleParaUsuario(user).SingleOrDefaultAsync(ct);
        return Results.Ok(new { minimoCajaArs = c?.MinimoCajaArs, minimoCajaUsd = c?.MinimoCajaUsd });
    }

    private static async Task<IResult> PutConfig(ContabilidadConfigRequest r, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var e = new Dictionary<string, string[]>();
        if (r.MinimoCajaArs is < 0) e["minimoCajaArs"] = ["El mínimo no puede ser negativo."];
        if (r.MinimoCajaUsd is < 0) e["minimoCajaUsd"] = ["El mínimo no puede ser negativo."];
        if (e.Count > 0) return Results.ValidationProblem(e);
        var sucursalId = user.SucursalId()!.Value;
        var c = await db.SucursalesContabilidadConfig.WhereVisibleParaUsuario(user).SingleOrDefaultAsync(ct);
        if (c is null) db.SucursalesContabilidadConfig.Add(c = new SucursalContabilidadConfig { SucursalId = sucursalId });
        c.MinimoCajaArs = r.MinimoCajaArs is { } a ? PartidaRules.Redondear(a) : null;
        c.MinimoCajaUsd = r.MinimoCajaUsd is { } u ? PartidaRules.Redondear(u) : null;
        await db.SaveChangesAsync(ct);
        return Results.Ok(new { minimoCajaArs = c.MinimoCajaArs, minimoCajaUsd = c.MinimoCajaUsd });
    }

    private static async Task<IResult> Exportar(ClaimsPrincipal user, AppDbContext db, CancellationToken ct,
        RubroPartida? rubro = null, string? estado = null, DateOnly? desde = null, DateOnly? hasta = null, MonedaCaja? moneda = null,
        string? buscar = null, string? orden = null, bool desc = false, bool? fueraDeCaja = null)
    {
        if (!EstadoValido(estado)) return Invalido("estado", "El estado no es válido.");
        var hoy = FechaArgentina.Hoy();
        var items = await Ordenar(Filtrar(db.Partidas.AsNoTracking().WhereVisibleParaUsuario(user), hoy, rubro, estado, desde, hasta, moneda, buscar, fueraDeCaja), orden, desc)
            .Take(20_000).ToListAsync(ct);
        return Results.File(Csv(items, hoy), "text/csv; charset=utf-8", $"partidas-{hoy:yyyy-MM-dd}.csv");
    }

    /// <summary>
    /// CSV en formato argentino: separador ";", decimales con coma, fechas dd/MM/aaaa, UTF-8 con BOM (Excel). Las celdas
    /// de texto se neutralizan (=, +, -, @ al principio) con la misma función que el CSV del importador.
    /// </summary>
    internal static byte[] Csv(IEnumerable<Partida> partidas, DateOnly hoy)
    {
        var ar = FormatoArgentina.Cultura;
        string Num(decimal? v, string formato = "N2") => v is null ? "" : v.Value.ToString(formato, ar);
        static string Fecha(DateOnly? f) => f?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? "";
        var sb = new StringBuilder();
        sb.Append("Fecha;Rubro;Tipo;Concepto;Detalle;Moneda;Importe;Cotización;Equivalente USD;Estado;Fecha real;Nota;Importe de venta (USD);Comisión (USD)\r\n");
        foreach (var p in partidas)
        {
            var estado = PartidaRules.EsRegistroFueraDeCaja(p.Estado, p.MovimientoCajaId, p.FueraDeCaja) ? "Realizada (fuera de Caja)"
                : PartidaRules.EstaVencida(p.Estado, p.MovimientoCajaId, p.Fecha, hoy) ? "Vencida" : p.Estado.ToString();
            sb.Append(string.Join(';', Fecha(p.Fecha), CsvSeguro.Texto(PartidaRules.Etiqueta(p.Rubro)), p.Tipo, CsvSeguro.Texto(p.Concepto), CsvSeguro.Texto(p.Detalle),
                p.Moneda, Num(p.Importe), Num(p.Cotizacion, "N4"), Num(p.ImporteUsd), estado, Fecha(p.FechaReal), CsvSeguro.Texto(p.Nota),
                Num(p.ImporteVenta), Num(p.Comision)));
            sb.Append("\r\n");
        }
        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())];
    }
}
