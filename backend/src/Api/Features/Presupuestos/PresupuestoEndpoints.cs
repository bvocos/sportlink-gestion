using Api.Shared.Database;
using Api.Features.Auth;
using Api.Shared.Common;
using System.Data;
using System.Globalization;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace Api.Features.Presupuestos;

public record PresupuestoLineaRequest(Guid TipoCespedId, string? Color, decimal CantidadM2, decimal PrecioContadoM2, decimal PrecioFinanciadoM2);
public record EntregaSugeridaLineaRequest(Guid TipoCespedId, decimal CantidadM2);
public record EntregaSugeridaRequest(List<EntregaSugeridaLineaRequest> Lineas);
public record PresupuestoRequest(Guid ClienteId, DateOnly Fecha, DateOnly ValidezHasta, decimal DescuentoContadoPorcentaje,
    decimal IvaContadoPorcentaje, decimal IvaFinanciadoPorcentaje, decimal EntregaFinanciada,
    string? Observaciones, List<PresupuestoLineaRequest> Lineas, Guid? DepositoId = null);

public static class PresupuestoEndpoints
{
    internal static int NextBudgetNumber(int? currentMaximum) => (currentMaximum ?? 0) + 1;

    public static void MapPresupuestoEndpoints(this IEndpointRouteBuilder app)
    {
        QuestPDF.Settings.License = LicenseType.Evaluation;
        var g = app.MapGroup("/api/presupuestos").WithTags("Presupuestos");
        g.MapGet("/", List).RequirePermiso("presupuestos", "ver"); g.MapGet("/filtros", Filters).RequirePermiso("presupuestos", "ver"); g.MapPost("/entrega-sugerida", SuggestedDownPayment).RequirePermiso("presupuestos", "ver"); g.MapGet("/{id:guid}", Get).RequirePermiso("presupuestos", "ver"); g.MapPost("/", Create).RequirePermiso("presupuestos", "crear"); g.MapPut("/{id:guid}", Update).RequirePermiso("presupuestos", "editar");
        g.MapDelete("/{id:guid}", Delete).RequirePermiso("presupuestos", "eliminar"); g.MapGet("/{id:guid}/pdf", Pdf).RequirePermiso("presupuestos", "ver");
    }

