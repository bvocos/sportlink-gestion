using Api.Shared.Database;
using Microsoft.EntityFrameworkCore;

namespace Api.Shared.Common;

public static class SucursalConfigService
{
    public const string ImportacionesDeshabilitadas = "Esta sucursal no trabaja con importaciones.";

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
