using Api.Features.Caja;
using Api.Features.Cuotas;
using Api.Features.Ventas;
using Api.Features.Clientes;
using Api.Features.Rentabilidad;
using Api.Shared.Common;
using Api.Shared.Database;
using System.Text.Json;

namespace Api.Tests;

public sealed class FinancialRulesTests
{
    [Theory]
    [InlineData(475, 21, 99.75)]
    [InlineData(475, 10.5, 49.88)]
    [InlineData(475, 0, 0)]
    public void CalculateIva_UsesOperationalCostAsTaxBase(
        decimal costoOperativo, decimal porcentaje, decimal expected) =>
        Assert.Equal(expected, FinancialCalculator.CalculateIva(costoOperativo, porcentaje));

    [Fact]
    public void NormalizeColor_PreservesConfiguredVariantCasing()
    {
        var command = Sale() with { Color = "verde oliva" };
        var product = new TipoCesped { ColoresJson = JsonSerializer.Serialize(new[] { "Verde oliva", "Azul" }) };
        var normalized = VentaService.NormalizeColor(command, product);
        Assert.Equal("Verde oliva", normalized.Color);
    }

    [Fact]
    public void SaleValidation_RejectsMissingOperationalCost()
    {
        var result = new RegistrarVentaValidator().Validate(Sale() with { CostoCompraUnitario = 0 });
        Assert.Contains(result.Errors, x => x.PropertyName == nameof(RegistrarVentaCommand.CostoCompraUnitario));
    }

    [Fact]
    public void SaleValidation_AllowsZeroInitialPayment()
    {
        var result = new RegistrarVentaValidator().Validate(Sale(FormaPago.Cuotas, 3, 0m));
        Assert.DoesNotContain(result.Errors, x => x.PropertyName == nameof(RegistrarVentaCommand.MontoEntrega));
    }

    [Fact]
    public void SaleValidation_RequiresQuoteForArsDelivery()
    {
        var result = new RegistrarVentaValidator().Validate(Sale() with
        {
            MonedaEntrega = MonedaCaja.ARS,
            CotizacionEntrega = null
        });
        Assert.Contains(result.Errors, x => x.PropertyName == nameof(RegistrarVentaCommand.CotizacionEntrega));
    }

    [Fact]
    public void InitialPaymentInArs_PreservesUsdAndStoresCollectedPesos()
    {
        var venta = new Venta { Id = Guid.NewGuid(), SucursalId = Guid.NewGuid() };
        VentaService.Apply(venta, Sale() with { MonedaEntrega = MonedaCaja.ARS, CotizacionEntrega = 1250m }, 21m);
        var movement = VentaService.CreateCashMovement(venta);
        Assert.Equal(100m, movement.Monto);
        Assert.Equal(MonedaCaja.ARS, movement.MonedaCobro);
        Assert.Equal(125000m, movement.ImporteMonedaCobro);
        Assert.Equal(1250m, movement.CotizacionAplicada);
    }

    [Fact]
    public void PaidSale_AllowsChangingOnlySaleDate()
    {
        var original = Sale(FormaPago.Cuotas, 3);
        var sale = new Venta();
        VentaService.Apply(sale, original, 21m);
        var changedDate = original with { FechaVenta = original.FechaVenta.AddDays(10) };
        Assert.True(VentaEndpoints.HasOnlySaleDateOrColorChanged(sale, changedDate));
    }

    [Fact]
    public void PaidSale_RejectsChangingFinancialValuesTogetherWithDate()
    {
        var original = Sale(FormaPago.Cuotas, 3);
        var sale = new Venta();
        VentaService.Apply(sale, original, 21m);
        var changed = original with { FechaVenta = original.FechaVenta.AddDays(10), PrecioTotal = original.PrecioTotal + 1 };
        Assert.False(VentaEndpoints.HasOnlySaleDateOrColorChanged(sale, changed));
    }

    [Fact]
    public void PaidSale_AllowsChangingOnlyProductColor()
    {
        var original = Sale(FormaPago.Cuotas, 3) with { Color = "Verde" };
        var sale = new Venta();
        VentaService.Apply(sale, original, 21m);
        Assert.True(VentaEndpoints.HasOnlySaleDateOrColorChanged(sale, original with { Color = "Azul" }));
    }

    [Fact]
    public void InstallmentDueDates_FollowSaleDateAndInstallmentNumber()
    {
        var saleDate = new DateOnly(2026, 8, 15);
        Assert.Equal(new DateOnly(2026, 9, 15), saleDate.AddMonths(1));
        Assert.Equal(new DateOnly(2026, 11, 15), saleDate.AddMonths(3));
    }

    [Theory]
    [InlineData("bruno", "Bruno")]
    [InlineData("MARÍA DE LA FUENTE", "María de la Fuente")]
    [InlineData("  juan   del   río  ", "Juan del Río")]
    public void ClientNameFormatting_UsesSpanishTitleCase(string input, string expected) =>
        Assert.Equal(expected, CrearClienteHandler.FormatPersonName(input));