    internal static IQueryable<Presupuesto> VisibleQuery(IQueryable<Presupuesto> query, ClaimsPrincipal user) =>
        query.WhereVisibleParaUsuario(user);
    private static IQueryable<Presupuesto> Query(AppDbContext db, ClaimsPrincipal user) => VisibleQuery(db.Presupuestos.AsNoTracking().Include(x => x.Cliente).Include(x => x.Lineas), user);
    private static object Dto(Presupuesto x)
    {
        var totals = PresupuestoCalculator.Calculate(x);
        return new { x.Id, x.Numero, x.SucursalId, x.DepositoId, x.ClienteId, cliente = $"{x.Cliente.Nombre} {x.Cliente.Apellido}".Trim(), x.Fecha, x.ValidezHasta, estado = x.Estado.ToString(),
            x.DescuentoContadoPorcentaje, x.IvaContadoPorcentaje, x.IvaFinanciadoPorcentaje, x.EntregaFinanciada, x.Observaciones,
            totals.SubtotalContado, totals.SubtotalFinanciado, totals.TotalContado, totals.TotalFinanciado, totals.EntregaInicial, totals.SaldoFinanciado,
            lineas = x.Lineas.Select(l => new { l.Id, l.TipoCespedId, l.Producto, l.Descripcion, l.DescripcionPresupuesto, l.EspecificacionesPresupuesto, l.FichaTecnicaUrl, l.Color, l.CantidadM2, l.PrecioContadoM2, l.PrecioFinanciadoM2, l.TotalContado, l.TotalFinanciado }) };
    }
    private static async Task<IResult> List(ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var presupuestos = await Query(db, user).OrderByDescending(x => x.Numero).ToListAsync(ct);
        var sucursalId = user.SucursalId();
        // Sin seguimiento habilitado el listado queda idéntico; con seguimiento se agrega el bloque "seguimiento".
        if (!sucursalId.HasValue || !await SucursalConfigService.UsaSeguimientoPresupuestos(db, sucursalId.Value, ct))
            return Results.Ok(presupuestos.Select(Dto));
        var bloques = await SeguimientoEndpoints.BloquesListado(db, presupuestos,
            await SeguimientoEndpoints.Desde(db, sucursalId.Value, ct), ct);
        return Results.Ok(presupuestos.Select(x =>
        {
            var nodo = System.Text.Json.JsonSerializer.SerializeToNode(Dto(x), ListadoJson)!.AsObject();
            nodo["seguimiento"] = System.Text.Json.JsonSerializer.SerializeToNode(bloques[x.Id], ListadoJson);
            return nodo;
        }));
    }
    // Mismas opciones que la API (camelCase y enums como texto).
    private static readonly System.Text.Json.JsonSerializerOptions ListadoJson =
        new(System.Text.Json.JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
    private static async Task<IResult> Filters(ClaimsPrincipal user, AppDbContext db, CancellationToken ct) { var depositIds = SucursalDepositoService.VisibleDeposits(db.Depositos.AsNoTracking().Where(x => x.Activo), user).Select(x => x.Id); return Results.Ok(new {
        clientes = await db.Clientes.AsNoTracking().WhereVisibleParaUsuario(user).OrderBy(x => x.Apellido).ThenBy(x => x.Nombre)
            .Select(x => new { x.Id, nombreCompleto = (x.Nombre + " " + x.Apellido).Trim(), x.Telefono, x.Localidad, x.Provincia }).ToListAsync(ct),
        depositos = await SucursalDepositoService.VisibleDeposits(db.Depositos.AsNoTracking().Where(x => x.Activo), user).OrderBy(x => x.Nombre).Select(x => new { x.Id, x.Nombre }).ToListAsync(ct),
        productos = await db.TiposCesped.AsNoTracking().Where(x => x.Activo && (depositIds.Contains(x.DepositoId) || x.Depositos.Any(d => depositIds.Contains(d.DepositoId)))).OrderBy(x => x.Nombre).Select(x => new { x.Id, x.DepositoId, depositoIds = x.Depositos.Select(d => d.DepositoId).ToArray(), x.Nombre, x.Descripcion, x.DescripcionPresupuesto, x.EspecificacionesPresupuesto, x.FichaTecnicaUrl, x.PrecioContadoM2, x.PrecioFinanciadoM2, x.ColoresJson }).ToListAsync(ct)
    }); }
    private static async Task<IResult> SuggestedDownPayment(EntregaSugeridaRequest request, ClaimsPrincipal user,
        AppDbContext db, CancellationToken ct)
    {
        if (request.Lineas is null || request.Lineas.Count == 0)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["lineas"] = ["Agregá al menos un producto."] });
        if (request.Lineas.Any(x => x.TipoCespedId == Guid.Empty || x.CantidadM2 <= 0))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["lineas"] = ["Todos los productos deben tener una cantidad de metros mayor que cero."] });
        if (!user.SucursalId().HasValue)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["sucursalId"] = ["Elegí una sucursal activa para calcular la entrega inicial."] });

        var productIds = request.Lineas.Select(x => x.TipoCespedId).Distinct().ToArray();
        var products = await SucursalDepositoService.VisibleProducts(
                db.TiposCesped.AsNoTracking().Where(x => x.Activo && productIds.Contains(x.Id)), user,
                db.Depositos.AsNoTracking().Where(x => x.Activo))
            .Select(x => new { x.Id, x.CostoM2 })
            .ToDictionaryAsync(x => x.Id, ct);
        if (products.Count != productIds.Length)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["lineas"] = ["Uno de los productos no existe o no está disponible en la sucursal activa."] });

        var amount = request.Lineas.Sum(x => products[x.TipoCespedId].CostoM2 * x.CantidadM2);
        return Results.Ok(new { entregaSugerida = decimal.Round(amount, 2, MidpointRounding.AwayFromZero) });
    }
    private static async Task<IResult> Get(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) { var x = await Query(db, user).SingleOrDefaultAsync(x => x.Id == id, ct); return x is null ? Results.NotFound() : Results.Ok(Dto(x)); }

    private static string? Validate(PresupuestoRequest r)
    {
        if (r.ClienteId == Guid.Empty) return "Seleccioná un cliente.";
        if (r.Lineas.Count == 0 || r.Lineas.Any(x => x.CantidadM2 <= 0 || x.PrecioContadoM2 <= 0 || x.PrecioFinanciadoM2 <= 0)) return "Agregá al menos un producto con metros y precios válidos.";
        if (r.DescuentoContadoPorcentaje is < 0 or > 100 || r.IvaContadoPorcentaje < 0 || r.IvaFinanciadoPorcentaje < 0) return "Revisá descuentos e impuestos.";
        if (r.EntregaFinanciada < 0) return "Revisá la financiación.";
        var totalFinanciado = r.Lineas.Sum(x => x.CantidadM2 * x.PrecioFinanciadoM2);
        if (r.EntregaFinanciada > totalFinanciado) return "La entrega inicial no puede superar el total financiado.";
        return null;
    }
    private static async Task Apply(Presupuesto p, PresupuestoRequest r, AppDbContext db, CancellationToken ct)
    {
        p.ClienteId = r.ClienteId; p.Fecha = r.Fecha; p.ValidezHasta = r.Fecha.AddDays(1); p.DescuentoContadoPorcentaje = r.DescuentoContadoPorcentaje;
        p.IvaContadoPorcentaje = r.IvaContadoPorcentaje; p.IvaFinanciadoPorcentaje = r.IvaFinanciadoPorcentaje; p.EntregaFinanciada = r.EntregaFinanciada;
        p.Observaciones = r.Observaciones?.Trim();
        var ids = r.Lineas.Select(x => x.TipoCespedId).Distinct().ToArray();
        var products = await db.TiposCesped.Where(x => ids.Contains(x.Id) && (x.DepositoId == p.DepositoId || x.Depositos.Any(d => d.DepositoId == p.DepositoId))).ToDictionaryAsync(x => x.Id, ct);
        var replacements = new List<PresupuestoLinea>();
        foreach (var l in r.Lineas)
        {
            if (!products.TryGetValue(l.TipoCespedId, out var product)) throw new InvalidOperationException("Uno de los productos no existe.");
            replacements.Add(new PresupuestoLinea { TipoCespedId = product.Id, Producto = product.Nombre, Descripcion = product.Descripcion, DescripcionPresupuesto = string.IsNullOrWhiteSpace(product.DescripcionPresupuesto) ? product.Descripcion : product.DescripcionPresupuesto, EspecificacionesPresupuesto = product.EspecificacionesPresupuesto, FichaTecnicaUrl = product.FichaTecnicaUrl,
                Color = l.Color?.Trim(), CantidadM2 = l.CantidadM2, PrecioContadoM2 = l.PrecioContadoM2, PrecioFinanciadoM2 = l.PrecioFinanciadoM2,
                TotalContado = decimal.Round(l.CantidadM2 * l.PrecioContadoM2, 2), TotalFinanciado = decimal.Round(l.CantidadM2 * l.PrecioFinanciadoM2, 2) });
        }
        ReplaceLines(p, replacements, db);
    }

    internal static void ReplaceLines(Presupuesto presupuesto, IReadOnlyCollection<PresupuestoLinea> replacements, AppDbContext db)
    {
        var existingLines = presupuesto.Lineas.ToList();
        presupuesto.Lineas.Clear();
        db.PresupuestoLineas.RemoveRange(existingLines);
        presupuesto.Lineas.AddRange(replacements);
        if (db.Entry(presupuesto).State != EntityState.Detached)
            db.PresupuestoLineas.AddRange(replacements);
    }
    private static async Task<IResult> Create(PresupuestoRequest r, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var error = Validate(r); if (error is not null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["presupuesto"] = [error] });
        var sucursalId = user.SucursalId(); var depositoId = r.DepositoId ?? await SucursalDepositoService.GetOwnDepositId(user, db, ct);
        if (!sucursalId.HasValue || !depositoId.HasValue || !await SucursalDepositoService.CanUseDeposit(user, db, depositoId.Value, ct))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["depositoId"] = ["Seleccioná un depósito activo de la sucursal."] });
        if (!await db.Clientes.AnyAsync(x => x.Id == r.ClienteId && x.SucursalId == sucursalId.Value, ct))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["clienteId"] = ["El cliente no pertenece a la sucursal activa."] });
        Presupuesto? created = null;
        var attempt = 0;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            PrepareCreateAttempt(db, ref attempt);

            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            // Serializa las altas de esta sucursal incluso cuando todavía no existen presupuestos
            // (MAX sobre un conjunto vacío no garantiza por sí solo un bloqueo de rango estable).
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM \"Sucursales\" WHERE \"Id\" = {sucursalId.Value} FOR UPDATE", ct);
            var currentMaximum = await db.Presupuestos.IgnoreQueryFilters()
                .Where(x => x.SucursalId == sucursalId.Value)
                .MaxAsync(x => (int?)x.Numero, ct);
            var presupuesto = new Presupuesto
            {
                SucursalId = sucursalId.Value,
                DepositoId = depositoId.Value,
                Numero = NextBudgetNumber(currentMaximum)
            };
            await Apply(presupuesto, r, db, ct);
            db.Add(presupuesto);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            created = presupuesto;
        });

        return Results.Created($"/api/presupuestos/{created!.Id}", new { created.Id, created.Numero });
    }

    internal static void PrepareCreateAttempt(AppDbContext db, ref int attempt)
    {
        if (attempt++ > 0)
            db.ChangeTracker.Clear();
    }
    private static async Task<IResult> Update(Guid id, PresupuestoRequest r, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var error = Validate(r); if (error is not null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["presupuesto"] = [error] });
        var p = await db.Presupuestos.Include(x => x.Lineas).WhereVisibleParaUsuario(user).SingleOrDefaultAsync(x => x.Id == id, ct); if (p is null) return Results.NotFound();
        if (r.DepositoId.HasValue && r.DepositoId.Value != p.DepositoId)
        {
            if (!await SucursalDepositoService.CanUseDeposit(user, db, r.DepositoId.Value, ct))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["depositoId"] = ["Seleccioná un depósito activo de la sucursal."] });
            p.DepositoId = r.DepositoId.Value;
        }
        if (!await db.Clientes.AnyAsync(x => x.Id == r.ClienteId && x.SucursalId == p.SucursalId, ct))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["clienteId"] = ["El cliente no pertenece a la sucursal activa."] });
        await Apply(p, r, db, ct); await db.SaveChangesAsync(ct); return Results.NoContent();
    }
    // La secuencia no se renumera al borrar. Si se elimina el último presupuesto, max+1 permite reutilizar ese número.
    private static async Task<IResult> Delete(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) { var p = await db.Presupuestos.WhereVisibleParaUsuario(user).SingleOrDefaultAsync(x => x.Id == id, ct); if (p is null) return Results.NotFound(); db.Remove(p); await db.SaveChangesAsync(ct); return Results.NoContent(); }

    private static async Task<IResult> Pdf(Guid id, ClaimsPrincipal user, AppDbContext db, IWebHostEnvironment env,
        SucursalBrandingService brandingService, ILoggerFactory loggerFactory, HttpContext http, CancellationToken ct)
    {
        var p = await Query(db, user).SingleOrDefaultAsync(x => x.Id == id, ct); if (p is null) return Results.NotFound();
        var branding = await brandingService.GetAsync(p.SucursalId, ct); if (branding is null) return Results.NotFound();
        byte[] bytes;
        try { bytes = PresupuestoPdf.Generate(p, Path.Combine(env.ContentRootPath, "Assets"), branding); }
        catch (Exception ex) when (branding.Logo is not null)
        {
            loggerFactory.CreateLogger("PresupuestoPdf").LogWarning(ex,
                "No se pudo decodificar el logo de la sucursal {SucursalId}; se generará el presupuesto con texto.", p.SucursalId);
            bytes = PresupuestoPdf.Generate(p, Path.Combine(env.ContentRootPath, "Assets"), branding with { Logo = null, LogoContentType = null });
        }
        http.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        return Results.File(bytes, "application/pdf", $"Presupuesto-{p.Numero:00000}.pdf");
    }
}

