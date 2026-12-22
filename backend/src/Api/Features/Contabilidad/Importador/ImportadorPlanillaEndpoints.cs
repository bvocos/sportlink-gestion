using System.Security.Claims;
using Api.Features.Auth;
using Api.Shared.Common;
using Api.Shared.Database;
using Microsoft.AspNetCore.Mvc;

namespace Api.Features.Contabilidad.Importador;

public record DeshacerRequest(bool Confirmo);

/// <summary>
/// /api/contabilidad/importador: analizar (no escribe nada), importar (todo o nada) y deshacer.
/// Tres llaves: el interruptor de entorno <c>Contabilidad__ImportadorPlanilla__Habilitado</c> (apagado por defecto;
/// apagado, toda la ruta responde 404 antes de autenticar), el flag de sucursal usaContabilidad (404) y el permiso
/// sensible contabilidad.importar (403).
/// </summary>
public static class ImportadorPlanillaEndpoints
{
    public const string Ruta = "/api/contabilidad/importador";
    public const string ClaveConfiguracion = "Contabilidad:ImportadorPlanilla:Habilitado";

    public static bool Habilitado(IConfiguration configuration) => configuration.GetValue<bool>(ClaveConfiguracion);

    /// <summary>Con el interruptor apagado la ruta no existe para nadie (ni siquiera responde 401 o 403).</summary>
    public static IApplicationBuilder UseImportadorPlanillaInterruptor(this IApplicationBuilder app) =>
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

    public static void MapImportadorPlanilla(this RouteGroupBuilder contabilidad)
    {
        var g = contabilidad.MapGroup("/importador");
        g.MapPost("/analizar", Analizar).DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute(PlanillaLector.MaxBytes + 64 * 1024))
            .RequirePermiso("contabilidad", "importar");
        g.MapPost("/importar", Importar).DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute(PlanillaLector.MaxBytes + 64 * 1024))
            .RequirePermiso("contabilidad", "importar");
        g.MapPost("/deshacer", Deshacer).RequirePermiso("contabilidad", "importar");
    }

    private static async Task<(LecturaPlanilla? Lectura, string Archivo, IResult? Error, bool Confirmo)> LeerArchivo(HttpRequest request, CancellationToken ct)
    {
        // Encabezado propio: un formulario de otro sitio no lo puede mandar sin pasar por CORS.
        if (!request.Headers.ContainsKey("X-Requested-With"))
            return (null, "", Results.BadRequest(new { message = "Falta el encabezado X-Requested-With." }), false);
        if (!request.HasFormContentType)
            return (null, "", Results.BadRequest(new { message = "Enviá la planilla como multipart/form-data." }), false);
        IFormCollection form;
        try { form = await request.ReadFormAsync(ct); }
        catch (Exception e) when (e is InvalidDataException or BadHttpRequestException)
        {
            return (null, "", Results.BadRequest(new { message = $"El archivo no puede superar {PlanillaLector.MaxBytes / 1024 / 1024} MB." }), false);
        }
        var file = form.Files.GetFile("archivo") ?? form.Files.FirstOrDefault();
        if (file is null) return (null, "", Results.BadRequest(new { message = "Elegí la planilla (.xlsx)." }), false);
        var nombre = Path.GetFileName(file.FileName ?? "");
        if (file.Length > PlanillaLector.MaxBytes)
            return (null, nombre, Results.BadRequest(new { message = $"El archivo no puede superar {PlanillaLector.MaxBytes / 1024 / 1024} MB." }), false);
        using var memoria = new MemoryStream();
        await using (var s = file.OpenReadStream()) await s.CopyToAsync(memoria, ct);
        var bytes = memoria.ToArray();
        if (PlanillaLector.ValidarArchivo(nombre, bytes) is { } error) return (null, nombre, Results.BadRequest(new { message = error }), false);
        LecturaPlanilla lectura;
        try { lectura = PlanillaLector.Leer(bytes); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return (null, nombre, Results.BadRequest(new { message = "No se pudo leer la planilla: el archivo está dañado o no es un .xlsx de Excel." }), false);
        }
        var confirmo = string.Equals(form["confirmo"].FirstOrDefault(), "true", StringComparison.OrdinalIgnoreCase);
        return (lectura, nombre, null, confirmo);
    }

    /// <summary>
    /// Opción "Guardar los hechos sin movimiento de Caja como registros fuera de Caja" (Fase 3b, F-19): apagada por defecto.
    /// Llega como campo del formulario (fueraDeCaja = true) o en la URL (?fueraDeCaja=true).
    /// </summary>
    public static bool GuardarFueraDeCaja(HttpRequest request)
    {
        static bool Si(string? v) => string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
        return Si(request.Query["fueraDeCaja"].FirstOrDefault()) || request.HasFormContentType && Si(request.Form["fueraDeCaja"].FirstOrDefault());
    }

    private static async Task<IResult> Analizar(HttpRequest request, ClaimsPrincipal user, AppDbContext db, CancellationToken ct, string? formato = null)
    {
        var (lectura, archivo, error, _) = await LeerArchivo(request, ct);
        if (error is not null) return error;
        var reporte = await ImportadorPlanillaService.Ejecutar(db, user, lectura!, archivo, aplicar: false, FechaArgentina.Hoy(), ct, GuardarFueraDeCaja(request));
        return string.Equals(formato, "csv", StringComparison.OrdinalIgnoreCase)
            ? Results.File(ImportadorPlanillaService.Csv(reporte), "text/csv; charset=utf-8", $"analisis-planilla-{FechaArgentina.Hoy():yyyy-MM-dd}.csv")
            : Results.Ok(reporte);
    }

    private static async Task<IResult> Importar(HttpRequest request, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var (lectura, archivo, error, confirmo) = await LeerArchivo(request, ct);
        if (error is not null) return error;
        if (!confirmo)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["confirmo"] = ["Confirmá la importación (confirmo = true)."] });
        return Results.Ok(await ImportadorPlanillaService.Ejecutar(db, user, lectura!, archivo, aplicar: true, FechaArgentina.Hoy(), ct, GuardarFueraDeCaja(request)));
    }

    private static async Task<IResult> Deshacer(DeshacerRequest? r, HttpRequest request, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        if (r?.Confirmo != true)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["confirmo"] = ["Confirmá que querés deshacer la importación (confirmo = true)."] });
        return Results.Ok(await ImportadorPlanillaService.Deshacer(db, user, ct));
    }
}
