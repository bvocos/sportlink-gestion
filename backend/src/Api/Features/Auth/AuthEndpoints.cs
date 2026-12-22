using System.Security.Claims;
using System.Text.Json;
using Api.Shared.Common;
using Api.Shared.Database;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Api.Features.Auth;

public record LoginRequest(string Usuario, string Password);
public record CambiarPasswordRequest(string PasswordActual, string PasswordNueva, string Confirmacion);
public record UsuarioRequest(string Nombre, string NombreUsuario, string? Password, string Rol, PermisosMatriz Permisos, bool Activo, Guid? SucursalId);

public static class AuthEndpoints
{
    private const int MaxIntentos = 5;
    private static readonly TimeSpan DuracionBloqueo = TimeSpan.FromMinutes(15);

    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup("/api/auth").WithTags("Auth");
        auth.MapPost("/login", Login).AllowAnonymous().RequireRateLimiting("login");
        auth.MapPost("/logout", async (HttpContext context) =>
        {
            await context.SignOutAsync();
            return Results.NoContent();
        });
        auth.MapGet("/me", Current);
        auth.MapPost("/cambiar-password", CambiarPassword);

        var users = app.MapGroup("/api/usuarios").WithTags("Usuarios").RequireAuthorization("Administrador");
        users.MapGet("/", List);
        users.MapPost("/", Create);
        users.MapPut("/{id:guid}", Update);
        users.MapDelete("/{id:guid}", Delete);
    }

    private static async Task<IResult> Current(ClaimsPrincipal user, AppDbContext db, IConfiguration configuration, CancellationToken ct)
    {
        var sucursalId = Guid.TryParse(user.FindFirstValue("sucursal_id"), out var parsedSucursalId) ? parsedSucursalId : (Guid?)null;
        var usaImportaciones = sucursalId.HasValue
            ? await db.Sucursales.AsNoTracking().Where(x => x.Id == sucursalId.Value).Select(x => (bool?)x.UsaImportaciones).SingleOrDefaultAsync(ct) ?? true
            : true;
        var usaCuentasCaja = sucursalId.HasValue
            && await db.Sucursales.AsNoTracking().Where(x => x.Id == sucursalId.Value).Select(x => x.UsaCuentasCaja).SingleOrDefaultAsync(ct);
        var usaPedidos = sucursalId.HasValue && await SucursalConfigService.UsaPedidos(db, sucursalId.Value, ct);
        var usaSeguimientoPresupuestos = sucursalId.HasValue && await SucursalConfigService.UsaSeguimientoPresupuestos(db, sucursalId.Value, ct);
        var usaContabilidad = sucursalId.HasValue && await SucursalConfigService.UsaContabilidad(db, sucursalId.Value, ct);
        return Results.Ok(new
        {
        id = user.FindFirstValue(ClaimTypes.NameIdentifier),
        nombre = user.Identity?.Name,
        usuario = user.FindFirstValue("usuario"),
        rol = user.FindFirstValue(ClaimTypes.Role),
        permisos = PermisosMatriz.DesdeClaims(user),
        debeCambiarPassword = user.HasClaim("cambiar_password", "true"),
        sucursalId,
        sucursalNombre = user.FindFirstValue("sucursal_nombre"),
        usaImportaciones,
        usaCuentasCaja,
        usaPedidos,
        usaSeguimientoPresupuestos,
        usaContabilidad,
        importadorPlanillaHabilitado = Contabilidad.Importador.ImportadorPlanillaEndpoints.Habilitado(configuration),
        migracionGastosHabilitada = Contabilidad.MigracionGastos.Habilitado(configuration)
        });
    }

    internal static string[] ReadPermissions(Usuario user, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(user.PermisosJson)) return [];

        try
        {
            return JsonSerializer.Deserialize<string[]>(user.PermisosJson) ?? [];
        }
        catch (JsonException)
        {
            try
            {
                using var document = JsonDocument.Parse(user.PermisosJson);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    return document.RootElement.EnumerateObject()
                        .Where(permission =>
                            permission.Value.ValueKind == JsonValueKind.True ||
                            permission.Value.ValueKind == JsonValueKind.Object &&
                            permission.Value.TryGetProperty("ver", out var canView) &&
                            canView.ValueKind == JsonValueKind.True)
                        .Select(permission => permission.Name)
                        .ToArray();
                }
            }
            catch (JsonException)
            {
                // La advertencia de abajo identifica el registro para corregirlo manualmente.
            }

            logger.LogWarning(
                "El usuario {UsuarioId} tiene PermisosJson en un formato no reconocido. Se usarán permisos vacíos.",
                user.Id);
            return [];
        }
    }

    /// <summary>Principal de la sesión. Lo usan el login y la validación de sesión en vivo (SesionVigente).</summary>
    internal static ClaimsPrincipal BuildPrincipal(Usuario user)
    {
        var permisos = user.Rol == "Administrador"
            ? PermisosMatriz.Todos()
            : PermisosMatriz.DesdeJson(user.PermisosJson);
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.Nombre),
            new("usuario", user.NombreUsuario),
            new(ClaimTypes.Role, user.Rol),
            new("cambiar_password", user.DebeCambiarPassword ? "true" : "false")
        };
        if (user.Rol != "Administrador" && user.SucursalId.HasValue)
        {
            claims.Add(new Claim("sucursal_id", user.SucursalId.Value.ToString()));
            if (!string.IsNullOrWhiteSpace(user.Sucursal?.Nombre))
                claims.Add(new Claim("sucursal_nombre", user.Sucursal.Nombre));
        }
        claims.AddRange(permisos.PermisosActivos().Select(x => new Claim("permiso", x)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
    }

    private static Task SignIn(HttpContext context, ClaimsPrincipal principal) =>
        context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal,
            new AuthenticationProperties { IsPersistent = true, ExpiresUtc = DateTimeOffset.UtcNow.AddHours(12) });

    private static async Task<IResult> Login(LoginRequest request, AppDbContext db,
        IPasswordHasher<Usuario> hasher, IMemoryCache cache, HttpContext context, CancellationToken ct)
    {
        var name = request.Usuario.Trim();
        var user = await db.Usuarios.Include(x => x.Sucursal)
            .SingleOrDefaultAsync(x => x.NombreUsuario == name && x.Activo, ct);
        if (user is null)
        {
            await Task.Delay(200, ct);
            return Results.Problem(statusCode: 401, title: "Usuario o contraseña incorrectos");
        }
        if (user.BloqueadoHasta > DateTimeOffset.UtcNow)
            return Results.Problem(statusCode: 429, title: "Cuenta temporalmente bloqueada",
                detail: "Esperá 15 minutos antes de volver a intentar.");

        if (hasher.VerifyHashedPassword(user, user.PasswordHash, request.Password) == PasswordVerificationResult.Failed)
        {
            user.IntentosFallidos++;
            if (user.IntentosFallidos >= MaxIntentos)
            {
                user.IntentosFallidos = 0;
                user.BloqueadoHasta = DateTimeOffset.UtcNow.Add(DuracionBloqueo);
            }
            await db.SaveChangesAsync(ct);
            return Results.Problem(statusCode: 401, title: "Usuario o contraseña incorrectos");
        }

        user.IntentosFallidos = 0;
        user.BloqueadoHasta = null;
        await db.SaveChangesAsync(ct);
        SesionVigente.Invalidar(cache, user.Id);
        var principal = BuildPrincipal(user);
        await SignIn(context, principal);
        return await Current(principal, db, context.RequestServices.GetRequiredService<IConfiguration>(), ct);
    }

    private static async Task<IResult> CambiarPassword(CambiarPasswordRequest request, ClaimsPrincipal current,
        AppDbContext db, IPasswordHasher<Usuario> hasher, IMemoryCache cache, HttpContext context,
        CancellationToken ct)
    {
        if (!Guid.TryParse(current.FindFirstValue(ClaimTypes.NameIdentifier), out var id))
            return Results.Unauthorized();
        var user = await db.Usuarios.Include(x => x.Sucursal).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (user is null || !user.Activo) return Results.Unauthorized();
        if (hasher.VerifyHashedPassword(user, user.PasswordHash, request.PasswordActual) == PasswordVerificationResult.Failed)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["passwordActual"] = ["La contraseña actual no es correcta."] });
        if (request.PasswordNueva.Length < 8)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["passwordNueva"] = ["La nueva contraseña debe tener al menos 8 caracteres."] });
        if (request.PasswordNueva != request.Confirmacion)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["confirmacion"] = ["Las contraseñas no coinciden."] });
        if (hasher.VerifyHashedPassword(user, user.PasswordHash, request.PasswordNueva) != PasswordVerificationResult.Failed)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["passwordNueva"] = ["La nueva contraseña debe ser diferente de la actual."] });

        user.PasswordHash = hasher.HashPassword(user, request.PasswordNueva);
        user.DebeCambiarPassword = false;
        user.IntentosFallidos = 0;
        user.BloqueadoHasta = null;
        await db.SaveChangesAsync(ct);
        SesionVigente.Invalidar(cache, user.Id);
        var principal = BuildPrincipal(user);
        await SignIn(context, principal);
        return await Current(principal, db, context.RequestServices.GetRequiredService<IConfiguration>(), ct);
    }

    private static async Task<IResult> List(AppDbContext db, CancellationToken ct)
    {
        var users = await db.Usuarios.AsNoTracking().OrderBy(x => x.Nombre).ToListAsync(ct);
        return Results.Ok(users.Select(x => new
        {
            x.Id, x.Nombre, x.NombreUsuario, x.Rol,
            permisos = PermisosMatriz.ToDictionary(PermisosMatriz.DesdeJson(x.PermisosJson)),
            x.Activo, x.DebeCambiarPassword,
            x.SucursalId
        }));
    }

    private static async Task<Dictionary<string, string[]>?> ValidateSucursal(UsuarioRequest request, AppDbContext db, CancellationToken ct)
    {
        if (request.Rol == "Administrador") return null;
        if (!request.SucursalId.HasValue)
            return new() { ["sucursalId"] = ["La sucursal es obligatoria para usuarios que no son administradores."] };
        if (!await db.Sucursales.AnyAsync(x => x.Id == request.SucursalId.Value && x.Activo, ct))
            return new() { ["sucursalId"] = ["Seleccioná una sucursal activa."] };
        return null;
    }

    private static async Task<IResult> Create(UsuarioRequest request, AppDbContext db,
        IPasswordHasher<Usuario> hasher, IMemoryCache cache, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Nombre) || string.IsNullOrWhiteSpace(request.NombreUsuario))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["usuario"] = ["Nombre y usuario son obligatorios."] });
        if (string.IsNullOrWhiteSpace(request.Password) || request.Password.Length < 8)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["password"] = ["La contraseña debe tener al menos 8 caracteres."] });
        if (await db.Usuarios.AnyAsync(x => x.NombreUsuario == request.NombreUsuario.Trim(), ct))
            return Results.Conflict(new { message = "El usuario ya existe." });
        var permissionErrors = request.Permisos?.Validar() ?? new() { ["permisos"] = ["La matriz de permisos es obligatoria."] };
        if (permissionErrors.Count > 0) return Results.ValidationProblem(permissionErrors);
        var sucursalErrors = await ValidateSucursal(request, db, ct);
        if (sucursalErrors is not null) return Results.ValidationProblem(sucursalErrors);
        var user = new Usuario
        {
            Nombre = request.Nombre.Trim(), NombreUsuario = request.NombreUsuario.Trim(),
            Rol = request.Rol, PermisosJson = JsonSerializer.Serialize(request.Permisos),
            Activo = request.Activo, DebeCambiarPassword = true,
            SucursalId = request.Rol == "Administrador" ? null : request.SucursalId
        };
        user.PasswordHash = hasher.HashPassword(user, request.Password);
        db.Add(user);
        await db.SaveChangesAsync(ct);
        SesionVigente.Invalidar(cache, user.Id);
        return Results.Created($"/api/usuarios/{user.Id}", new { user.Id });
    }

    private static async Task<IResult> Update(Guid id, UsuarioRequest request, ClaimsPrincipal current, AppDbContext db,
        IPasswordHasher<Usuario> hasher, IMemoryCache cache, CancellationToken ct)
    {
        var user = await db.Usuarios.FindAsync([id], ct);
        if (user is null) return Results.NotFound();
        if (await db.Usuarios.AnyAsync(x => x.Id != id && x.NombreUsuario == request.NombreUsuario.Trim(), ct))
            return Results.Conflict(new { message = "El usuario ya existe." });
        var permissionErrors = request.Permisos?.Validar() ?? new() { ["permisos"] = ["La matriz de permisos es obligatoria."] };
        if (permissionErrors.Count > 0) return Results.ValidationProblem(permissionErrors);
        var sucursalErrors = await ValidateSucursal(request, db, ct);
        if (sucursalErrors is not null) return Results.ValidationProblem(sucursalErrors);
        user.Nombre = request.Nombre.Trim();
        user.NombreUsuario = request.NombreUsuario.Trim();
        user.Rol = request.Rol;
        user.PermisosJson = JsonSerializer.Serialize(request.Permisos);
        user.Activo = request.Activo;
        user.SucursalId = request.Rol == "Administrador" ? null : request.SucursalId;
        if (!string.IsNullOrWhiteSpace(request.Password))
        {
            if (request.Password.Length < 8)
                return Results.BadRequest(new { message = "La contraseña debe tener al menos 8 caracteres." });
            user.PasswordHash = hasher.HashPassword(user, request.Password);
            // Si el administrador cambia su propia contraseña, la eligió él: queda definitiva.
            // Si se la cambia a otro usuario es provisional y ese usuario debe reemplazarla al ingresar.
            user.DebeCambiarPassword = !EsUsuarioActual(current, id);
            // Una contraseña nueva también desbloquea la cuenta si estaba bloqueada por intentos fallidos.
            user.IntentosFallidos = 0;
            user.BloqueadoHasta = null;
        }
        await db.SaveChangesAsync(ct);
        // Las sesiones abiertas de ese usuario toman los cambios en la próxima request.
        SesionVigente.Invalidar(cache, id);
        return Results.NoContent();
    }

    internal static bool EsUsuarioActual(ClaimsPrincipal current, Guid id) =>
        Guid.TryParse(current.FindFirstValue(ClaimTypes.NameIdentifier), out var currentId) && currentId == id;

    private static async Task<IResult> Delete(Guid id, ClaimsPrincipal current, AppDbContext db, IMemoryCache cache, CancellationToken ct)
    {
        if (EsUsuarioActual(current, id))
            return Results.Conflict(new { message = "No podés eliminar tu propio usuario." });
        var user = await db.Usuarios.FindAsync([id], ct);
        if (user is null) return Results.NotFound();
        db.Remove(user);
        await db.SaveChangesAsync(ct);
        SesionVigente.Invalidar(cache, id);
        return Results.NoContent();
    }
}