internal sealed record PresupuestoTotales(decimal SubtotalContado, decimal SubtotalFinanciado, decimal TotalContado, decimal TotalFinanciado, decimal EntregaInicial, decimal SaldoFinanciado);
internal static class PresupuestoCalculator
{
    internal static PresupuestoTotales Calculate(Presupuesto p)
    {
        var subtotalContado = p.Lineas.Sum(x => x.TotalContado); var subtotalFinanciado = p.Lineas.Sum(x => x.TotalFinanciado);
        var contado = subtotalContado * (1 - p.DescuentoContadoPorcentaje / 100m);
        var financiado = subtotalFinanciado;
        var entregaInicial = p.EntregaFinanciada;
        return new(subtotalContado, subtotalFinanciado, contado, financiado, entregaInicial, financiado - entregaInicial);
    }
}

internal static class PresupuestoPdf
{
    private const string Green = "#173F32"; private const string Lime = "#79C817"; private const string Orange = "#F04A22";
    // La opción contado muestra solo el descuento: el IVA no se informa en el comprobante.
    private static readonly CultureInfo Argentina = CultureInfo.GetCultureInfo("es-AR");
    internal static string CashDetailText(Presupuesto p) => $"Descuento {p.DescuentoContadoPorcentaje.ToString("N2", Argentina)}%";
    internal const string CashPaymentText ="Pago de contado en dólar billete o pesos en efectivo a cotización del dólar blue.";
    internal const string ListPriceTitle = "PRECIO DE LISTA";
    internal const string CashPriceTitle = "PRECIO CONTADO";
    internal static string ListPriceInitialText(decimal value) => $"Entrega inicial: {Usd(value)}";
    internal static string ListPriceBalanceText(decimal value) => $"Saldo a financiar: {Usd(value)}";
    internal const string PaymentClarificationText = "Opción contado: pago de contado en dólar billete o pesos en efectivo a cotización del dólar blue. Precio de lista: valores en dólares; las cuotas abonadas en pesos toman la cotización de venta del dólar blue del día del pago.";
    private static string Usd(decimal value) => $"USD {value.ToString("N2", Argentina)}";

