using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Api.Shared.Common;
using Api.Shared.Database;
using Microsoft.EntityFrameworkCore;

namespace Api.Features.Contabilidad.Importador;

/// <summary>Qué pasa con cada partida propuesta por una fila de la planilla.</summary>
public enum DestinoFila
{
    /// <summary>Se crea una partida pendiente.</summary>
    NuevaPendiente,
    /// <summary>Hecho con un único movimiento de Caja: la partida queda realizada y conciliada.</summary>
    Conciliada,
    /// <summary>Se crea (o queda) una partida anulada.</summary>
    Anulada,
    /// <summary>Ya estaba importada y no cambió.</summary>
    YaImportada,
    /// <summary>Ya estaba importada, seguía pendiente y sin tocar: se actualiza con lo que dice la planilla.</summary>
    Actualizada,
    /// <summary>Ya estaba importada pero está conciliada o se editó a mano: no se toca y se informa la diferencia.</summary>
    Protegida,
    /// <summary>Cobro pendiente que ya está como cuota con saldo: no se crea partida (la cuota ya suma en el flujo).</summary>
    CubiertaPorCuota,
    /// <summary>Cobro pendiente que ya está cobrado en Caja: no se crea partida.</summary>
    CubiertaPorCobro,
    /// <summary>Hecho sin movimiento de Caja que lo respalde: no se crea nada.</summary>
    SinMovimiento,
    /// <summary>Más de un movimiento de Caja (o cuota) posible: no se crea nada.</summary>
    Ambigua,
    /// <summary>Venta proyectada cerrada, anulada o cobrada: no se importa.</summary>
    NoSeImporta,
    /// <summary>La fila tiene un error de la planilla (sin fecha, sin moneda, estado raro…): no se importa.</summary>
    Omitida,
    /// <summary>Hecho sin movimiento de Caja guardado como registro fuera de Caja (F-19): realizada, fuera del flujo. Solo con la opción.</summary>
    FueraDeCaja
}

public sealed record FilaReporte(string Hoja, int Fila, string Clave, DestinoFila Destino, RubroPartida Rubro, MonedaCaja? Moneda, decimal? Importe,
    DateOnly? Fecha, string Concepto, string? Detalle, string? EstadoPlanilla, string? Motivo, bool Revisar,
    Guid? PartidaId, Guid? MovimientoCajaId, Guid? VentaId, Guid? CuotaId, int? CuotaNumero, Guid? ClienteId,
    decimal? ImporteEntrada = null, string? Observacion = null);

/// <param name="Entrada">Lo que suman las columnas de entrada (importe de venta, USD × TC): informativo.</param>
public sealed record TotalMoneda(decimal Calculado, decimal Planilla, decimal Diferencia, decimal? Entrada = null);
public sealed record HojaReporte(string Nombre, bool Importable, IReadOnlyList<string> Motivos, int FilasLeidas, int FilasVacias,
    IReadOnlyDictionary<string, int> Conteos, TotalMoneda? Ars, TotalMoneda? Usd);
/// <param name="PartidaFinanciamientoId">Partida ya guardada de cada lado (para "Unir como cambio"), o null si la fila no tiene partida.</param>
public sealed record ParCambio(DateOnly Fecha, int FilaFinanciamiento, int FilaSalidaBancaria, decimal Ars, decimal Usd, decimal? Cotizacion,
    Guid? PartidaFinanciamientoId = null, Guid? PartidaSalidaId = null);
/// <param name="Guardada">La comisión queda guardada en la partida de la fila (F-21); false si la fila no tiene partida.</param>
public sealed record ComisionReporte(string Hoja, int Fila, string Concepto, decimal Importe, decimal? ImporteVenta = null, bool Guardada = false);
public sealed record EfectoMoneda(decimal? SaldoHoy, decimal? SaldoMinimo, DateOnly? FechaSaldoMinimo, int DiasSinCaja,
    int VencidosCantidad, decimal VencidosIngresos, decimal VencidosEgresos);
public sealed record EfectoFlujo(DateOnly Desde, DateOnly Hasta, DateOnly Hoy, EfectoMoneda ArsAntes, EfectoMoneda ArsDespues, EfectoMoneda UsdAntes, EfectoMoneda UsdDespues);
public sealed record PartidaHuerfana(Guid PartidaId, string Clave);
/// <summary>Registros fuera de Caja que deja la corrida (filas con destino FueraDeCaja), por hoja, rubro y moneda.</summary>
public sealed record TotalFueraDeCaja(string Hoja, RubroPartida Rubro, MonedaCaja Moneda, int Cantidad, decimal Total);
public sealed record ReporteImportacion(string Archivo, DateTimeOffset Fecha, bool Aplicado, IReadOnlyList<HojaReporte> Hojas,
    IReadOnlyList<FilaReporte> Filas, IReadOnlyList<DefectoPlanilla> Defectos, IReadOnlyList<ParCambio> ParesCambio,
    IReadOnlyList<ComisionReporte> Comisiones, IReadOnlyList<PartidaHuerfana> YaNoEstanEnLaPlanilla, EfectoFlujo Efecto,
    IReadOnlyDictionary<string, int> Resumen, IReadOnlyList<Guid> Creadas, IReadOnlyList<Guid> Actualizadas,
    bool GuardarFueraDeCaja = false, IReadOnlyList<TotalFueraDeCaja>? FueraDeCaja = null);
public sealed record ResultadoDeshacer(int Eliminadas, int Desconciliadas);

/// <summary>
/// Importador de la planilla "SPORTLINK | Flujo de Fondos" (Fase 2). Solo crea, actualiza o borra partidas con
/// ExternalKey "planilla:…" de la sucursal activa y las concilia con movimientos de Caja ya existentes: nunca crea
/// ni modifica movimientos de Caja, ventas, cuotas ni gastos. Las dos monedas nunca se convierten.
/// <para>
/// Analizar e importar corren el mismo plan dentro de una transacción: analizar la deshace al final (no queda nada
/// escrito) y así puede mostrar el efecto real sobre el flujo; importar la confirma.
/// </para>
/// <para>
/// "Editada a mano": la huella (hash) de cada partida importada se guarda en el registro de auditoría de la
/// importación; si al reimportar la partida ya no coincide con su huella, alguien la cambió y no se toca.
/// </para>
/// </summary>
public static class ImportadorPlanillaService
{
    public const string PrefijoClave = "planilla:";
    public const string EntidadAuditoria = "PlanillaFlujoFondos";
    public const string AccionImportar = "Importación de planilla";
    public const string AccionDeshacer = "Deshacer importación de planilla";
    public const decimal ToleranciaCuota = 0.99m;
    public const int DiasCuota = 3;
    public const decimal ToleranciaParCambio = 0.02m;

