using System.Security.Claims;
using Api.Shared.Database;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Api.Features.Auth;

/// <summary>
/// Permisos en vivo: en cada request autenticada se compara la cookie con los datos vigentes del usuario
/// (activo, rol, sucursal, permisos). Si cambiaron se reemplaza el principal sin volver a iniciar sesión;
/// si el usuario ya no existe o está inactivo se cierra la sesión (401).
/// Los datos se leen de una caché en memoria con TTL corto que se invalida al crear, editar o eliminar usuarios.
/// Con varias instancias de la API la invalidación sería solo local: el TTL corto acota la demora en las demás.
/// </summary>
public static class SesionVigente
{
    internal static readonly TimeSpan Ttl = TimeSpan.FromSeconds(20);
    private static string Clave(Guid id) => $"sesion-vigente:{id}";

    /// <summary>Datos del usuario necesarios para armar el principal. Null = no existe.</summary>
    internal sealed record Datos(Usuario? Usuario);

    public static void Invalidar(IMemoryCache cache, Guid usuarioId) => cache.Remove(Clave(usuarioId));

    public static async Task ValidarAsync(CookieValidatePrincipalContext context)
    {
        var principal = context.Principal;
        if (principal is null || !Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id)) return;
        var services = context.HttpContext.RequestServices;
        var cache = services.GetRequiredService<IMemoryCache>();
        var datos = await cache.GetOrCreateAsync(Clave(id), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = Ttl;
            var db = services.GetRequiredService<AppDbContext>();
            var usuario = await db.Usuarios.IgnoreQueryFilters().AsNoTracking().Include(x => x.Sucursal)
                .SingleOrDefaultAsync(x => x.Id == id, context.HttpContext.RequestAborted);
            return new Datos(usuario);
        });
        if (datos?.Usuario is not { Activo: true } usuario)
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return;
        }
        var vigente = AuthEndpoints.BuildPrincipal(usuario);
        if (MismosClaims(principal, vigente)) return;
        context.ReplacePrincipal(vigente);
        // No se renueva la cookie: la sesión mantiene su vencimiento original.
        context.ShouldRenew = false;
    }

    internal static bool MismosClaims(ClaimsPrincipal actual, ClaimsPrincipal vigente)
    {
        static HashSet<string> Firma(ClaimsPrincipal p) => p.Claims.Select(c => $"{c.Type}\u001f{c.Value}").ToHashSet(StringComparer.Ordinal);
        return Firma(actual).SetEquals(Firma(vigente));
    }
}
