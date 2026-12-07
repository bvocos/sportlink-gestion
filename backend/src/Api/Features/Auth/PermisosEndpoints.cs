namespace Api.Features.Auth;

public static class PermisosEndpoints
{
    public static void MapPermisosEndpoints(this IEndpointRouteBuilder app) =>
        app.MapGet("/api/permisos/catalogo", Catalogo).WithTags("Usuarios").RequireAuthorization("Administrador");

    /// <summary>Catálogo para la pantalla de Usuarios: módulos agrupados con sus metadatos y los perfiles rápidos.</summary>
    internal static IResult Catalogo() => Results.Ok(new
    {
        grupos = Permissions.Grupos,
        modulos = Permissions.Modulos.OrderBy(m => m.Orden).Select(m => new
        {
            m.Clave, m.Etiqueta, m.Descripcion, m.Grupo, m.Orden, m.RequiereFlagSucursal,
            acciones = m.Acciones.Select(a => new { a.Clave, a.Etiqueta, a.Descripcion, a.Requiere, a.HeredaDe, a.Sensible, a.RequiereFlagSucursal })
        }),
        perfiles = Permissions.Perfiles.Select(p => new { p.Clave, p.Nombre, p.Descripcion, p.Permisos })
    });
}