    // Textos estándar del bloque "Financiación y aclaraciones" y de la validez. Cada sucursal puede
    // reemplazarlos desde Sucursales → Textos del presupuesto; si no los carga, se usan estos.
    // Los presupuestos no guardan copia de estos textos: el PDF se arma al descargarlo, así que un
    // presupuesto ya emitido que se vuelve a descargar después de cambiar la sucursal muestra los textos nuevos.
    internal const string DefaultFinanciacionText = "El saldo a financiar se puede dividir en hasta 6 cuotas mediante cheque, cuotas mensuales en dólares o pesos con cotización al día del pago, link de pago o tarjeta de crédito.";
    internal const string DefaultEntregaText = "Entrega en 15 días o en el acto, según disponibilidad de stock.";
    internal const string DefaultGarantiaText = "Garantía del producto: 5 años.";
    internal const string DefaultValidezText = "24 horas desde la emisión";
    internal static string FinanciacionText(SucursalBranding b) => OrDefault(b.PresupuestoTextoFinanciacion, DefaultFinanciacionText);
    internal static string EntregaText(SucursalBranding b) => OrDefault(b.PresupuestoTextoEntrega, DefaultEntregaText);
    internal static string GarantiaText(SucursalBranding b) => OrDefault(b.PresupuestoTextoGarantia, DefaultGarantiaText);
    internal static string ValidezText(SucursalBranding b) => OrDefault(b.PresupuestoTextoValidez, DefaultValidezText);
    private static string OrDefault(string? value, string fallback) => SucursalTextosPresupuesto.Normalize(value) ?? fallback;