    private static RegistrarVentaCommand Sale(
        FormaPago formaPago = FormaPago.Contado, int? cuotas = null, decimal entrega = 100m,
        decimal precioTotal = 1000m) =>
        new(Guid.NewGuid(), new DateOnly(2026, 7, 24), Guid.NewGuid(), 10m, 100m, precioTotal, entrega,
            formaPago, cuotas, EstadoVenta.Confirmada, null, "Prueba", 40m, 50m, 25m, Guid.NewGuid());

    [Fact]
    public void Apply_CalculatesTotalsNetProfitAndMargin()
    {
        var venta = new Venta();
        VentaService.Apply(venta, Sale(), 21m);
        Assert.Equal(1000m, venta.PrecioTotal);
        Assert.Equal(400m, venta.CostoCompraTotal);
        Assert.Equal(525m, venta.GananciaBruta);
        Assert.Equal(99.75m, venta.Iva);
        Assert.Equal(425.25m, venta.GananciaNeta);
        Assert.Equal(0.42525m, venta.Margen);
    }

    [Fact]
    public void Apply_UsesEditableFinalAmountForFinancialCalculations()
    {
        var venta = new Venta();
        VentaService.Apply(venta, Sale(precioTotal: 990m), 21m);
        Assert.Equal(990m, venta.PrecioTotal);
        Assert.Equal(99.75m, venta.Iva);
        Assert.Equal(415.25m, venta.GananciaNeta);
    }

    [Fact]
    public void Apply_ConsolidatesMultipleProductLinesIntoOneSale()
    {
        var lines = new List<VentaLineaCommand>
        {
            new(Guid.NewGuid(), "Verde", 10m, 40m, 100m, 1000m),
            new(Guid.NewGuid(), "Azul", 5m, 60m, 180m, 900m)
        };
        var command = Sale(precioTotal: 1900m) with
        {
            TipoCespedId = lines[0].TipoCespedId,
            CantidadM2 = 15m,
            PrecioUnitario = 1900m / 15m,
            CostoCompraUnitario = 700m / 15m,
            Lineas = lines
        };
        var venta = new Venta();

        VentaService.Apply(venta, command, 21m);

        Assert.Equal(15m, venta.CantidadM2);
        Assert.Equal(1900m, venta.PrecioTotal);
        Assert.Equal(700m, venta.CostoCompraTotal);
        Assert.NotNull(venta.LineasJson);
    }

    [Fact]
    public void CreateInstallments_FinancesBalanceAndPreservesTotal()
    {
        var command = Sale(FormaPago.Cuotas, 3, 100m);
        var venta = new Venta { PrecioTotal = 1000m, MontoEntrega = 100m };
        VentaService.CreateInstallments(venta, command);
        Assert.Equal(3, venta.Cuotas.Count);
        Assert.Equal(new[] { 300m, 300m, 300m }, venta.Cuotas.Select(x => x.ImportePactado));
        Assert.Equal(900m, venta.Cuotas.Sum(x => x.ImportePactado));
        Assert.Equal(new[] { 1, 2, 3 }, venta.Cuotas.Select(x => x.Numero));
    }

    [Fact]
    public void CreateInstallments_AssignsRoundingDifferenceToLastInstallment()
    {
        var command = Sale(FormaPago.Cuotas, 3, 0m);
        var venta = new Venta { PrecioTotal = 100m, MontoEntrega = 0m };
        VentaService.CreateInstallments(venta, command);
        Assert.Equal(new[] { 33.33m, 33.33m, 33.34m }, venta.Cuotas.Select(x => x.ImportePactado));
        Assert.Equal(100m, venta.Cuotas.Sum(x => x.ImportePactado));
    }