    private sealed record Mov(Guid Id, DateOnly Dia, MonedaCaja Moneda, TipoMovimiento Tipo, decimal Importe, Guid? VentaRelacionada, bool EsDeVenta, bool EsTransferencia);
    private sealed record VentaCtx(Guid Id, Guid ClienteId, DateOnly Fecha, decimal PrecioTotal, decimal MontoEntrega, MonedaCaja MonedaEntrega, bool Cancelada);
    private sealed record ClienteCtx(Guid Id, HashSet<string> Nombre, HashSet<string> RazonSocial);
    private sealed record CuotaCtx(Guid Id, Guid VentaId, Guid ClienteId, int Numero, DateOnly Vencimiento, DateOnly? FechaPago, decimal Pactado, decimal Pagado, EstadoCuota Estado, bool VentaCancelada)
    {
        public decimal Saldo => Pactado - Pagado;
        public bool ConSaldo => Saldo > 0 && Estado is EstadoCuota.Pendiente or EstadoCuota.PagadaParcial or EstadoCuota.Vencida && !VentaCancelada;
    }
    private sealed record CobroCtx(Guid VentaId, DateOnly Fecha, decimal ImporteUsd, MonedaCaja Moneda, decimal ImporteMoneda);

    private sealed class Contexto
    {
        public List<Partida> Existentes = [];
        public HashSet<Guid> Vinculados = [];
        public List<Mov> Movimientos = [];
        public List<VentaCtx> Ventas = [];
        public List<ClienteCtx> Clientes = [];
        public List<CuotaCtx> Cuotas = [];
        public HashSet<Guid> CuotasConPartida = [];
        public List<CobroCtx> Cobros = [];
        public Dictionary<string, string> Huellas = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Partida que propone una fila (una por moneda).</summary>
    private sealed class Propuesta
    {
        public required FilaInterpretada Fila;
        public required MontoFila Monto;
        public required string Clave;
        public string? ClaveAlternativa;
        public Guid? VentaId, ClienteId;
        public CuotaCtx? Cuota;
        public string? MotivoCuota;
        public bool CuotaAmbigua;
        public Mov? CobradoEnCaja;
        public List<Mov> Candidatos = [];
    }

    // ── Analizar / importar ───────────────────────────────────────────────────

