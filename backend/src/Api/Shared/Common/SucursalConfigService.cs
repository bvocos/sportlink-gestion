using Api.Shared.Database;
using Microsoft.EntityFrameworkCore;

namespace Api.Shared.Common;

public static class SucursalConfigService
{
    public const string ImportacionesDeshabilitadas = "Esta sucursal no trabaja con importaciones.";
    public const string DepositoSinControlDeStock = "Este depósito no controla stock.";
    public const string DepositoSinCodigoImportacion = "Este depósito no trabaja con código de importación.";
    public const string PedidosDeshabilitados = "El módulo de pedidos no está habilitado para esta sucursal.";
    public const string PedidosSoloSinImportaciones = "Por ahora los pedidos solo están disponibles para sucursales que no trabajan con importaciones.";

    public const string SeguimientoPresupuestosDeshabilitado = "El seguimiento de presupuestos no está habilitado para esta sucursal.";

    /// <summary>Si la sucursal usa el seguimiento de presupuestos (recontactos). Sucursal inexistente → false.</summary>
    public static async Task<bool> UsaSeguimientoPresupuestos(AppDbContext db, Guid sucursalId, CancellationToken ct = default) =>
        await db.Sucursales.AsNoTracking().Where(x => x.Id == sucursalId).Select(x => x.UsaSeguimientoPresupuestos).SingleOrDefaultAsync(ct);

    public const string ContabilidadDeshabilitada = "El módulo de contabilidad no está habilitado para esta sucursal.";

    /// <summary>Si la sucursal usa el módulo de Contabilidad (partidas y flujo diario). Sucursal inexistente → false.</summary>
    public static async Task<bool> UsaContabilidad(AppDbContext db, Guid sucursalId, CancellationToken ct = default) =>
        await db.Sucursales.AsNoTracking().Where(x => x.Id == sucursalId).Select(x => x.UsaContabilidad).SingleOrDefaultAsync(ct);

    /// <summary>Si la sucursal usa el módulo de pedidos. Sucursal inexistente → false.</summary>
    public static async Task<bool> UsaPedidos(AppDbContext db, Guid sucursalId, CancellationToken ct = default) =>
        await db.Sucursales.AsNoTracking().Where(x => x.Id == sucursalId).Select(x => x.UsaPedidos).SingleOrDefaultAsync(ct);

    /// <summary>Primera versión: los pedidos ingresan stock por variante, sin código de importación.</summary>
    public static bool PedidosCompatibles(bool usaPedidos, bool usaImportaciones) => !usaPedidos || !usaImportaciones;

    /// <summary>
    /// Si el depósito controla stock. Se resuelve siempre desde el depósito (el administrador puede no tener
    /// sucursal en el claim). Depósito inexistente → true, para no relajar controles por error.
    /// </summary>
    public static async Task<bool> ControlaStock(AppDbContext db, Guid depositoId, CancellationToken ct = default)
    {
        var configured = await db.Depositos.AsNoTracking().Where(x => x.Id == depositoId)
            .Select(x => (bool?)x.ControlaStock).SingleOrDefaultAsync(ct);
        return configured ?? true;
    }

    public static async Task<Dictionary<Guid, bool>> ControlaStock(AppDbContext db, IEnumerable<Guid> depositoIds,
        CancellationToken ct = default)
    {
        var ids = depositoIds.Distinct().ToArray();
        var result = await db.Depositos.AsNoTracking().Where(x => ids.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.ControlaStock, ct);
        foreach (var id in ids) result.TryAdd(id, true);
        return result;
    }

    public static async Task<bool> UsaImportaciones(AppDbContext db, Guid depositoId, CancellationToken ct = default)
    {
        var configured = await db.Depositos.AsNoTracking().Where(x => x.Id == depositoId)
            .Select(x => x.SucursalId == null ? (bool?)null : x.Sucursal!.UsaImportaciones)
            .SingleOrDefaultAsync(ct);
        return configured ?? true;
    }

    public static async Task<Dictionary<Guid, bool>> UsaImportaciones(AppDbContext db, IEnumerable<Guid> depositoIds,
        CancellationToken ct = default)
    {
        var ids = depositoIds.Distinct().ToArray();
        var result = await db.Depositos.AsNoTracking().Where(x => ids.Contains(x.Id))
            .Select(x => new { x.Id, Usa = x.SucursalId == null ? (bool?)null : x.Sucursal!.UsaImportaciones })
            .ToDictionaryAsync(x => x.Id, x => x.Usa ?? true, ct);
        foreach (var id in ids) result.TryAdd(id, true);
        return result;
    }
}
