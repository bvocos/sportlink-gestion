using System.Globalization;
using Api.Features.Presupuestos;
using Api.Shared.Database;
using Api.Shared.Common;
using Microsoft.EntityFrameworkCore;

namespace Api.Tests;

public sealed class PresupuestoPdfTests
{
    [Fact]
    public void PdfPaymentTexts_ClarifyCashInUsdBillsAndFinancedPesoConversion()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            Assert.Equal("Pago de contado en dólar billete o pesos en efectivo a cotización del dólar blue.", PresupuestoPdf.CashPaymentText);
            Assert.Contains("Opción contado: pago de contado en dólar billete o pesos en efectivo a cotización del dólar blue.", PresupuestoPdf.PaymentClarificationText);
            Assert.Equal("PRECIO DE LISTA", PresupuestoPdf.ListPriceTitle);
            Assert.Equal("PRECIO CONTADO", PresupuestoPdf.CashPriceTitle);
            Assert.Contains("Precio de lista: valores en dólares", PresupuestoPdf.PaymentClarificationText);
            Assert.Equal("Entrega inicial: USD 1.000,00", PresupuestoPdf.ListPriceInitialText(1000));
            Assert.Equal("Saldo a financiar: USD 2.500,00", PresupuestoPdf.ListPriceBalanceText(2500));
            Assert.DoesNotContain("IVA", PresupuestoPdf.ListPriceInitialText(1000));
            Assert.DoesNotContain("IVA", PresupuestoPdf.ListPriceBalanceText(2500));
            Assert.Contains("cotización de venta del dólar blue del día del pago", PresupuestoPdf.PaymentClarificationText);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData(5, 6)]
    public void NextBudgetNumber_IncrementsTheCurrentBranchMaximum(int? currentMaximum, int expected) =>
        Assert.Equal(expected, PresupuestoEndpoints.NextBudgetNumber(currentMaximum));

    [Fact]
    public void PrepareCreateAttempt_ClearsTrackedEntitiesOnlyOnRetry()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=StateOnly;Username=x;Password=x")
            .Options;
        using var db = new AppDbContext(options);
        var attempt = 0;

        PresupuestoEndpoints.PrepareCreateAttempt(db, ref attempt);
        db.Add(new Presupuesto());
        Assert.Single(db.ChangeTracker.Entries());

        PresupuestoEndpoints.PrepareCreateAttempt(db, ref attempt);

        Assert.Empty(db.ChangeTracker.Entries());
        Assert.Equal(2, attempt);
    }

    [Fact]
    public void ReplaceLines_DeletesEveryExistingLineAndAddsAllReplacements()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=StateOnly;Username=x;Password=x")
            .Options;
        using var db = new AppDbContext(options);
        var first = new PresupuestoLinea { Producto = "Anterior 1" };
        var second = new PresupuestoLinea { Producto = "Anterior 2" };
        var quote = new Presupuesto { Lineas = [first, second] };
        db.Attach(quote);
        var replacement = new PresupuestoLinea { Producto = "Nuevo" };

        PresupuestoEndpoints.ReplaceLines(quote, [replacement], db);

        Assert.Equal(EntityState.Deleted, db.Entry(first).State);
        Assert.Equal(EntityState.Deleted, db.Entry(second).State);
        Assert.Equal(EntityState.Added, db.Entry(replacement).State);
        Assert.Equal([replacement], quote.Lineas);
    }

    [Fact]
    public void CashOption_ShowsDiscountButNotVat()
    {
        var quote = new Presupuesto { DescuentoContadoPorcentaje = 5, IvaContadoPorcentaje = 10.5m };
        var text = PresupuestoPdf.CashDetailText(quote);
        Assert.StartsWith("Descuento 5", text);
        Assert.DoesNotContain("IVA", text);
        Assert.DoesNotContain("10", text);
    }

    [Fact]
    public void Totals_UseConfiguredPricesWithoutAddingInformationalTaxPercentages()
    {
        var quote = new Presupuesto { DescuentoContadoPorcentaje = 5, IvaContadoPorcentaje = 10.5m, IvaFinanciadoPorcentaje = 21, EntregaFinanciada = 1000,
            Lineas = [new PresupuestoLinea { CantidadM2 = 200, PrecioContadoM2 = 21.5m, PrecioFinanciadoM2 = 23, TotalContado = 4300, TotalFinanciado = 4600 }] };
        var totals = PresupuestoCalculator.Calculate(quote);
        Assert.Equal(4300, totals.SubtotalContado); Assert.Equal(4600, totals.SubtotalFinanciado);
        Assert.Equal(4085, totals.TotalContado); Assert.Equal(4600, totals.TotalFinanciado);
        Assert.Equal(1000, totals.EntregaInicial); Assert.Equal(3600, totals.SaldoFinanciado);
    }

    [Fact]
    public void Pdf_IsGeneratedWithCommercialOptions()
    {
        var quote = new Presupuesto
        {
            Numero = 27, Fecha = new DateOnly(2026, 8, 31), ValidezHasta = new DateOnly(2026, 9, 15),
            Cliente = new Cliente { Nombre = "Cliente", Apellido = "de Prueba" },
            DescuentoContadoPorcentaje = 5, IvaContadoPorcentaje = 10.5m, IvaFinanciadoPorcentaje = 21,
            EntregaFinanciada = 3600, Observaciones = "Flete e instalación a coordinar.",
            Lineas = [new PresupuestoLinea { Producto = "Padelgrass", Descripcion = "Césped sintético deportivo premium.", DescripcionPresupuesto = "Es el césped sintético ideal para campos deportivos que requieren alto rendimiento y durabilidad. Desarrollado con hilos monofilamento y fibrilados, ofrece resistencia al desgaste, comodidad para el jugador y rendimiento constante durante todo el partido. Su superficie uniforme garantiza seguridad y una larga vida útil.", EspecificacionesPresupuesto = "Ancho del rollo: 4 m\nLargo del rollo: 25 m\nAltura de hilo: 50 mm\nAltura total: 52 mm\nCalidad: Premium\nColor de hilo: A consultar", FichaTecnicaUrl = "https://example.com/ficha.pdf", Color = "Verde", CantidadM2 = 200, PrecioContadoM2 = 21.5m, PrecioFinanciadoM2 = 23, TotalContado = 4300, TotalFinanciado = 4600 }]
        };
        var assets = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/Api/Assets"));
        var branding = new SucursalBranding(Guid.NewGuid(), "EMPRESA DE PRUEBA", "Calle 1", "Córdoba", "", "test@example.com", "", null, null);
        var pdf = PresupuestoPdf.Generate(quote, assets, branding);
        Assert.True(pdf.Length > 50_000); Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        var pdfStructure = System.Text.Encoding.ASCII.GetString(pdf);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(pdfStructure, @"/Type\s*/Page(?!s)"));
        Assert.Matches(@"/Subtype\s*/Link", pdfStructure);
        var output = Environment.GetEnvironmentVariable("SPORTLINK_PDF_SAMPLE");
        if (!string.IsNullOrWhiteSpace(output)) File.WriteAllBytes(output, pdf);
    }
}