    public static async Task<ReporteImportacion> Ejecutar(AppDbContext db, ClaimsPrincipal user, LecturaPlanilla lectura, string archivo,
        bool aplicar, DateOnly hoy, CancellationToken ct, bool guardarFueraDeCaja = false)
    {
        var sucursalId = user.SucursalId() ?? throw new InvalidOperationException("Sin sucursal activa.");
        var defectosBase = new List<DefectoPlanilla>(lectura.Defectos);
        foreach (var h in lectura.Hojas) defectosBase.AddRange(h.Defectos);
        var interpretadas = new List<FilaInterpretada>();
        foreach (var h in lectura.Hojas.Where(h => h.Importable))
            foreach (var f in h.Filas) interpretadas.Add(PlanillaInterpretacion.Interpretar(h.Spec!, f, defectosBase));

        var desde = new DateOnly(hoy.Year, hoy.Month, 1);
        var hasta = hoy.AddDays(180);
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            var defectos = new List<DefectoPlanilla>(defectosBase);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await Bloquear(db, sucursalId, ct);
            var ctx = await CargarContexto(db, user, sucursalId, interpretadas, ct);
            var antes = await Efecto(db, user, sucursalId, desde, hasta, hoy, ct);

            var (filas, creadas, actualizadas, usadas) = Planificar(db, sucursalId, interpretadas, ctx, defectos, guardarFueraDeCaja);
            await db.SaveChangesAsync(ct);
            var despues = await Efecto(db, user, sucursalId, desde, hasta, hoy, ct);

            var huerfanas = ctx.Existentes.Where(p => !usadas.Contains(p.Id)).Select(p => new PartidaHuerfana(p.Id, p.ExternalKey!)).ToList();
            var reporte = ArmarReporte(archivo, aplicar, lectura, interpretadas, filas, defectos, huerfanas,
                new EfectoFlujo(desde, hasta, hoy, antes.Ars, despues.Ars, antes.Usd, despues.Usd),
                aplicar ? creadas.Select(p => p.Id).ToList() : [], aplicar ? actualizadas.Select(p => p.Id).ToList() : [], guardarFueraDeCaja);

            if (!aplicar) { await tx.RollbackAsync(ct); db.ChangeTracker.Clear(); return reporte; }

            // Huellas: las de lo que escribió esta importación; para el resto, la que ya tenían (una partida editada
            // a mano sigue marcada como editada aunque esta importación no la toque).
            var escritas = creadas.Concat(actualizadas).Select(p => p.Id).ToHashSet();
            var huellas = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in ctx.Existentes.Concat(creadas).DistinctBy(p => p.Id))
            {
                if (escritas.Contains(p.Id)) huellas[p.ExternalKey!] = Huella(p);
                else if (ctx.Huellas.TryGetValue(p.ExternalKey!, out var h)) huellas[p.ExternalKey!] = h;
            }
            Auditar(db, user, sucursalId, AccionImportar, archivo, new { archivo, resumen = reporte.Resumen, guardarFueraDeCaja, huellas });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return reporte;
        });
    }

    public static async Task<ResultadoDeshacer> Deshacer(AppDbContext db, ClaimsPrincipal user, CancellationToken ct)
    {
        var sucursalId = user.SucursalId() ?? throw new InvalidOperationException("Sin sucursal activa.");
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await Bloquear(db, sucursalId, ct);
            var partidas = await db.Partidas.WhereVisibleParaUsuario(user)
                .Where(p => p.ExternalKey != null && p.ExternalKey.StartsWith(PrefijoClave)).ToListAsync(ct);
            var desconciliadas = 0;
            foreach (var p in partidas.Where(p => p.MovimientoCajaId is not null))
            {
                p.MovimientoCajaId = null; p.FechaReal = null; p.Estado = EstadoPartida.Pendiente; desconciliadas++;
            }
            if (desconciliadas > 0) await db.SaveChangesAsync(ct);
            db.Partidas.RemoveRange(partidas);
            Auditar(db, user, sucursalId, AccionDeshacer, "planilla",
                new { eliminadas = partidas.Count, desconciliadas, huellas = new Dictionary<string, string>() });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return new ResultadoDeshacer(partidas.Count, desconciliadas);
        });
    }

    /// <summary>Una importación (o deshacer) por sucursal a la vez.</summary>
    private static Task Bloquear(AppDbContext db, Guid sucursalId, CancellationToken ct)
    {
        var clave = BitConverter.ToInt64(sucursalId.ToByteArray(), 0) ^ 0x506C616E696C6CL; // "Planill"
        return db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({clave})", ct);
    }

    private static void Auditar(AppDbContext db, ClaimsPrincipal user, Guid sucursalId, string accion, string archivo, object detalle)
    {
        var usuario = user.FindFirstValue("usuario") ?? user.Identity?.Name ?? "sistema";
        db.RegistrosAuditoria.Add(new RegistroAuditoria
        {
            SucursalId = sucursalId, FechaHora = DateTimeOffset.UtcNow,
            UsuarioId = Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null,
            Usuario = usuario, Modulo = "Contabilidad", Accion = accion, Entidad = EntidadAuditoria,
            EntidadId = archivo.Length > 200 ? archivo[..200] : archivo,
            DetalleJson = JsonSerializer.Serialize(detalle)
        });
    }

    // ── Contexto ──────────────────────────────────────────────────────────────

    private static async Task<Contexto> CargarContexto(AppDbContext db, ClaimsPrincipal user, Guid sucursalId,
        List<FilaInterpretada> filas, CancellationToken ct)
    {
        var ctx = new Contexto
        {
            Existentes = await db.Partidas.WhereVisibleParaUsuario(user)
                .Where(p => p.ExternalKey != null && p.ExternalKey.StartsWith(PrefijoClave)).ToListAsync(ct),
            Vinculados = (await db.Partidas.AsNoTracking().WhereVisibleParaUsuario(user).Where(p => p.MovimientoCajaId != null)
                .Select(p => p.MovimientoCajaId!.Value).ToListAsync(ct)).ToHashSet()
        };
        var fechas = filas.Where(f => f.Fecha is not null).Select(f => f.Fecha!.Value).ToList();
        if (fechas.Count > 0)
        {
            var desde = FlujoDiarioService.InicioDia(fechas.Min().AddDays(-PartidaRules.DiasCandidatos));
            var hasta = FlujoDiarioService.InicioDia(fechas.Max().AddDays(PartidaRules.DiasCandidatos + 1));
            var movs = await db.MovimientosCaja.AsNoTracking().WhereVisibleParaUsuario(user)
                .Where(m => m.Fecha >= desde && m.Fecha < hasta)
                .Select(m => new
                {
                    m.Id, m.Fecha, Moneda = m.CuentaCaja!.Moneda, m.Tipo, m.ImporteMonedaCobro, m.VentaId, m.CuotaId, m.CobroVentaId, m.TransferenciaCajaId,
                    VentaCuota = db.Cuotas.Where(c => c.Id == m.CuotaId).Select(c => (Guid?)c.VentaId).FirstOrDefault(),
                    VentaCobro = db.CobrosVenta.Where(c => c.Id == m.CobroVentaId).Select(c => (Guid?)c.VentaId).FirstOrDefault()
                }).ToListAsync(ct);
            ctx.Movimientos = movs.Select(m => new Mov(m.Id, FlujoDiarioService.DiaArgentino(m.Fecha), m.Moneda, m.Tipo, m.ImporteMonedaCobro,
                m.VentaId ?? m.VentaCuota ?? m.VentaCobro, m.VentaId != null || m.CuotaId != null || m.CobroVentaId != null, m.TransferenciaCajaId != null)).ToList();
        }
        if (filas.Any(f => f.Spec.EsCobro))
        {
            ctx.Ventas = (await db.Ventas.AsNoTracking().WhereVisibleParaUsuario(user)
                .Select(v => new { v.Id, v.ClienteId, v.FechaVenta, v.PrecioTotal, v.MontoEntrega, v.MonedaEntrega, v.Estado }).ToListAsync(ct))
                .Select(v => new VentaCtx(v.Id, v.ClienteId, v.FechaVenta, v.PrecioTotal, v.MontoEntrega, v.MonedaEntrega, v.Estado == EstadoVenta.Cancelada)).ToList();
            ctx.Clientes = (await db.Clientes.AsNoTracking().WhereVisibleParaUsuario(user)
                .Select(c => new { c.Id, c.Nombre, c.Apellido, c.RazonSocial }).ToListAsync(ct))
                .Select(c => new ClienteCtx(c.Id, PlanillaHojas.Palabras($"{c.Nombre} {c.Apellido}"), PlanillaHojas.Palabras(c.RazonSocial))).ToList();
            ctx.Cuotas = (await db.Cuotas.AsNoTracking().WhereVisibleParaUsuario(user)
                .Select(c => new { c.Id, c.VentaId, c.ClienteId, c.Numero, c.FechaVencimiento, c.FechaPago, c.ImportePactado, c.ImportePagado, c.Estado, Cancelada = c.Venta.Estado == EstadoVenta.Cancelada })
                .ToListAsync(ct))
                .Select(c => new CuotaCtx(c.Id, c.VentaId, c.ClienteId, c.Numero, c.FechaVencimiento, c.FechaPago, c.ImportePactado, c.ImportePagado, c.Estado, c.Cancelada)).ToList();
            ctx.CuotasConPartida = (await db.Partidas.AsNoTracking().WhereVisibleParaUsuario(user)
                .Where(p => p.CuotaId != null && p.Rubro == RubroPartida.CobroVenta && p.Estado != EstadoPartida.Anulada)
                .Select(p => p.CuotaId!.Value).ToListAsync(ct)).ToHashSet();
            ctx.Cobros = await db.CobrosVenta.AsNoTracking().WhereVisibleParaUsuario(user).Where(c => !c.Anulado)
                .Select(c => new CobroCtx(c.VentaId, c.FechaCobro, c.ImporteUsd, c.MonedaCobro, c.ImporteMonedaCobro)).ToListAsync(ct);
        }
        var ultima = await db.RegistrosAuditoria.AsNoTracking()
            .Where(a => a.SucursalId == sucursalId && a.Modulo == "Contabilidad" && a.Entidad == EntidadAuditoria)
            .OrderByDescending(a => a.Id).Select(a => a.DetalleJson).FirstOrDefaultAsync(ct);
        if (ultima is not null)
            try
            {
                if (JsonNode.Parse(ultima)?["huellas"] is JsonObject huellas)
                    foreach (var (k, v) in huellas) if (v?.GetValue<string>() is { } s) ctx.Huellas[k] = s;
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { /* sin huellas: todo cuenta como editado */ }
        return ctx;
    }

    private static async Task<(EfectoMoneda Ars, EfectoMoneda Usd)> Efecto(AppDbContext db, ClaimsPrincipal user, Guid sucursalId,
        DateOnly desde, DateOnly hasta, DateOnly hoy, CancellationToken ct)
    {
        var (r, _) = await FlujoDiarioService.Calcular(db, user, sucursalId, desde, hasta, false, hoy, ct);
        static EfectoMoneda M(IndicadoresMoneda i) => new(i.SaldoHoy, i.SaldoMinimo, i.FechaSaldoMinimo, i.DiasSinCaja,
            i.Vencido.Cantidad, i.Vencido.Ingresos, i.Vencido.Egresos);
        return (M(r.Ars), M(r.Usd));
    }

    // ── Plan ──────────────────────────────────────────────────────────────────

    public static string Clave(string hoja, int fila, MonedaCaja? moneda = null) =>
        moneda is null ? $"{PrefijoClave}{hoja}:{fila}" : $"{PrefijoClave}{hoja}:{fila}:{moneda}";

    private static (List<FilaReporte> Filas, List<Partida> Creadas, List<Partida> Actualizadas, HashSet<Guid> Usadas) Planificar(
        AppDbContext db, Guid sucursalId, List<FilaInterpretada> filas, Contexto ctx, List<DefectoPlanilla> defectos, bool guardarFueraDeCaja)
    {
        var porClave = ctx.Existentes.ToDictionary(p => p.ExternalKey!, StringComparer.OrdinalIgnoreCase);
        var reporte = new List<FilaReporte>();
        var creadas = new List<Partida>();
        var actualizadas = new List<Partida>();
        var usadas = new HashSet<Guid>();
        var cuotasReclamadas = new HashSet<Guid>();

        // 1) Propuestas: una por moneda; vínculo a venta, cuota y candidatos de Caja.
        var propuestas = new List<Propuesta>();
        foreach (var f in filas.Where(f => !f.Vacia))
        {
            var dos = f.Montos.Count > 1;
            if (f.Omitida is not null || f.Montos.Count == 0)
            {
                foreach (var k in new[] { Clave(f.Hoja, f.Fila), Clave(f.Hoja, f.Fila, MonedaCaja.ARS), Clave(f.Hoja, f.Fila, MonedaCaja.USD) })
                    if (porClave.TryGetValue(k, out var e)) usadas.Add(e.Id);
                reporte.Add(Fila(f, Clave(f.Hoja, f.Fila), DestinoFila.Omitida, f.Montos.FirstOrDefault(), f.Omitida ?? "La fila no tiene importe."));
                continue;
            }
            foreach (var m in f.Montos)
            {
                var p = new Propuesta
                {
                    Fila = f, Monto = m,
                    Clave = dos ? Clave(f.Hoja, f.Fila, m.Moneda) : Clave(f.Hoja, f.Fila),
                    ClaveAlternativa = dos ? Clave(f.Hoja, f.Fila) : Clave(f.Hoja, f.Fila, m.Moneda)
                };
                if (f.Spec.EsCobro) VincularCobro(p, ctx, cuotasReclamadas, defectos);
                if (f.Estado == EstadoFila.Hecho) p.Candidatos = Candidatos(p, ctx);
                propuestas.Add(p);
            }
        }
        // Un movimiento que sirve para más de una fila no se asigna a ninguna (ambiguo).
        var reclamos = propuestas.SelectMany(p => p.Candidatos.Select(c => c.Id)).GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());

        // 2) Destino de cada propuesta.
        foreach (var p in propuestas)
        {
            var f = p.Fila;
            var existente = porClave.GetValueOrDefault(p.Clave)
                ?? (porClave.GetValueOrDefault(p.ClaveAlternativa!) is { } alt && alt.Moneda == p.Monto.Moneda && !usadas.Contains(alt.Id) ? alt : null);
            if (existente is not null) usadas.Add(existente.Id);
            var revisar = f.Spec.EsCobro && p.VentaId is null;

            if (f.Spec.SoloPendientes && f.Estado != EstadoFila.Pendiente)
            {
                // Una proyectada que ya se había importado y ahora está cerrada o anulada deja de sumar: se anula
                // (si nadie la tocó). Si nunca se importó, no se importa.
                var tocable = existente is { MovimientoCajaId: null, Estado: EstadoPartida.Pendiente }
                    && ctx.Huellas.TryGetValue(existente.ExternalKey!, out var h0) && h0 == Huella(existente);
                if (tocable)
                {
                    existente!.Estado = EstadoPartida.Anulada;
                    actualizadas.Add(existente);
                    reporte.Add(Fila(p, DestinoFila.Anulada, $"Venta proyectada {f.EstadoTexto?.ToLowerInvariant()}: se anula la partida importada.", existente));
                }
                else
                    reporte.Add(Fila(p, DestinoFila.NoSeImporta, $"Venta proyectada {f.EstadoTexto?.ToLowerInvariant()}: no se importa.", existente));
                continue;
            }

            var unico = p.Candidatos.Count == 1 && reclamos[p.Candidatos[0].Id] == 1 ? p.Candidatos[0] : null;
            var deseado = f.Estado switch { EstadoFila.Anulado => EstadoPartida.Anulada, EstadoFila.Hecho => EstadoPartida.Realizada, _ => EstadoPartida.Pendiente };

            if (existente is not null)
            {
                var conciliada = existente.MovimientoCajaId is not null;
                var editada = !ctx.Huellas.TryGetValue(existente.ExternalKey!, out var huella) || huella != Huella(existente);
                var molde = Molde(sucursalId, p, existente.ExternalKey!);
                if (conciliada || editada)
                {
                    var dif = Diferencias(existente, molde, deseado);
                    reporte.Add(dif.Count == 0
                        ? Fila(p, DestinoFila.YaImportada, null, existente)
                        : Fila(p, DestinoFila.Protegida, $"{(conciliada ? "Está conciliada con Caja" : "Se editó a mano")}: no se toca. Diferencia con la planilla: {string.Join("; ", dif)}.", existente));
                    continue;
                }
                if (deseado == EstadoPartida.Realizada)
                {
                    if (unico is null && existente.FueraDeCaja && existente.Estado == EstadoPartida.Realizada)
                    {
                        // Ya es un registro fuera de Caja (F-19): se mantiene al día con la planilla, sin conciliar.
                        molde.Estado = EstadoPartida.Realizada; molde.FueraDeCaja = true;
                        var difRegistro = Diferencias(existente, molde, deseado);
                        if (difRegistro.Count == 0) { reporte.Add(Fila(p, DestinoFila.YaImportada, null, existente)); continue; }
                        Copiar(molde, existente);
                        actualizadas.Add(existente);
                        reporte.Add(Fila(p, DestinoFila.Actualizada, $"Registro fuera de Caja. Cambió en la planilla: {string.Join("; ", difRegistro)}.", existente));
                        continue;
                    }
                    if (unico is null && guardarFueraDeCaja && p.Candidatos.Count == 0)
                    {
                        Copiar(molde, existente);
                        existente.Estado = EstadoPartida.Realizada; existente.FueraDeCaja = true;
                        actualizadas.Add(existente);
                        reporte.Add(Fila(p, DestinoFila.FueraDeCaja, "Ya estaba importada como pendiente; la planilla lo da por hecho sin movimiento de Caja: queda como registro fuera de Caja.", existente));
                        continue;
                    }
                    if (unico is null)
                    {
                        reporte.Add(Fila(p, p.Candidatos.Count == 0 ? DestinoFila.SinMovimiento : DestinoFila.Ambigua,
                            p.Candidatos.Count == 0 ? "La planilla lo da por hecho y no hay movimiento de Caja que coincida: la partida importada queda como estaba." : $"{p.Candidatos.Count} movimientos de Caja posibles (o el mismo sirve para otra fila): la partida queda como estaba.", existente));
                        continue;
                    }
                    Copiar(molde, existente);
                    Conciliar(existente, unico, ctx);
                    actualizadas.Add(existente);
                    reporte.Add(Fila(p, DestinoFila.Conciliada, "Ya estaba importada: se concilió con el movimiento de Caja.", existente));
                    continue;
                }
                molde.Estado = deseado;
                if (Diferencias(existente, molde, deseado).Count == 0) { reporte.Add(Fila(p, DestinoFila.YaImportada, null, existente)); continue; }
                var cambios = Diferencias(existente, molde, deseado);
                Copiar(molde, existente);
                existente.Estado = deseado;
                existente.FueraDeCaja = false; // volvió a pendiente (o se anuló) en la planilla: deja de ser un registro
                actualizadas.Add(existente);
                reporte.Add(Fila(p, deseado == EstadoPartida.Anulada ? DestinoFila.Anulada : DestinoFila.Actualizada, $"Cambió en la planilla: {string.Join("; ", cambios)}.", existente));
                continue;
            }

            // Fila nueva.
            if (deseado == EstadoPartida.Anulada)
            {
                var anulada = Crear(db, sucursalId, p, EstadoPartida.Anulada, creadas);
                reporte.Add(Fila(p, DestinoFila.Anulada, null, anulada));
            }
            else if (deseado == EstadoPartida.Pendiente)
            {
                if (p.Cuota is not null) { reporte.Add(Fila(p, DestinoFila.CubiertaPorCuota, p.MotivoCuota, null)); continue; }
                if (p.CuotaAmbigua) { reporte.Add(Fila(p, DestinoFila.Ambigua, p.MotivoCuota, null)); continue; }
                if (p.CobradoEnCaja is { } cobrado)
                {
                    reporte.Add(Fila(p, DestinoFila.CubiertaPorCobro, $"La planilla la da pendiente y ya está cobrada en Caja (movimiento del {cobrado.Dia:dd/MM/yyyy}).", null, cobrado.Id));
                    continue;
                }
                var pendiente = Crear(db, sucursalId, p, EstadoPartida.Pendiente, creadas);
                reporte.Add(Fila(p, DestinoFila.NuevaPendiente,
                    revisar ? "Cobro pendiente sin cuota ni venta que coincida: revisalo." : null, pendiente, revisar: revisar));
            }
            else if (unico is not null)
            {
                var realizada = Crear(db, sucursalId, p, EstadoPartida.Pendiente, creadas);
                Conciliar(realizada, unico, ctx);
                reporte.Add(Fila(p, DestinoFila.Conciliada, null, realizada));
            }
            else if (guardarFueraDeCaja && p.Candidatos.Count == 0)
            {
                // Opción "Guardar los hechos sin movimiento de Caja como registros fuera de Caja": no se crea movimiento.
                var registro = Crear(db, sucursalId, p, EstadoPartida.Realizada, creadas);
                registro.FueraDeCaja = true;
                reporte.Add(Fila(p, DestinoFila.FueraDeCaja, "La planilla lo da por hecho y no hay movimiento de Caja que coincida: queda como registro fuera de Caja (no suma al flujo).", registro));
            }
            else
                reporte.Add(Fila(p, p.Candidatos.Count == 0 ? DestinoFila.SinMovimiento : DestinoFila.Ambigua,
                    p.Candidatos.Count == 0 ? "La planilla lo da por hecho y no hay movimiento de Caja que coincida (misma moneda, tipo e importe, ±7 días)."
                        : $"{p.Candidatos.Count} movimientos de Caja posibles (o el mismo sirve para otra fila): conciliala a mano.", null));
        }
        return (reporte, creadas, actualizadas, usadas);
    }

    private static void Conciliar(Partida p, Mov m, Contexto ctx)
    {
        p.MovimientoCajaId = m.Id; p.FechaReal = m.Dia; p.Estado = EstadoPartida.Realizada; p.FueraDeCaja = false;
        ctx.Vinculados.Add(m.Id);
    }

    private static Partida Molde(Guid sucursalId, Propuesta p, string clave)
    {
        var f = p.Fila;
        var cotizacion = f.Cotizacion is { } tc ? Math.Round(tc, 4) : (decimal?)null;
        var importe = PartidaRules.Redondear(p.Monto.Importe);
        return new Partida
        {
            SucursalId = sucursalId, ExternalKey = clave, Rubro = f.Spec.Rubro, Tipo = PartidaRules.TipoDe(f.Spec.Rubro), Fecha = f.Fecha!.Value,
            Concepto = Recortar(f.Concepto, PartidaRules.MaxConcepto)!, Detalle = Recortar(f.Detalle, PartidaRules.MaxDetalle),
            Nota = Recortar(f.Nota, PartidaRules.MaxNota), Moneda = p.Monto.Moneda, Importe = importe, Cotizacion = cotizacion,
            ImporteUsd = PartidaRules.ImporteUsd(importe, p.Monto.Moneda, cotizacion),
            VentaId = p.VentaId, ClienteId = p.ClienteId, Estado = EstadoPartida.Pendiente,
            ImporteVenta = PartidaRules.AdmiteComision(f.Spec.Rubro) ? f.ImporteVenta : null,
            Comision = PartidaRules.AdmiteComision(f.Spec.Rubro) ? f.Comision : null
        };
    }

    private static Partida Crear(AppDbContext db, Guid sucursalId, Propuesta p, EstadoPartida estado, List<Partida> creadas)
    {
        var nueva = Molde(sucursalId, p, p.Clave);
        nueva.Estado = estado;
        db.Partidas.Add(nueva);
        creadas.Add(nueva);
        return nueva;
    }

    private static void Copiar(Partida desde, Partida hacia)
    {
        hacia.Rubro = desde.Rubro; hacia.Tipo = desde.Tipo; hacia.Fecha = desde.Fecha; hacia.Concepto = desde.Concepto; hacia.Detalle = desde.Detalle;
        hacia.Nota = desde.Nota; hacia.Moneda = desde.Moneda; hacia.Importe = desde.Importe; hacia.Cotizacion = desde.Cotizacion;
        hacia.ImporteUsd = desde.ImporteUsd; hacia.VentaId = desde.VentaId; hacia.ClienteId = desde.ClienteId;
        hacia.ImporteVenta = desde.ImporteVenta; hacia.Comision = desde.Comision;
    }

    private static List<string> Diferencias(Partida actual, Partida planilla, EstadoPartida deseado)
    {
        var d = new List<string>();
        var ar = FormatoArgentina.Cultura;
        string Usd(decimal? v) => v is null ? "—" : $"USD {v.Value.ToString("N2", ar)}";
        if (actual.Fecha != planilla.Fecha) d.Add($"fecha {actual.Fecha:dd/MM/yyyy} → {planilla.Fecha:dd/MM/yyyy}");
        if (actual.Moneda != planilla.Moneda || actual.Importe != planilla.Importe)
            d.Add($"importe {actual.Moneda} {actual.Importe.ToString("N2", ar)} → {planilla.Moneda} {planilla.Importe.ToString("N2", ar)}");
        if (actual.Rubro != planilla.Rubro) d.Add($"rubro {actual.Rubro} → {planilla.Rubro}");
        if (actual.Concepto != planilla.Concepto) d.Add("concepto");
        if (actual.Detalle != planilla.Detalle) d.Add("detalle");
        if (actual.Nota != planilla.Nota) d.Add("nota");
        if (actual.Cotizacion != planilla.Cotizacion) d.Add("TC");
        if (actual.VentaId != planilla.VentaId || actual.ClienteId != planilla.ClienteId) d.Add("venta o cliente");
        if (actual.ImporteVenta != planilla.ImporteVenta) d.Add($"importe de venta {Usd(actual.ImporteVenta)} → {Usd(planilla.ImporteVenta)}");
        if (actual.Comision != planilla.Comision) d.Add($"comisión {Usd(actual.Comision)} → {Usd(planilla.Comision)}");
        // Realizada sin movimiento cuenta como pendiente, salvo un registro fuera de Caja (F-19), que es un hecho.
        var estadoActual = actual.Estado == EstadoPartida.Realizada && actual.MovimientoCajaId is null && !actual.FueraDeCaja ? EstadoPartida.Pendiente : actual.Estado;
        if (estadoActual != deseado) d.Add($"estado {actual.Estado} → {deseado}");
        return d;
    }

    private static string? Recortar(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..(max - 1)] + "…";

    /// <summary>Huella de lo que el importador escribe en una partida: si cambia, alguien la editó.</summary>
    public static string Huella(Partida p)
    {
        var inv = CultureInfo.InvariantCulture;
        var texto = string.Join('|', p.Rubro, p.Fecha.ToString("yyyy-MM-dd", inv), p.Concepto, p.Detalle, p.Nota, p.Moneda,
            p.Importe.ToString("0.00", inv), p.Cotizacion?.ToString("0.####", inv), p.Estado, p.MovimientoCajaId, p.VentaId, p.CuotaId, p.ClienteId);
        // Fase 3a: importe de venta y comisión entran a la huella solo si tienen valor, así las partidas importadas antes
        // (sin esos datos) conservan su huella y no pasan a contar como editadas a mano.
        if (p.ImporteVenta is not null || p.Comision is not null)
            texto += $"|{p.ImporteVenta?.ToString("0.00", inv)}|{p.Comision?.ToString("0.00", inv)}";
        // Fase 3b: igual con la marca de registro fuera de Caja (las partidas sin la marca conservan su huella).
        if (p.FueraDeCaja) texto += "|fuera";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(texto)))[..16];
    }

    // ── Vínculos ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Venta: (1) código "Venta XXXXXXXX" en la nota; (2) cliente (sin tildes ni mayúsculas, nombre y apellido en
    /// cualquier orden) + importe + fecha cercana. Solo se acepta un resultado único.
    /// Pendiente: si coincide con una cuota con saldo (misma venta o cliente, importe al centavo, vencimiento ±3 días)
    /// no se crea partida. Pendiente ya cobrada en Caja: tampoco.
    /// </summary>
    private static void VincularCobro(Propuesta p, Contexto ctx, HashSet<Guid> cuotasReclamadas, List<DefectoPlanilla> defectos)
    {
        var f = p.Fila;
        var fecha = f.Fecha!.Value;
        VentaCtx? venta = null;
        if (f.CodigoVenta is { } codigo)
        {
            var porCodigo = ctx.Ventas.Where(v => v.Id.ToString("N").StartsWith(codigo, StringComparison.OrdinalIgnoreCase)).ToList();
            if (porCodigo.Count == 1) venta = porCodigo[0];
            else if (porCodigo.Count == 0)
                defectos.Add(new DefectoPlanilla(f.Hoja, f.Fila, null, "Código de venta inexistente", $"La nota menciona la venta {codigo.ToUpperInvariant()} y no existe en la sucursal."));
        }
        var clientes = new List<ClienteCtx>();
        var palabras = PlanillaHojas.Palabras(f.Cliente);
        if (venta is null && palabras.Count > 0)
            clientes = ctx.Clientes.Where(c => c.Nombre.SetEquals(palabras) || c.RazonSocial.Count > 0 && c.RazonSocial.SetEquals(palabras)).ToList();
        if (venta is null && clientes.Count == 1)
        {
            var cliente = clientes[0].Id;
            var porImporte = ctx.Ventas.Where(v => v.ClienteId == cliente && !v.Cancelada && Eventos(v, ctx, p.Monto.Moneda)
                .Any(e => Math.Abs(e.Importe - p.Monto.Importe) <= ToleranciaCuota && Math.Abs(e.Fecha.DayNumber - fecha.DayNumber) <= PartidaRules.DiasCandidatos)).ToList();
            if (porImporte.Count == 1) venta = porImporte[0];
            p.ClienteId = cliente;
        }
        if (venta is not null) { p.VentaId = venta.Id; p.ClienteId = venta.ClienteId; }

        if (f.Estado != EstadoFila.Pendiente) return;
        if (p.Monto.Moneda == MonedaCaja.USD && (p.VentaId ?? p.ClienteId) is not null)
        {
            var cuotas = ctx.Cuotas.Where(c => c.ConSaldo && !ctx.CuotasConPartida.Contains(c.Id) && !cuotasReclamadas.Contains(c.Id)
                && (p.VentaId is { } v ? c.VentaId == v : c.ClienteId == p.ClienteId)
                && Math.Abs(c.Saldo - p.Monto.Importe) <= ToleranciaCuota && Math.Abs(c.Vencimiento.DayNumber - fecha.DayNumber) <= DiasCuota).ToList();
            if (cuotas.Count > 1 && f.NumeroCuota is { } n && cuotas.Count(c => c.Numero == n) == 1) cuotas = cuotas.Where(c => c.Numero == n).ToList();
            if (cuotas.Count == 1)
            {
                p.Cuota = cuotas[0]; cuotasReclamadas.Add(cuotas[0].Id);
                p.VentaId = cuotas[0].VentaId; p.ClienteId = cuotas[0].ClienteId;
                p.MotivoCuota = $"Ya cubierta por la cuota N° {cuotas[0].Numero} (vence el {cuotas[0].Vencimiento:dd/MM/yyyy}): la cuota ya suma en el flujo.";
                return;
            }
            if (cuotas.Count > 1) { p.CuotaAmbigua = true; p.MotivoCuota = $"{cuotas.Count} cuotas posibles: revisala a mano."; return; }
        }
        if (p.VentaId is { } venta2)
            p.CobradoEnCaja = ctx.Movimientos.FirstOrDefault(m => m.VentaRelacionada == venta2 && m.Tipo == TipoMovimiento.Ingreso && m.Moneda == p.Monto.Moneda
                && m.Importe == p.Monto.Importe && Math.Abs(m.Dia.DayNumber - fecha.DayNumber) <= PartidaRules.DiasCandidatos && !ctx.Vinculados.Contains(m.Id));
    }

    /// <summary>Fechas e importes conocidos de una venta, en la moneda pedida (para vincular por cliente + importe + fecha).</summary>
    private static IEnumerable<(DateOnly Fecha, decimal Importe)> Eventos(VentaCtx v, Contexto ctx, MonedaCaja moneda)
    {
        if (moneda == MonedaCaja.USD)
        {
            yield return (v.Fecha, v.PrecioTotal);
            foreach (var c in ctx.Cuotas.Where(c => c.VentaId == v.Id))
            {
                yield return (c.Vencimiento, c.Pactado);
                if (c.FechaPago is { } pago) yield return (pago, c.Pagado);
            }
        }
        if (v.MontoEntrega > 0 && v.MonedaEntrega == moneda) yield return (v.Fecha, v.MontoEntrega);
        foreach (var c in ctx.Cobros.Where(c => c.VentaId == v.Id))
            yield return (c.Fecha, moneda == MonedaCaja.USD && c.Moneda == MonedaCaja.USD ? c.ImporteUsd : c.Moneda == moneda ? c.ImporteMoneda : -1);
    }

    /// <summary>
    /// Movimientos de Caja que pueden respaldar un hecho: misma moneda, tipo coherente, mismo importe, ±7 días, que no
    /// sean transferencias ni estén ya conciliados. Los cobros solo se concilian con movimientos de su venta (si se
    /// identificó); los demás rubros nunca con movimientos de ventas, cuotas o cobros.
    /// </summary>
    private static List<Mov> Candidatos(Propuesta p, Contexto ctx)
    {
        var fecha = p.Fila.Fecha!.Value;
        var tipo = PartidaRules.MovimientoCoherente(PartidaRules.TipoDe(p.Fila.Spec.Rubro));
        var esCobro = p.Fila.Spec.Rubro is RubroPartida.CobroVenta;
        return ctx.Movimientos.Where(m => m.Moneda == p.Monto.Moneda && m.Tipo == tipo && m.Importe == PartidaRules.Redondear(p.Monto.Importe)
                && !m.EsTransferencia && Math.Abs(m.Dia.DayNumber - fecha.DayNumber) <= PartidaRules.DiasCandidatos && !ctx.Vinculados.Contains(m.Id)
                && (esCobro ? p.VentaId is null || m.VentaRelacionada == p.VentaId : !m.EsDeVenta))
            .OrderBy(m => Math.Abs(m.Dia.DayNumber - fecha.DayNumber)).ToList();
    }

    // ── Reporte ───────────────────────────────────────────────────────────────

    private static FilaReporte Fila(FilaInterpretada f, string clave, DestinoFila destino, MontoFila? monto, string? motivo) =>
        new FilaReporte(f.Hoja, f.Fila, clave, destino, f.Spec.Rubro, monto?.Moneda, monto?.Importe, f.Fecha, f.Concepto, f.Detalle, f.EstadoTexto, motivo,
            false, null, null, null, null, f.NumeroCuota, null) with { ImporteEntrada = Entrada(f, monto), Observacion = Observar(f, monto) };

    private static FilaReporte Fila(Propuesta p, DestinoFila destino, string? motivo, Partida? partida, Guid? movimiento = null, bool revisar = false) =>
        new(p.Fila.Hoja, p.Fila.Fila, p.Clave, destino, p.Fila.Spec.Rubro, p.Monto.Moneda, PartidaRules.Redondear(p.Monto.Importe), p.Fila.Fecha,
            p.Fila.Concepto, p.Fila.Detalle, p.Fila.EstadoTexto, motivo, revisar,
            partida?.Id, movimiento ?? partida?.MovimientoCajaId, p.VentaId, p.Cuota?.Id, p.Cuota?.Numero ?? p.Fila.NumeroCuota, p.ClienteId)
        { ImporteEntrada = Entrada(p.Fila, p.Monto), Observacion = Observar(p.Fila, p.Monto) };

    /// <summary>Lo que dan las columnas de entrada para esa moneda (informativo; la partida usa el total).</summary>
    private static decimal? Entrada(FilaInterpretada f, MontoFila? monto) =>
        monto is null || f.MontosEntrada is null ? null : PartidaRules.Redondear(f.MontosEntrada.Where(m => m.Moneda == monto.Moneda).Sum(m => m.Importe));

    private static string? Observar(FilaInterpretada f, MontoFila? monto)
    {
        if (Entrada(f, monto) is not { } e || monto is null || Math.Abs(e - monto.Importe) <= 0.01m) return null;
        return PlanillaInterpretacion.Observacion(f.Spec, f.Estado, f.Spec.EsCobro || f.Spec.SoloPendientes ? "venta" : "importe", e, monto.Importe, monto.Moneda);
    }

    private static ReporteImportacion ArmarReporte(string archivo, bool aplicado, LecturaPlanilla lectura, List<FilaInterpretada> interpretadas,
        List<FilaReporte> filas, List<DefectoPlanilla> defectos, List<PartidaHuerfana> huerfanas, EfectoFlujo efecto, List<Guid> creadas, List<Guid> actualizadas,
        bool guardarFueraDeCaja = false)
    {
        var hojas = lectura.Hojas.Select(h =>
        {
            if (!h.Importable) return new HojaReporte(h.Nombre, false, h.ProblemasEncabezado, 0, 0, new Dictionary<string, int>(), null, null);
            var propias = interpretadas.Where(f => f.Hoja == h.Spec!.Nombre).ToList();
            var conDatos = propias.Where(f => !f.Vacia).ToList();
            var conteos = Enum.GetValues<DestinoFila>().ToDictionary(d => d.ToString(), d => filas.Count(x => x.Hoja == h.Spec!.Nombre && x.Destino == d));
            TotalMoneda Total(MonedaCaja moneda, decimal planilla)
            {
                var calculado = PartidaRules.Redondear(conDatos.SelectMany(f => f.Montos).Where(m => m.Moneda == moneda).Sum(m => m.Importe));
                var entrada = PartidaRules.Redondear(conDatos.SelectMany(f => f.MontosEntrada ?? f.Montos).Where(m => m.Moneda == moneda).Sum(m => m.Importe));
                return new TotalMoneda(calculado, planilla, PartidaRules.Redondear(calculado - planilla), entrada);
            }
            return new HojaReporte(h.Nombre, true, [], conDatos.Count, propias.Count - conDatos.Count, conteos,
                Total(MonedaCaja.ARS, h.TotalArsPlanilla), Total(MonedaCaja.USD, h.TotalUsdPlanilla));
        }).ToList();

        // Fila con partida (existente o que esta corrida crea): ahí queda guardada la comisión.
        static bool TienePartida(FilaReporte x) => x.PartidaId is not null && x.Destino is not (DestinoFila.NoSeImporta or DestinoFila.SinMovimiento
            or DestinoFila.Ambigua or DestinoFila.Omitida or DestinoFila.CubiertaPorCuota or DestinoFila.CubiertaPorCobro);
        // Partida que ya está en la base (al analizar, las que se crearían todavía no existen): se puede unir como cambio.
        bool Guardada(FilaReporte x) => x.PartidaId is not null
            && (aplicado ? TienePartida(x) : x.Destino is DestinoFila.YaImportada or DestinoFila.Actualizada or DestinoFila.Protegida);
        Guid? PartidaGuardada(string hoja, int fila, MonedaCaja moneda) =>
            filas.FirstOrDefault(x => x.Hoja == hoja && x.Fila == fila && x.Moneda == moneda && Guardada(x))?.PartidaId;

        // Posibles pares de cambio de moneda: pesos que entran por Financiamiento y dólares que salen por Salidas
        // bancarias el mismo día, con importes compatibles con el TC. Solo se sugieren: no se fusiona nada.
        var pares = new List<ParCambio>();
        var validas = interpretadas.Where(f => !f.Vacia && f.Omitida is null && f.Fecha is not null).ToList();
        foreach (var fin in validas.Where(f => f.Spec.Rubro == RubroPartida.Financiamiento))
            foreach (var ars in fin.Montos.Where(m => m.Moneda == MonedaCaja.ARS))
                foreach (var sal in validas.Where(s => s.Spec.Rubro == RubroPartida.SalidaBancaria && s.Fecha == fin.Fecha))
                    foreach (var usd in sal.Montos.Where(m => m.Moneda == MonedaCaja.USD))
                    {
                        var tc = fin.Cotizacion ?? sal.Cotizacion;
                        var compatible = tc is { } t && Math.Abs(usd.Importe * t - ars.Importe) <= ars.Importe * ToleranciaParCambio
                            || fin.ImporteUsdInformado > 0 && Math.Abs(fin.ImporteUsdInformado - usd.Importe) <= 0.01m;
                        if (compatible) pares.Add(new ParCambio(fin.Fecha!.Value, fin.Fila, sal.Fila, ars.Importe, usd.Importe, tc,
                            PartidaGuardada(fin.Hoja, fin.Fila, MonedaCaja.ARS), PartidaGuardada(sal.Hoja, sal.Fila, MonedaCaja.USD)));
                    }

        // Comisión guardada: al importar, la fila tiene partida que se creó o actualizó (una protegida no se toca);
        // al analizar, solo si la partida ya la tiene igual (YaImportada).
        var comisiones = interpretadas.Where(f => f.Comision is not null && !f.Vacia)
            .Select(f => new ComisionReporte(f.Hoja, f.Fila, f.Concepto, f.Comision!.Value, f.ImporteVenta,
                filas.Any(x => x.Hoja == f.Hoja && x.Fila == f.Fila && (aplicado ? TienePartida(x) && x.Destino != DestinoFila.Protegida : x.Destino == DestinoFila.YaImportada)))).ToList();

        var resumen = Enum.GetValues<DestinoFila>().ToDictionary(d => d.ToString(), d => filas.Count(x => x.Destino == d));
        resumen["Revisar"] = filas.Count(x => x.Revisar);
        resumen["Defectos"] = defectos.Count;
        resumen["ParesCambio"] = pares.Count;
        resumen["YaNoEstanEnLaPlanilla"] = huerfanas.Count;
        // Registros fuera de Caja que deja la corrida (F-19): cuántos y por cuánto, por hoja, rubro y moneda.
        var fueraDeCaja = filas.Where(x => x.Destino == DestinoFila.FueraDeCaja && x.Moneda is not null)
            .GroupBy(x => new { x.Hoja, x.Rubro, Moneda = x.Moneda!.Value })
            .Select(g => new TotalFueraDeCaja(g.Key.Hoja, g.Key.Rubro, g.Key.Moneda, g.Count(), g.Sum(x => x.Importe ?? 0)))
            .OrderBy(x => x.Hoja).ThenBy(x => x.Moneda).ToList();
        return new ReporteImportacion(archivo, DateTimeOffset.UtcNow, aplicado, hojas, filas, defectos, pares, comisiones, huerfanas, efecto,
            resumen, creadas, actualizadas, guardarFueraDeCaja, fueraDeCaja);
    }

    // ── CSV ───────────────────────────────────────────────────────────────────

    /// <summary>Texto seguro para Excel (ver <see cref="CsvSeguro.Neutralizar"/>, compartido con la exportación de partidas).</summary>
    public static string Neutralizar(string? valor) => CsvSeguro.Neutralizar(valor);

    /// <summary>CSV en formato argentino (";" y coma decimal, fechas dd/MM/aaaa, UTF-8 con BOM).</summary>
    public static byte[] Csv(ReporteImportacion r)
    {
        var ar = FormatoArgentina.Cultura;
        static string T(string? v) => $"\"{Neutralizar(v).Replace("\"", "\"\"")}\"";
        string N(decimal? v) => v?.ToString("N2", ar) ?? "";
        static string F(DateOnly? f) => f?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? "";
        var sb = new StringBuilder();
        sb.Append("Hoja;Fila;Destino;Rubro;Moneda;Importe;Importe de entrada;Diferencia con la entrada;Fecha;Concepto;Detalle;Estado en la planilla;Motivo;Revisar;Cuota\r\n");
        foreach (var x in r.Filas)
            sb.Append(string.Join(';', T(x.Hoja), x.Fila, x.Destino, x.Rubro, x.Moneda, N(x.Importe), N(x.ImporteEntrada), T(x.Observacion), F(x.Fecha), T(x.Concepto), T(x.Detalle),
                T(x.EstadoPlanilla), T(x.Motivo), x.Revisar ? "Sí" : "", x.CuotaNumero)).Append("\r\n");
        sb.Append("\r\nDefectos de la planilla\r\nHoja;Fila;Columna;Tipo;Detalle\r\n");
        foreach (var d in r.Defectos)
            sb.Append(string.Join(';', T(d.Hoja), d.Fila, T(d.Columna), T(d.Tipo), T(d.Mensaje))).Append("\r\n");
        sb.Append("\r\nControl de totales\r\nHoja;Moneda;Importado;Planilla;Diferencia;Entrada (informativo)\r\n");
        foreach (var h in r.Hojas.Where(h => h.Importable))
            foreach (var (m, t) in new[] { ("ARS", h.Ars!), ("USD", h.Usd!) })
                sb.Append(string.Join(';', T(h.Nombre), m, N(t.Calculado), N(t.Planilla), N(t.Diferencia), N(t.Entrada))).Append("\r\n");
        if (r.ParesCambio.Count > 0)
        {
            sb.Append("\r\nPosibles cambios de moneda (Financiamiento ARS + Salidas bancarias USD)\r\nFecha;Fila Financiamiento;Fila Salidas bancarias;ARS;USD;TC\r\n");
            foreach (var p in r.ParesCambio)
                sb.Append(string.Join(';', F(p.Fecha), p.FilaFinanciamiento, p.FilaSalidaBancaria, N(p.Ars), N(p.Usd), p.Cotizacion?.ToString("N2", ar))).Append("\r\n");
        }
        if (r.Comisiones.Count > 0)
        {
            sb.Append("\r\nComisiones en USD (importe de venta − importe pagado; se guardan en la partida del cobro)\r\nHoja;Fila;Concepto;Importe de venta;Comisión;Guardada\r\n");
            foreach (var c in r.Comisiones)
                sb.Append(string.Join(';', T(c.Hoja), c.Fila, T(c.Concepto), N(c.ImporteVenta), N(c.Importe), c.Guardada ? "Sí" : "No")).Append("\r\n");
        }
        if (r.FueraDeCaja is { Count: > 0 } fuera)
        {
            sb.Append("\r\nRegistros fuera de Caja (hechos sin movimiento de Caja; no suman al flujo)\r\nHoja;Rubro;Moneda;Cantidad;Total\r\n");
            foreach (var x in fuera) sb.Append(string.Join(';', T(x.Hoja), x.Rubro, x.Moneda, x.Cantidad, N(x.Total))).Append("\r\n");
        }
        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())];
    }
}
