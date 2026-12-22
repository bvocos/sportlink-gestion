using System.Security.Claims;
using Api.Features.Auth;
using Api.Shared.Common;
using Api.Shared.Database;
using Microsoft.EntityFrameworkCore;

namespace Api.Features.Contabilidad;

/// <param name="Modo">"analizar" (no escribe), "aplicar" o "deshacer".</param>
public record MigrarGastosRequest(string? Modo, bool Confirmo);

public sealed record GastoRaro(Guid GastoId, DateOnly Fecha, decimal Importe, string Motivo);
public sealed record TotalGastos(int Cantidad, decimal Total);
/// <param name="PosiblesCoincidencias">Gastos a migrar con algún retiro de Caja del mismo importe (USD) a ±3 días: solo una sugerencia para conciliar.</param>
public sealed record ReporteMigracionGastos(string Modo, bool Aplicado, TotalGastos AMigrar, TotalGastos YaMigrados, IReadOnlyList<GastoRaro> Raros,
    int PosiblesCoincidencias, int Creadas, int Eliminadas, int Desconciliadas);

/// <summary>
/// Gastos → Partidas (Fase 3b). Acción manual, nunca en el arranque: cada Gasto de la sucursal activa genera una partida
/// Gastos operativos, en USD (el módulo Gastos vale todo en dólares), Realizada y fuera de Caja (F-19), con ExternalKey
/// "gasto:{GastoId}" (idempotente). Los Gasto originales no se tocan. "Deshacer" borra solo las partidas gasto:* de la sucursal.
/// Tres llaves, como el importador: el interruptor de entorno <c>Contabilidad__MigracionGastos__Habilitado</c> (apagado por
/// defecto: la ruta responde 404 antes de autenticar), el flag de sucursal usaContabilidad y el permiso sensible contabilidad.configurar.
/// </summary>
public static class MigracionGastos
{
    public const string Ruta = "/api/contabilidad/gastos";
    public const string ClaveConfiguracion = "Contabilidad:MigracionGastos:Habilitado";
    public const string PrefijoClave = "gasto:";
    public const string AccionAplicar = "Migración de gastos a partidas";
    public const string AccionDeshacer = "Deshacer migración de gastos";
    public const int DiasCoincidencia = 3;

    public static bool Habilitado(IConfiguration configuration) => configuration.GetValue<bool>(ClaveConfiguracion);

