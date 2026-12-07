using System.Text.Json;
using System.Text.Json.Nodes;
using Api.Shared.Database;
using Microsoft.EntityFrameworkCore;

namespace Api.Features.Auth;

/// <summary>
/// Migración de datos de permisos (sin cambios de esquema), idempotente y segura de correr en cada arranque.
/// Cuando una acción se separa de otra (por ejemplo pedidos.recibir de stock.crear), copia el acceso que el usuario
/// ya tenía para que nadie pierda nada. Nunca sobrescribe una clave existente y conserva las claves desconocidas.
/// </summary>
public static class PermisosCatalogMigration
{
    /// <summary>
    /// Catálogo congelado anterior a la separación de importaciones, pedidos, entregas, cancelaciones,
    /// transferencias y borrado de productos. Solo se usa para convertir el formato legacy (array de módulos).
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string[]> CatalogoHistorico = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["dashboard"] = ["ver"], ["ventas"] = ["ver", "crear", "editar", "eliminar"], ["entregas"] = ["ver"],
        ["presupuestos"] = ["ver", "crear", "editar", "eliminar"], ["clientes"] = ["ver", "crear", "editar", "eliminar"],
        ["cuotas"] = ["ver", "editar", "registrarPago", "anularPago"], ["caja"] = ["ver", "crear", "editar"],
        ["gastos"] = ["ver", "crear", "editar", "eliminar"], ["rentabilidad"] = ["ver"], ["stock"] = ["ver", "crear", "editar", "eliminar"],
        ["administracion"] = ["ver", "crear", "editar"]
    };
    private static readonly string[] ModulosConMontosHistorico = ["ventas", "cuotas"];

    /// <summary>Formato legacy → objeto, con la misma regla de siempre: stock.editar no se concede y se ven importes.</summary>
    public static JsonObject ConvertirLegacy(IEnumerable<string> modulos)
    {
        // Se escribe todo el catálogo histórico (lo que no estaba queda en false, que equivale a no tenerlo):
        // así, después de migrar, una clave ausente significa "permiso nuevo sin revisar" y no "módulo nunca asignado".
        var asignados = new HashSet<string>(modulos, StringComparer.OrdinalIgnoreCase);
        var resultado = new JsonObject();
        foreach (var (clave, acciones) in CatalogoHistorico)
        {
            var tiene = asignados.Contains(clave);
            var objeto = new JsonObject();
            foreach (var accion in acciones) objeto[accion] = tiene;
            // Los permisos legacy existían antes de que se habilitaran ajustes manuales: no se conceden implícitamente.
            if (clave == "stock") objeto["editar"] = false;
            resultado[clave] = objeto;
            if (ModulosConMontosHistorico.Contains(clave)) resultado[$"{clave}.{Permissions.VerMontos}"] = tiene;
        }
        return resultado;
    }

    /// <summary>
    /// Devuelve el JSON migrado, o null si no hay nada que cambiar (o si el contenido no es reconocible).
    /// <paramref name="copiadas"/> lista las claves escritas con su valor (por ejemplo "pedidos.recibir=true").
    /// </summary>
    public static string? Migrar(string? json, out List<string> copiadas)
    {
        copiadas = [];
        JsonNode? raiz;
        try { raiz = JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json); }
        catch (JsonException) { return null; }
        var cambio = false;
        JsonObject objeto;
        if (raiz is JsonArray array)
        {
            objeto = ConvertirLegacy(array.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>());
            copiadas.Add("formato legacy convertido");
            cambio = true;
        }
        else if (raiz is JsonObject o) objeto = o;
        else return null;

        foreach (var (modulo, accion) in Permissions.TodasLasAcciones())
        {
            if (accion.HeredaDe is null || Existe(objeto, modulo.Clave, accion.Clave)) continue;
            var separador = accion.HeredaDe.IndexOf('.');
            var valor = Valor(objeto, accion.HeredaDe[..separador], accion.HeredaDe[(separador + 1)..]);
            var acciones = Propiedad(objeto, modulo.Clave) as JsonObject;
            if (acciones is null)
            {
                // Un módulo con un valor raro (no objeto) no se toca para no perder información.
                if (Propiedad(objeto, modulo.Clave) is not null) continue;
                objeto[modulo.Clave] = acciones = new JsonObject();
            }
            acciones[accion.Clave] = valor;
            copiadas.Add($"{modulo.Clave}.{accion.Clave}={(valor ? "true" : "false")}");
            cambio = true;
        }
        return cambio ? objeto.ToJsonString() : null;
    }

    private static JsonNode? Propiedad(JsonObject objeto, string nombre) =>
        objeto.FirstOrDefault(x => x.Key.Equals(nombre, StringComparison.OrdinalIgnoreCase)).Value;

    private static bool Existe(JsonObject objeto, string modulo, string accion) => accion == Permissions.VerMontos
        ? objeto.Any(x => x.Key.Equals($"{modulo}.{accion}", StringComparison.OrdinalIgnoreCase))
        : Propiedad(objeto, modulo) is JsonObject acciones && acciones.Any(x => x.Key.Equals(accion, StringComparison.OrdinalIgnoreCase));

    private static bool Valor(JsonObject objeto, string modulo, string accion)
    {
        var nodo = accion == Permissions.VerMontos
            ? Propiedad(objeto, $"{modulo}.{accion}")
            : Propiedad(objeto, modulo) is JsonObject acciones ? acciones.FirstOrDefault(x => x.Key.Equals(accion, StringComparison.OrdinalIgnoreCase)).Value : null;
        return nodo?.GetValueKind() == JsonValueKind.True;
    }

    /// <summary>
    /// Aplica la migración a todos los usuarios no administradores. Escribe con ExecuteUpdate: no toca UpdatedAt ni
    /// genera auditoría (al arrancar no hay usuario logueado, así que tampoco la generaría SaveChanges).
    /// </summary>
    public static async Task<int> RunAsync(AppDbContext db, ILogger logger, CancellationToken ct = default)
    {
        var usuarios = await db.Usuarios.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Rol != "Administrador").Select(x => new { x.Id, x.NombreUsuario, x.PermisosJson }).ToListAsync(ct);
        var cambios = usuarios.Select(u => (u.Id, u.NombreUsuario, Anterior: u.PermisosJson, Nuevo: Migrar(u.PermisosJson, out var copiadas), Copiadas: copiadas))
            .Where(x => x.Nuevo is not null).ToList();
        if (cambios.Count == 0) return 0;
        var strategy = db.Database.CreateExecutionStrategy();
        var actualizados = 0;
        await strategy.ExecuteAsync(async () =>
        {
            actualizados = 0;
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            foreach (var c in cambios)
                // Solo si nadie cambió los permisos mientras tanto (si no, se reintenta en el próximo arranque).
                actualizados += await db.Usuarios.IgnoreQueryFilters().Where(x => x.Id == c.Id && x.PermisosJson == c.Anterior)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.PermisosJson, c.Nuevo!), ct);
            await transaction.CommitAsync(ct);
        });
        foreach (var c in cambios)
            logger.LogInformation("Migración de permisos: usuario {Usuario} ({UsuarioId}) → {Claves}", c.NombreUsuario, c.Id, string.Join(", ", c.Copiadas));
        logger.LogInformation("Migración de permisos: {Cantidad} usuario(s) actualizados.", actualizados);
        return actualizados;
    }
}