/// <summary>Textos del presupuesto configurables por sucursal (financiación, entrega, garantía y validez).</summary>
public sealed class PresupuestoTextosSucursalTests
{
    internal const string FinanciacionBa = "El saldo a financiar se puede dividir en hasta 6 cuotas mediante cheque o cuotas mensuales en dólares o pesos con cotización al día del pago.";
    internal const string EntregaBa = "Entrega a coordinar.";
    internal const string GarantiaBa = "Garantía del producto: 3 años.";

    private static SucursalBranding Sin(Guid? id = null) =>
        new(id ?? Guid.NewGuid(), "EMPRESA DE PRUEBA", "Calle 1", "Córdoba", "", "test@example.com", "", null, null);
    private static SucursalBranding BuenosAires(Guid? id = null, string? validez = null) => Sin(id) with
    {
        PresupuestoTextoFinanciacion = FinanciacionBa, PresupuestoTextoEntrega = EntregaBa,
        PresupuestoTextoGarantia = GarantiaBa, PresupuestoTextoValidez = validez
    };

    [Fact]
    public void SinTextosCargados_DevuelveExactamenteLosTextosActuales()
    {
        var b = Sin();
        Assert.Equal("El saldo a financiar se puede dividir en hasta 6 cuotas mediante cheque, cuotas mensuales en dólares o pesos con cotización al día del pago, link de pago o tarjeta de crédito.", PresupuestoPdf.FinanciacionText(b));
        Assert.Equal("Entrega en 15 días o en el acto, según disponibilidad de stock.", PresupuestoPdf.EntregaText(b));
        Assert.Equal("Garantía del producto: 5 años.", PresupuestoPdf.GarantiaText(b));
        Assert.Equal("24 horas desde la emisión", PresupuestoPdf.ValidezText(b));
        // En blanco cuenta como no cargado.
        var blanco = b with { PresupuestoTextoEntrega = "   ", PresupuestoTextoGarantia = "" };
        Assert.Equal(PresupuestoPdf.DefaultEntregaText, PresupuestoPdf.EntregaText(blanco));
        Assert.Equal(PresupuestoPdf.DefaultGarantiaText, PresupuestoPdf.GarantiaText(blanco));
    }