    [Fact]
    public void Validator_RejectsInstallmentSaleWithoutInstallmentCount()
    {
        var result = new RegistrarVentaValidator().Validate(Sale(FormaPago.Cuotas, null));
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, x => x.PropertyName == nameof(RegistrarVentaCommand.CantidadCuotas));
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(-1, 100)]
    [InlineData(101, 100)]
    public void PaymentValidation_RejectsInvalidAmounts(decimal importe, decimal saldo) =>
        Assert.NotNull(CuotaEndpoints.ValidatePayment(importe, saldo));

    [Fact]
    public void PaymentValidation_AcceptsExactRemainingBalance() =>
        Assert.Null(CuotaEndpoints.ValidatePayment(100m, 100m));

    [Theory]
    [InlineData(0, 100)]
    [InlineData(50, 100)]
    public void CancellationValidation_RejectsUnpaidOrPartialInstallments(decimal paid, decimal agreed) =>
        Assert.NotNull(CuotaEndpoints.ValidateCancellation(paid, agreed));

    [Fact]
    public void CancellationValidation_AcceptsFullyPaidInstallment() =>
        Assert.Null(CuotaEndpoints.ValidateCancellation(100m, 100m));

    [Fact]
    public void DueDateValidation_RejectsMissingDate() =>
        Assert.NotNull(CuotaEndpoints.ValidateDueDate(default));

    [Fact]
    public void DueDateValidation_AcceptsAValidDate() =>
        Assert.Null(CuotaEndpoints.ValidateDueDate(new DateOnly(2026, 9, 15)));

    [Theory]
    [InlineData(511.11, "quinientos once dólares con once centavos")]
    [InlineData(1.01, "un dólar con un centavo")]
    [InlineData(0, "cero dólares con cero centavos")]
    [InlineData(2.999, "tres dólares con cero centavos")]
    public void AmountInWords_ExpressesUsdAndSpellsOutCents(decimal amount, string expected) =>
        Assert.Equal(expected, NumerosEnLetras.ConvertirDolares(amount));

    [Fact]
    public void ReceiptPdf_IsGeneratedWithUsdTotalAndExchangeRate()
    {
        var data = new ReciboData(
            Guid.NewGuid(), false, null,
            10, 1, new DateOnly(2026, 9, 25),
            new ReciboEmisorDto("Sucursal Centro", "", "", "", "", "", "", "", ""),
            new ReciboClienteDto("VOCOS, BRUNO", "", "San Francisco, Córdoba", "03564577202", "CONSUMIDOR FINAL", ""),
            new ReciboCuotaDto(6, 9, "Padelgrass 12mm"),
            new ReciboPagoDto(511.11m, "Transferencia", NumerosEnLetras.ConvertirDolares(511.11m), 1555m));
        var pdf = CuotaReciboPdf.Generate(data);

        Assert.True(pdf.Length > 10_000);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        var output = Environment.GetEnvironmentVariable("SPORTLINK_RECEIPT_PDF_SAMPLE");
        if (!string.IsNullOrWhiteSpace(output)) File.WriteAllBytes(output, pdf);
    }

    [Theory]
    [InlineData(1000, 100, 0, 100, 900)]
    [InlineData(1000, 100, 300, 400, 600)]
    [InlineData(1000, 100, 900, 1000, 0)]
    public void RentabilityBalance_UsesDeliveryAndInstallmentPayments(
        decimal total,decimal delivery,decimal installmentPayments,decimal expectedCollected,decimal expectedPending)
    {
        var result=RentabilidadEndpoints.CalculateCollectionBalance(total,delivery,installmentPayments);
        Assert.Equal(expectedCollected,result.TotalCobrado);
        Assert.Equal(expectedPending,result.TotalPendiente);
    }

    [Theory]
    // Entrega 0 cobrada completa por saldo: nada pendiente.
    [InlineData(1000, 0, 0, 1000, 1000, 0)]
    // Entrega + cobros parciales de saldo.
    [InlineData(1000, 300, 0, 8, 308, 692)]
    // Entrega + cuotas + cobros de saldo.
    [InlineData(1000, 100, 200, 300, 600, 400)]
    // Redondeo a 2 decimales, igual que VentaSaldo.Calcular.
    [InlineData(100, 33.333, 0, 33.333, 66.67, 33.33)]
    // Cobros de más no dejan pendiente negativo.
    [InlineData(1000, 500, 0, 600, 1100, 0)]
    public void RentabilityBalance_IncludesSaleBalanceCollections(decimal total, decimal delivery,
        decimal installmentPayments, decimal collections, decimal expectedCollected, decimal expectedPending)
    {
        var result = RentabilidadEndpoints.CalculateCollectionBalance(total, delivery, installmentPayments, collections);
        Assert.Equal(expectedCollected, result.TotalCobrado);
        Assert.Equal(expectedPending, result.TotalPendiente);
        Assert.Equal(VentaSaldo.Calcular(total, delivery, installmentPayments + collections), result.TotalPendiente);
    }

    [Fact]
    public void RentabilityBalance_AnnulledCollectionsDoNotCount()
    {
        var cobros = new[]
        {
            new CobroVenta { ImporteUsd = 400m },
            new CobroVenta { ImporteUsd = 600m, Anulado = true }
        };
        var activos = cobros.Where(x => !x.Anulado).Sum(x => x.ImporteUsd);
        var result = RentabilidadEndpoints.CalculateCollectionBalance(1000m, 0m, 0m, activos);
        Assert.Equal(400m, result.TotalCobrado);
        Assert.Equal(600m, result.TotalPendiente);
        Assert.Equal(VentaSaldo.Calcular(1000m, 0m, cobros), result.TotalPendiente);
    }

    [Fact]
    public void WithdrawalValidation_RejectsNegativeResult() =>
        Assert.NotNull(CajaEndpoints.ValidateWithdrawal(TipoMovimiento.Retiro, 101m, 100m));

    [Fact]
    public void WithdrawalValidation_AcceptsAvailableBalance() =>
        Assert.Null(CajaEndpoints.ValidateWithdrawal(TipoMovimiento.Retiro, 100m, 100m));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void CashObservationValidation_RejectsEmptyValues(string? observation) =>
        Assert.NotNull(CajaEndpoints.ValidateObservation(observation));

    [Fact]
    public void CashObservationValidation_AcceptsValidText() =>
        Assert.Null(CajaEndpoints.ValidateObservation("Corrección del motivo"));

    [Fact]
    public void CashObservationValidation_RejectsMoreThanFiveHundredCharacters() =>
        Assert.NotNull(CajaEndpoints.ValidateObservation(new string('a', 501)));
}
