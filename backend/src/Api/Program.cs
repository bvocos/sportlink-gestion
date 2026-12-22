using System.Text.Json.Serialization;
using System.Security.Claims;
using Api.Features.Caja;
using Api.Features.Pedidos;
using Api.Features.Auth;
using Api.Features.Auditoria;
using Api.Features.Clientes;
using Api.Features.Contabilidad;
using Api.Features.Contabilidad.Importador;
using Api.Features.Cuotas;
using Api.Features.Cotizaciones;
using Api.Features.Dashboard;
using Api.Features.Maestros;
using Api.Features.Rentabilidad;
using Api.Features.Ventas;
using Api.Features.Geografia;
using Api.Features.Gastos;
using Api.Features.Presupuestos;
using Api.Features.Remitos;
using Api.Features.Importaciones;
using Api.Features.Sucursales;
using Api.Features.Stock;
using Api.Shared.Behaviors;
using Api.Shared.Common;
using Api.Shared.Database;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Authorization;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
DatabaseConnection.UseLegacyTimestampBehavior();
builder.Services.AddDbContext<AppDbContext>(o =>
    o.UseNpgsql(
        DatabaseConnection.Resolve(builder.Configuration),
        sql => sql.EnableRetryOnFailure(
            maxRetryCount: 5,
            maxRetryDelay: TimeSpan.FromSeconds(30),
            errorCodesToAdd: null)));
// Las claves que firman la cookie de sesión se guardan en la base para que un redeploy
// o un reinicio del contenedor no cierre la sesión de todos los usuarios.
builder.Services.AddDataProtection()
    .SetApplicationName("sportlink-gestion")
    .PersistKeysToDbContext<AppDbContext>();
// Railway (y cualquier proxy) termina TLS antes del contenedor: confiar en X-Forwarded-*
// para que UseHttpsRedirection y las cookies seguras vean el esquema real.
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownNetworks.Clear();
    o.KnownProxies.Clear();
});
builder.Services.AddMediatR(c => c.RegisterServicesFromAssemblyContaining<Program>());
builder.Services.AddTransient(typeof(IPipelineBehavior<,>), typeof(ValidationBehavior<,>));
builder.Services.AddValidatorsFromAssemblyContaining<Program>();
builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.AddMemoryCache();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentSucursal, HttpCurrentSucursal>();
builder.Services.AddScoped<SucursalBrandingService>();
builder.Services.AddHttpClient("DolarApi", client =>
{
    client.BaseAddress = new Uri("https://dolarapi.com/");
    client.Timeout = TimeSpan.FromSeconds(8);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("Sportlink/1.0");
});
builder.Services.AddSingleton<DolarBlueService>();
builder.Services.AddHttpClient("Georef", client =>
{
    client.BaseAddress = new Uri("https://apis.datos.gob.ar/georef/api/v2.1/");
    client.Timeout = TimeSpan.FromSeconds(12);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("Sportlink/1.0");
});
builder.Services.AddSingleton<GeografiaService>();
builder.Services.AddScoped<IPasswordHasher<Usuario>,PasswordHasher<Usuario>>();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(5),
            QueueLimit = 0,
            AutoReplenishment = true
        }));
});
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o=>{o.Cookie.Name="sportlink.session";o.Cookie.HttpOnly=true;o.Cookie.SameSite=SameSiteMode.Lax;o.Events.OnRedirectToLogin=c=>{c.Response.StatusCode=401;return Task.CompletedTask;};o.Events.OnRedirectToAccessDenied=c=>{c.Response.StatusCode=403;return Task.CompletedTask;};o.Events.OnValidatePrincipal=SesionVigente.ValidarAsync;});
builder.Services.AddAuthorization(o=>
{
    o.FallbackPolicy=new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
    o.AddPolicy("Administrador",p=>p.RequireRole("Administrador"));
});
builder.Services.AddSingleton<IAuthorizationHandler, PermisoHandler>();
builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermisoPolicyProvider>();
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins(builder.Configuration.GetSection("AllowedOrigins").Get<string[]>() ?? ["http://localhost:5173"]).AllowAnyHeader().AllowAnyMethod()));

var app = builder.Build();
app.UseForwardedHeaders();
app.UseExceptionHandler();
if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
    app.UseHttpsRedirection();
}
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = context =>
    {
        var name = context.File.Name;
        if (name is "index.html" or "sw.js" or "registerSW.js")
            context.Context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
    }
});
app.UseCors();
app.UseRateLimiter();
app.UseImportadorPlanillaInterruptor();
app.UseMigracionGastosInterruptor();
app.UseAuthentication();
app.Use(async (context, next) =>
{
    if (context.User.IsInRole("Administrador") &&
        context.Request.Headers.TryGetValue("X-Sucursal-Id", out var selected) &&
        Guid.TryParse(selected.FirstOrDefault(), out var sucursalId) &&
        context.User.Identity is ClaimsIdentity identity)
        identity.AddClaim(new Claim("sucursal_id", sucursalId.ToString()));
    await next();
});
app.Use(async (context, next) =>
{
    var requiereCambio = context.User.Identity?.IsAuthenticated == true &&
                         context.User.HasClaim("cambiar_password", "true");
    var rutaPermitida = context.Request.Path.StartsWithSegments("/api/auth/cambiar-password") ||
                        context.Request.Path.StartsWithSegments("/api/auth/logout") ||
                        context.Request.Path.StartsWithSegments("/api/auth/me");
    if (requiereCambio && !rutaPermitida)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new
        {
            title = "Cambio de contraseña requerido",
            detail = "Debés cambiar tu contraseña antes de continuar."
        });
        return;
    }
    await next();
});
app.UseAuthorization();
if (app.Environment.IsDevelopment()) app.MapOpenApi();
app.MapGet("/api/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous();
app.MapAuthEndpoints();
app.MapPermisosEndpoints();
app.MapAuditoriaEndpoints();
app.MapDashboardEndpoints();
app.MapClienteEndpoints();
app.MapCuentaCorrienteEndpoints();
app.MapVentaEndpoints();
app.MapCobroVentaEndpoints();
app.MapCuotaEndpoints();
app.MapCotizacionEndpoints();
app.MapCajaEndpoints();
app.MapRentabilidadEndpoints();
app.MapMaestroEndpoints();
app.MapGeografiaEndpoints();
app.MapGastoEndpoints();
app.MapPresupuestoEndpoints();
app.MapSeguimientoPresupuestoEndpoints();
app.MapRemitoEndpoints();
app.MapSucursalEndpoints();
app.MapStockEndpoints();
app.MapImportacionEndpoints();
app.MapPedidoEndpoints();
app.MapContabilidadEndpoints();
app.MapFallbackToFile("index.html").AllowAnonymous();
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var skipMigrations = app.Configuration.GetValue<bool>("SkipDatabaseMigrations");
    if (!skipMigrations)
        await db.Database.MigrateAsync();
}
await SeedData.InitializeAsync(app.Services);
app.Run();
public partial class Program { }