    [Fact]
    public void ConTextosDeBuenosAires_DevuelveLosNuevos()
    {
        var b = BuenosAires(validez: "10 días desde la emisión");
        Assert.Equal(FinanciacionBa, PresupuestoPdf.FinanciacionText(b));
        Assert.DoesNotContain("link de pago", PresupuestoPdf.FinanciacionText(b));
        Assert.DoesNotContain("tarjeta de crédito", PresupuestoPdf.FinanciacionText(b));
        Assert.Equal("Entrega a coordinar.", PresupuestoPdf.EntregaText(b));
        Assert.Equal("Garantía del producto: 3 años.", PresupuestoPdf.GarantiaText(b));
        Assert.Equal("10 días desde la emisión", PresupuestoPdf.ValidezText(b));
        // Sin validez cargada, Buenos Aires mantiene la estándar.
        Assert.Equal(PresupuestoPdf.DefaultValidezText, PresupuestoPdf.ValidezText(BuenosAires()));
        // Texto plano en una línea aunque llegue con saltos.
        Assert.Equal("Entrega a coordinar.", PresupuestoPdf.EntregaText(b with { PresupuestoTextoEntrega = "Entrega\r\na  coordinar." }));
    }

    [Fact]
    public void Aislamiento_CadaSucursalUsaSusTextos()
    {
        var sf = Sin(); var ba = BuenosAires();
        Assert.Equal(PresupuestoPdf.DefaultEntregaText, PresupuestoPdf.EntregaText(sf));
        Assert.Equal(EntregaBa, PresupuestoPdf.EntregaText(ba));
        Assert.Equal(PresupuestoPdf.DefaultGarantiaText, PresupuestoPdf.GarantiaText(sf));
        Assert.Equal(GarantiaBa, PresupuestoPdf.GarantiaText(ba));
        var pdfSf = Generate(sf, "SPORTLINK_PDF_SAMPLE_SF"); var pdfBa = Generate(ba, "SPORTLINK_PDF_SAMPLE_BA");
        Assert.NotEqual(pdfSf.Length, 0); Assert.NotEqual(pdfBa.Length, 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Pdf_SeGeneraEnUnaPagina_ConTextosDeBuenosAiresYConTextosAlMaximo(bool alMaximo)
    {
        var b = alMaximo
            ? Sin() with
            {
                PresupuestoTextoFinanciacion = Largo(SucursalTextosPresupuesto.MaxFinanciacion),
                PresupuestoTextoEntrega = Largo(SucursalTextosPresupuesto.MaxEntrega),
                PresupuestoTextoGarantia = Largo(SucursalTextosPresupuesto.MaxGarantia),
                PresupuestoTextoValidez = Largo(SucursalTextosPresupuesto.MaxValidez)
            }
            : BuenosAires();
        var pdf = Generate(b, alMaximo ? "SPORTLINK_PDF_SAMPLE_MAX" : null);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(System.Text.Encoding.ASCII.GetString(pdf), @"/Type\s*/Page(?!s)"));
    }

    // Texto con palabras (para que haga saltos de línea reales) de exactamente "max" caracteres.
    private static string Largo(int max) => string.Concat(Enumerable.Repeat("Texto largo de prueba ", max / 22 + 2))[..(max - 1)] + ".";

    internal static byte[] Generate(SucursalBranding branding, string? sampleVariable)
    {
        var quote = new Presupuesto
        {
            Numero = 27, Fecha = new DateOnly(2026, 8, 31), ValidezHasta = new DateOnly(2026, 9, 1),
            Cliente = new Cliente { Nombre = "Cliente", Apellido = "de Prueba" },
            DescuentoContadoPorcentaje = 5, EntregaFinanciada = 3600, Observaciones = "Flete e instalación a coordinar.",
            Lineas = [new PresupuestoLinea { Producto = "Padelgrass", DescripcionPresupuesto = "Es el césped sintético ideal para campos deportivos que requieren alto rendimiento y durabilidad. Desarrollado con hilos monofilamento y fibrilados, ofrece resistencia al desgaste, comodidad para el jugador y rendimiento constante durante todo el partido. Su superficie uniforme garantiza seguridad y una larga vida útil.", EspecificacionesPresupuesto = "Ancho del rollo: 4 m\nLargo del rollo: 25 m\nAltura de hilo: 50 mm\nAltura total: 52 mm\nCalidad: Premium\nColor de hilo: A consultar", FichaTecnicaUrl = "https://example.com/ficha.pdf", CantidadM2 = 200, PrecioContadoM2 = 21.5m, PrecioFinanciadoM2 = 23, TotalContado = 4300, TotalFinanciado = 4600 }]
        };
        var assets = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/Api/Assets"));
        var pdf = PresupuestoPdf.Generate(quote, assets, branding);
        var output = sampleVariable is null ? null : Environment.GetEnvironmentVariable(sampleVariable);
        if (!string.IsNullOrWhiteSpace(output)) File.WriteAllBytes(output, pdf);
        return pdf;
    }
}