    public static byte[] Generate(Presupuesto p, string assets, SucursalBranding branding)
    {
        QuestPDF.Settings.License = LicenseType.Evaluation;
        var totals = PresupuestoCalculator.Calculate(p); var cash = totals.TotalContado; var financed = totals.TotalFinanciado; var financedBalance = totals.SaldoFinanciado;
        return Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4); page.Margin(0); page.DefaultTextStyle(x => x.FontFamily("Arial").FontSize(8).FontColor(Colors.Grey.Darken4));
                page.Background().Image(Path.Combine(assets, "presupuesto-cover-padel.png")).FitUnproportionally();
                page.Content().Background("#8A081712").Padding(24).ScaleToFit().Column(c =>
                {
                    c.Spacing(7);
                    c.Item().Row(r =>
                    {
                        if (branding.Logo is not null)
                            r.ConstantItem(145).Height(42).AlignMiddle()
                                .Image(branding.Logo).FitArea();
                        else
                            r.ConstantItem(145).Height(42).AlignMiddle().Text(branding.RazonSocial).FontSize(15).FontColor(Colors.White).Bold();
                        r.RelativeItem().AlignRight().Column(x => { x.Item().Text("PRESUPUESTO").FontSize(14).FontColor(Lime).Bold(); x.Item().Text($"N.º {p.Numero:00000}").FontSize(10).FontColor(Colors.White); });
                    });
                    c.Item().Text("Césped sintético premium").FontSize(20).FontColor(Colors.White).Bold();
                    c.Item().Background("#CFFFFFFF").Padding(13).Column(box =>
                    {
                        box.Spacing(4); box.Item().Text($"Cliente: {p.Cliente.Nombre} {p.Cliente.Apellido}").FontSize(12).Bold().FontColor(Green);
                        box.Item().Text($"Fecha: {p.Fecha:dd/MM/yyyy}   ·   Validez: {ValidezText(branding)}").FontSize(8).FontColor(Green);
                        foreach (var l in p.Lineas.Where(x => !string.IsNullOrWhiteSpace(x.DescripcionPresupuesto) || !string.IsNullOrWhiteSpace(x.EspecificacionesPresupuesto) || !string.IsNullOrWhiteSpace(x.FichaTecnicaUrl)))
                        {
                            box.Item().PaddingTop(4).LineHorizontal(1).LineColor("#C5D3C9");
                            box.Item().Text($"Descripción general · {l.Producto}").FontSize(10).Bold().FontColor(Orange);
                            if (!string.IsNullOrWhiteSpace(l.DescripcionPresupuesto)) box.Item().Text(l.DescripcionPresupuesto!).FontSize(7.5f).LineHeight(1.08f);
                            if (!string.IsNullOrWhiteSpace(l.FichaTecnicaUrl)) box.Item().Hyperlink(l.FichaTecnicaUrl!).Text("• Ficha técnica adjunta: VER FICHA TÉCNICA").FontSize(7.5f).FontColor(Colors.Blue.Medium).Underline();
                            if (!string.IsNullOrWhiteSpace(l.EspecificacionesPresupuesto)) { box.Item().Text("Cotización técnica").FontSize(9).Bold().FontColor(Orange); box.Item().Text(l.EspecificacionesPresupuesto!).FontSize(7.5f).LineHeight(1.05f); }
                        }
                        box.Item().PaddingTop(5).Table(t =>
                        {
                            t.ColumnsDefinition(x => { x.RelativeColumn(3); x.RelativeColumn(); });
                            t.Header(h => { foreach (var s in new[] { "Producto", "Metros solicitados" }) h.Cell().Background(Green).Padding(4).Text(s).FontSize(7).FontColor(Colors.White).Bold(); });
                            foreach (var l in p.Lineas) { t.Cell().BorderBottom(1).BorderColor("#DDE5DF").Padding(4).Text(l.Producto).FontSize(7.5f); t.Cell().BorderBottom(1).BorderColor("#DDE5DF").Padding(4).AlignRight().Text($"{l.CantidadM2.ToString("N2", Argentina)} m²").FontSize(7.5f).Bold(); }
                        });
                        box.Item().PaddingTop(5).Row(r =>
                        {
                            r.RelativeItem().Background(Green).Padding(9).Column(x => { x.Item().Text(ListPriceTitle).FontColor(Lime).Bold(); x.Item().Text(Usd(financed)).FontSize(16).Bold().FontColor(Colors.White); x.Item().Text(ListPriceInitialText(totals.EntregaInicial)).FontSize(7).FontColor(Colors.White); x.Item().Text(ListPriceBalanceText(financedBalance)).FontSize(7).FontColor(Colors.Grey.Lighten2); });
                            r.ConstantItem(8); r.RelativeItem().Border(1).BorderColor(Lime).Padding(9).Column(x => { x.Item().Text(CashPriceTitle).FontColor(Green).Bold(); x.Item().Text(Usd(cash)).FontSize(16).Bold().FontColor(Green); x.Item().Text(CashDetailText(p)).FontSize(7).FontColor(Colors.Grey.Darken1); x.Item().Text(CashPaymentText).FontSize(7).FontColor(Colors.Grey.Darken1); });
                        });
                        box.Item().Text("Importes expresados exclusivamente en dólares estadounidenses (USD).").FontSize(7).Bold().FontColor(Orange);
                        box.Item().Background("#A8F5F5F5").Padding(7).Column(x =>
                        {
                            x.Spacing(2);
                            x.Item().Text("Financiación y aclaraciones").FontSize(8).Bold().FontColor(Green);
                            x.Item().Text(FinanciacionText(branding)).FontSize(7);
                            x.Item().Text($"• {PaymentClarificationText}").FontSize(7);
                            x.Item().Text($"• {EntregaText(branding)}").FontSize(7);
                            x.Item().Text("• Validez de la oferta sujeta a modificaciones según la variación del dólar.").FontSize(7);
                            x.Item().Text($"• {GarantiaText(branding)}").FontSize(7);
                            x.Item().Text("• El cliente deberá aportar ayuda local permanente.").FontSize(7);
                        });
                        if (!string.IsNullOrWhiteSpace(p.Observaciones)) box.Item().Background("#A8F5F5F5").Padding(7).Column(x => { x.Item().Text("Observaciones").FontSize(8).Bold(); x.Item().Text(p.Observaciones!).FontSize(7); });
                    });
                });
                var footer = string.Join(" · ", new[] { branding.RazonSocial, branding.Domicilio, branding.Telefono, branding.Email }
                    .Where(x => !string.IsNullOrWhiteSpace(x)));
                page.Footer().PaddingHorizontal(24).PaddingBottom(12).Text(footer).FontSize(7).FontColor(Colors.White).Bold();
            });
        }).GeneratePdf();
    }
}