    public static IApplicationBuilder UseMigracionGastosInterruptor(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments(Ruta)
                && !Habilitado(context.RequestServices.GetRequiredService<IConfiguration>()))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await next();
        });

    public static void MapMigracionGastos(this RouteGroupBuilder contabilidad) =>
        contabilidad.MapPost("/gastos/migrar", Migrar).RequirePermiso("contabilidad", "configurar");

    public static string Clave(Guid gastoId) => $"{PrefijoClave}{gastoId}";

    /// <summary>Un gasto que no se migra, con el motivo; null si se puede migrar.</summary>
    public static string? MotivoRaro(Gasto g, DateOnly hoy) =>
        g.Importe <= 0 ? "Importe menor o igual a cero"
        : g.Fecha.Year is < 2000 or > 2100 ? "Fecha imposible"
        : g.Fecha > hoy ? "Fecha futura (un gasto registrado ya pasó)"
        : null;

    /// <summary>La partida que genera un gasto. Concepto = Categoría, Detalle = Descripción, Nota = Observaciones.</summary>
    public static Partida Partida(Gasto g)
    {
        static string? Recortar(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : s.Trim().Length <= max ? s.Trim() : s.Trim()[..(max - 1)] + "…";
        var importe = PartidaRules.Redondear(g.Importe);
        return new Partida
        {
            SucursalId = g.SucursalId, Rubro = RubroPartida.GastoOperativo, Tipo = TipoPartida.Egreso, Fecha = g.Fecha,
            Concepto = Recortar(g.Categoria, PartidaRules.MaxConcepto) ?? "Gasto",
            Detalle = Recortar(g.Descripcion, PartidaRules.MaxDetalle), Nota = Recortar(g.Observaciones, PartidaRules.MaxNota),
            Moneda = MonedaCaja.USD, Importe = importe, ImporteUsd = importe,
            Estado = EstadoPartida.Realizada, FueraDeCaja = true, ExternalKey = Clave(g.Id)
        };
    }

    private static async Task<IResult> Migrar(MigrarGastosRequest r, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var modo = r.Modo?.Trim().ToLowerInvariant();
        if (modo is not ("analizar" or "aplicar" or "deshacer"))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["modo"] = ["El modo tiene que ser analizar, aplicar o deshacer."] });
        if (modo != "analizar" && !r.Confirmo)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["confirmo"] = ["Confirmá la operación (confirmo = true)."] });
        return Results.Ok(await Ejecutar(db, user, modo, FechaArgentina.Hoy(), ct));
    }

    public static async Task<ReporteMigracionGastos> Ejecutar(AppDbContext db, ClaimsPrincipal user, string modo, DateOnly hoy, CancellationToken ct)
    {
        var sucursalId = user.SucursalId() ?? throw new InvalidOperationException("Sin sucursal activa.");
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await Bloquear(db, sucursalId, ct);
            var gastos = await db.Gastos.AsNoTracking().WhereVisibleParaUsuario(user).OrderBy(g => g.Fecha).ThenBy(g => g.CreatedAt).ToListAsync(ct);
            var migradas = await db.Partidas.WhereVisibleParaUsuario(user)
                .Where(p => p.ExternalKey != null && p.ExternalKey.StartsWith(PrefijoClave)).ToListAsync(ct);
            var claves = migradas.Select(p => p.ExternalKey!).ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (modo == "deshacer")
            {
                var desconciliadas = migradas.Count(p => p.MovimientoCajaId is not null);
                db.Partidas.RemoveRange(migradas);
                ContabilidadEndpoints.Auditar(db, user, AccionDeshacer, "gastos", new { eliminadas = migradas.Count, desconciliadas });
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return new ReporteMigracionGastos(modo, true, new(0, 0), new(0, 0), [], 0, 0, migradas.Count, desconciliadas);
            }

            var raros = gastos.Select(g => (g, motivo: MotivoRaro(g, hoy))).Where(x => x.motivo is not null)
                .Select(x => new GastoRaro(x.g.Id, x.g.Fecha, x.g.Importe, x.motivo!)).ToList();
            var idsRaros = raros.Select(x => x.GastoId).ToHashSet();
            var ya = gastos.Where(g => claves.Contains(Clave(g.Id))).ToList();
            var aMigrar = gastos.Where(g => !idsRaros.Contains(g.Id) && !claves.Contains(Clave(g.Id))).ToList();
            var coincidencias = await PosiblesCoincidencias(db, user, aMigrar, ct);

            var creadas = 0;
            if (modo == "aplicar" && aMigrar.Count > 0)
            {
                db.Partidas.AddRange(aMigrar.Select(Partida));
                creadas = aMigrar.Count;
                ContabilidadEndpoints.Auditar(db, user, AccionAplicar, "gastos",
                    new { creadas, total = aMigrar.Sum(g => g.Importe), yaMigrados = ya.Count, raros = raros.Count });
                await db.SaveChangesAsync(ct);
            }
            if (modo == "aplicar") await tx.CommitAsync(ct); else await tx.RollbackAsync(ct);
            return new ReporteMigracionGastos(modo, modo == "aplicar",
                new(aMigrar.Count, aMigrar.Sum(g => g.Importe)), new(ya.Count, ya.Sum(g => g.Importe)), raros, coincidencias, creadas, 0, 0);
        });
    }

    /// <summary>Gastos que podrían ser un retiro de Caja ya cargado: mismo importe en USD (±0,01) a ±3 días, retiro sin partida ni transferencia.</summary>
    private static async Task<int> PosiblesCoincidencias(AppDbContext db, ClaimsPrincipal user, List<Gasto> gastos, CancellationToken ct)
    {
        if (gastos.Count == 0) return 0;
        var desde = FlujoDiarioService.InicioDia(gastos.Min(g => g.Fecha).AddDays(-DiasCoincidencia));
        var hasta = FlujoDiarioService.InicioDia(gastos.Max(g => g.Fecha).AddDays(DiasCoincidencia + 1));
        var vinculados = db.Partidas.Where(p => p.MovimientoCajaId != null).Select(p => p.MovimientoCajaId);
        var retiros = (await db.MovimientosCaja.AsNoTracking().WhereVisibleParaUsuario(user)
                .Where(m => m.Tipo == TipoMovimiento.Retiro && m.TransferenciaCajaId == null && m.Fecha >= desde && m.Fecha < hasta && !vinculados.Contains(m.Id))
                .Select(m => new { m.Fecha, m.Monto }).ToListAsync(ct))
            .Select(m => (Dia: FlujoDiarioService.DiaArgentino(m.Fecha), m.Monto)).ToList();
        return gastos.Count(g => retiros.Any(m => Math.Abs(m.Monto - g.Importe) <= PartidaRules.ToleranciaConciliacion
            && Math.Abs(m.Dia.DayNumber - g.Fecha.DayNumber) <= DiasCoincidencia));
    }

    /// <summary>Una migración por sucursal a la vez.</summary>
    private static Task Bloquear(AppDbContext db, Guid sucursalId, CancellationToken ct)
    {
        var clave = BitConverter.ToInt64(sucursalId.ToByteArray(), 0) ^ 0x476173746F73L; // "Gastos"
        return db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({clave})", ct);
    }
}
