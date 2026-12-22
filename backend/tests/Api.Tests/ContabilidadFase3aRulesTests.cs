using System.Text;
using Api.Features.Contabilidad;
using Api.Shared.Common;
using Api.Shared.Database;

namespace Api.Tests;

/// <summary>Fase 3a, reglas puras: comisión de un cobro, cambio de moneda, conciliar con diferencia, saldo inicial de un rango futuro y CSV.</summary>
public sealed class ContabilidadFase3aRulesTests
{
    private static readonly DateOnly Hoy = new(2026, 12, 15);

    // ── Comisión (F-21) ───────────────────────────────────────────────────────

    [Fact]
    public void Comision_ComoLaPlanilla_VentaMenosPagado()
    {
        Assert.Equal(850m, PartidaRules.CalcularComision(6_100m, 5_250m));
        Assert.Equal(0m, PartidaRules.CalcularComision(2_800m, 2_800m));
        Assert.Null(PartidaRules.CalcularComision(6_100m, null));
        Assert.Null(PartidaRules.CalcularComision(null, 5_250m));
        Assert.Null(PartidaRules.CalcularComision(1_000m, 1_200m)); // lo pagado supera la venta: no se calcula
    }

    [Fact]
    public void Comision_Validaciones()
    {
        Assert.Empty(PartidaRules.ValidarComision(RubroPartida.CobroVenta, null, null));
        Assert.Empty(PartidaRules.ValidarComision(RubroPartida.CobroVenta, 6_100m, 850m));
        Assert.Empty(PartidaRules.ValidarComision(RubroPartida.VentaProyectada, 6_100m, null));
        Assert.Contains("importeVenta", PartidaRules.ValidarComision(RubroPartida.GastoOperativo, 6_100m, null).Keys);
        Assert.Contains("comision", PartidaRules.ValidarComision(RubroPartida.Financiamiento, null, 10m).Keys);
        Assert.Contains("comision", PartidaRules.ValidarComision(RubroPartida.CobroVenta, 6_100m, -1m).Keys);
        Assert.Contains("importeVenta", PartidaRules.ValidarComision(RubroPartida.CobroVenta, -1m, null).Keys);
        Assert.Contains("comision", PartidaRules.ValidarComision(RubroPartida.CobroVenta, 800m, 850m).Keys);
        Assert.Contains("importeVenta", PartidaRules.ValidarComision(RubroPartida.CobroVenta, null, 850m).Keys);
    }

    [Fact]
    public void Comision_TextoDelDetalleDeCelda()
    {
        Assert.Equal("venta USD 6.100, cobrado USD 850, comisión USD 850", PartidaRules.TextoComision(6_100m, 850m, 850m, MonedaCaja.USD));
        Assert.Equal("venta USD 2.400, a cobrar ARS 3.876.000, comisión USD 500", PartidaRules.TextoComision(2_400m, 500m, 3_876_000m, MonedaCaja.ARS, realizado: false));
        Assert.Null(PartidaRules.TextoComision(null, null, 850m, MonedaCaja.USD));
    }

    // ── Cambio de moneda (F-22) ───────────────────────────────────────────────

    [Fact]
    public void Cambio_CotizacionImplicita_ConLaReglaDeCaja()
    {
        var venta = CambioMonedaRules.Calcular(MonedaCaja.USD, 14_000m, MonedaCaja.ARS, 22_050_000m);
        Assert.True(venta.Valido);
        Assert.Equal(1_575m, venta.Cotizacion);
        var compra = CambioMonedaRules.Calcular(MonedaCaja.ARS, 1_575_000m, MonedaCaja.USD, 1_000m);
        Assert.True(compra.Valido);
        Assert.Equal(1_575m, compra.Cotizacion);
        // Cotización no entera: se redondea a 4 decimales y la verificación tolera ese redondeo.
        var raro = CambioMonedaRules.Calcular(MonedaCaja.USD, 333.33m, MonedaCaja.ARS, 500_000m);
        Assert.True(raro.Valido, string.Join(" ", raro.Errores.Values));
        Assert.Equal(Math.Round(500_000m / 333.33m, 4), raro.Cotizacion);
    }

    [Fact]
    public void Cambio_Validaciones()
    {
        Assert.Contains("monedaEntra", CambioMonedaRules.Calcular(MonedaCaja.USD, 100m, MonedaCaja.USD, 100m).Errores.Keys);
        Assert.Contains("monedaSale", CambioMonedaRules.Calcular(null, 100m, MonedaCaja.ARS, 100m).Errores.Keys);
        Assert.Contains("importeSale", CambioMonedaRules.Calcular(MonedaCaja.USD, 0m, MonedaCaja.ARS, 100m).Errores.Keys);
        Assert.Contains("importeEntra", CambioMonedaRules.Calcular(MonedaCaja.USD, 100m, MonedaCaja.ARS, -5m).Errores.Keys);
        Assert.Contains("importeSale", CambioMonedaRules.Calcular(MonedaCaja.USD, 100.001m, MonedaCaja.ARS, 100m).Errores.Keys);
    }

    [Fact]
    public void Cambio_UnirDosPartidas_Validaciones()
    {
        Partida P(MonedaCaja moneda, TipoPartida tipo, EstadoPartida estado = EstadoPartida.Pendiente, Guid? movimiento = null) =>
            new() { Id = Guid.NewGuid(), Moneda = moneda, Tipo = tipo, Estado = estado, MovimientoCajaId = movimiento, Importe = 1, Rubro = RubroPartida.Financiamiento };
        var ars = P(MonedaCaja.ARS, TipoPartida.Ingreso);
        var usd = P(MonedaCaja.USD, TipoPartida.Egreso);
        Assert.Null(CambioMonedaRules.ValidarUnion(ars, usd));
        Assert.NotNull(CambioMonedaRules.ValidarUnion(ars, ars));
        Assert.NotNull(CambioMonedaRules.ValidarUnion(ars, P(MonedaCaja.ARS, TipoPartida.Egreso)));
        Assert.NotNull(CambioMonedaRules.ValidarUnion(ars, P(MonedaCaja.USD, TipoPartida.Ingreso)));
        Assert.NotNull(CambioMonedaRules.ValidarUnion(ars, P(MonedaCaja.USD, TipoPartida.Egreso, EstadoPartida.Realizada, Guid.NewGuid())));
        Assert.NotNull(CambioMonedaRules.ValidarUnion(ars, P(MonedaCaja.USD, TipoPartida.Egreso, EstadoPartida.Anulada)));
        var yaCambio = P(MonedaCaja.USD, TipoPartida.Egreso); yaCambio.Rubro = RubroPartida.CambioMoneda; yaCambio.GrupoCambioId = Guid.NewGuid();
        Assert.NotNull(CambioMonedaRules.ValidarUnion(ars, yaCambio));
    }

    [Fact]
    public void Cambio_PatasPrevistas_CadaUnaEnSuMoneda_ConSigno()
    {
        Assert.Equal(22_050_000m, PartidaRules.ImportePrevisto(RubroPartida.CambioMoneda, TipoPartida.Ingreso, 22_050_000m));
        Assert.Equal(-14_000m, PartidaRules.ImportePrevisto(RubroPartida.CambioMoneda, TipoPartida.Egreso, 14_000m));
        Assert.Equal(340_000m, PartidaRules.ImportePrevisto(RubroPartida.GastoOperativo, TipoPartida.Egreso, 340_000m));

        var dia = Hoy.AddDays(3);
        var col = ColumnaFlujo.CambioMonedaYTransferencias;
        var r = FlujoDiarioCalculo.Calcular(new EntradaFlujo(Hoy, Hoy.AddDays(5), Hoy, 0, 20_000m, [],
            [
                new AporteFlujo(dia, MonedaCaja.ARS, col, PartidaRules.ImportePrevisto(RubroPartida.CambioMoneda, TipoPartida.Ingreso, 22_050_000m), [Guid.NewGuid()]),
                new AporteFlujo(dia, MonedaCaja.USD, col, PartidaRules.ImportePrevisto(RubroPartida.CambioMoneda, TipoPartida.Egreso, 14_000m), [Guid.NewGuid()])
            ], false, null, null));
        var fila = r.Filas.Single(x => x.Fecha == dia);
        Assert.Equal(22_050_000m, fila.Ars.Columnas[col].Importe);
        Assert.Equal(22_050_000m, fila.Ars.TotalIngresosConfirmados);
        Assert.Equal(-14_000m, fila.Usd.Columnas[col].Importe);
        Assert.Equal(14_000m, fila.Usd.TotalEgresos);
        Assert.Equal(6_000m, fila.Usd.SaldoFinal);
        Assert.Equal(22_050_000m, fila.Ars.SaldoFinal);
        // Próximos 7 días: la pata que entra suma a ingresos y la que sale a egresos, cada una en su moneda.
        Assert.Equal(22_050_000m, r.Ars.Proximos7Dias.Ingresos);
        Assert.Equal(14_000m, r.Usd.Proximos7Dias.Egresos);
    }

    [Fact]
    public void Cambio_PataVencida_EnElPanelDeVencidos()
    {
        var col = ColumnaFlujo.CambioMonedaYTransferencias;
        var r = FlujoDiarioCalculo.Calcular(new EntradaFlujo(Hoy, Hoy.AddDays(2), Hoy, 0, 0, [],
            [new AporteFlujo(Hoy.AddDays(-2), MonedaCaja.USD, col, -1_000m, [Guid.NewGuid()]), new AporteFlujo(Hoy.AddDays(-2), MonedaCaja.ARS, col, 1_500_000m, [Guid.NewGuid()])],
            false, null, null));
        Assert.Equal(new VencidoMoneda(1, 0, 1_000m), r.Usd.Vencido);
        Assert.Equal(new VencidoMoneda(1, 1_500_000m, 0), r.Ars.Vencido);
    }

    [Fact]
    public void Conciliacion_PatasDeCambioSoloConTransferencias()
    {
        Assert.Null(PartidaRules.ValidarConciliacion(TipoPartida.Egreso, MonedaCaja.USD, MonedaCaja.USD, TipoMovimiento.Retiro, false, esTransferencia: true, esCambioMoneda: true));
        Assert.NotNull(PartidaRules.ValidarConciliacion(TipoPartida.Egreso, MonedaCaja.USD, MonedaCaja.USD, TipoMovimiento.Retiro, false, esTransferencia: false, esCambioMoneda: true));
        Assert.NotNull(PartidaRules.ValidarConciliacion(TipoPartida.Egreso, MonedaCaja.USD, MonedaCaja.USD, TipoMovimiento.Retiro, false, esTransferencia: true, esCambioMoneda: false));
        Assert.Null(PartidaRules.ValidarConciliacion(TipoPartida.Egreso, MonedaCaja.USD, MonedaCaja.USD, TipoMovimiento.Retiro, false));
        // Mismo sentido también en las patas: la que sale con un retiro, la que entra con un ingreso.
        Assert.NotNull(PartidaRules.ValidarConciliacion(TipoPartida.Ingreso, MonedaCaja.ARS, MonedaCaja.ARS, TipoMovimiento.Retiro, false, esTransferencia: true, esCambioMoneda: true));
    }

    // ── Conciliar con diferencia ──────────────────────────────────────────────

    [Fact]
    public void Conciliacion_ImportesCoincidenConToleranciaDeCentavos_YNotaDeDiferencia()
    {
        Assert.True(PartidaRules.ImportesCoinciden(1_000m, 1_000.01m));
        Assert.True(PartidaRules.ImportesCoinciden(1_000m, 999.99m));
        Assert.False(PartidaRules.ImportesCoinciden(1_000m, 1_000.02m));
        Assert.Equal("Conciliada con diferencia de ARS -50,00 (partida 1.000,00, Caja 950,00).", PartidaRules.NotaDiferencia(MonedaCaja.ARS, 1_000m, 950m));
    }

    // ── Saldo inicial de un rango futuro (F-13) ───────────────────────────────

    [Fact]
    public void SaldoInicial_RangoFuturo_EsCajaMasLoPrevistoNetoHastaLaVispera()
    {
        var desde = Hoy.AddDays(30);
        var ids = new[] { Guid.NewGuid() };
        var previsto = new List<AporteFlujo>
        {
            new(Hoy.AddDays(5), MonedaCaja.USD, ColumnaFlujo.CobroVenta, 1_000m, ids),
            new(Hoy.AddDays(10), MonedaCaja.USD, ColumnaFlujo.GastoOperativo, 300m, ids),
            new(Hoy.AddDays(20), MonedaCaja.USD, ColumnaFlujo.VentaProyectada, 5_000m, ids), // solo en la línea con proyectadas
            new(desde, MonedaCaja.USD, ColumnaFlujo.CobroVenta, 50m, ids),                    // ya dentro del rango
            new(Hoy.AddDays(-3), MonedaCaja.USD, ColumnaFlujo.CobroVenta, 200m, ids),         // vencido
            new(Hoy.AddDays(2), MonedaCaja.ARS, ColumnaFlujo.Impuesto, 80_000m, ids)
        };
        var real = new List<AporteFlujo> { new(Hoy, MonedaCaja.USD, ColumnaFlujo.OtrosMovimientosCaja, -100m, ids) };
        EntradaFlujo Entrada(bool vencidos) => new(Hoy, desde.AddDays(9), Hoy, 500_000m, 10_000m, real, previsto, vencidos, null, null, MostrarDesde: desde);

        var r = FlujoDiarioCalculo.Calcular(Entrada(false));
        Assert.Equal(desde, r.Filas.First().Fecha);
        Assert.Equal(10, r.Filas.Count);
        // USD: Caja 10.000 − 100 (real de hoy) + 1.000 − 300 = 10.600 (sin proyectadas, sin vencidos).
        Assert.Equal(10_600m, r.Usd.SaldoInicial);
        Assert.Equal(10_650m, r.Filas.First().Usd.SaldoFinal);
        Assert.Equal(15_650m, r.Filas.First().Usd.SaldoConProyectadas);
        Assert.Equal(420_000m, r.Ars.SaldoInicial);
        Assert.Null(r.Usd.SaldoHoy); // hoy no está en el rango mostrado

        // Con "sumar lo vencido en hoy", lo vencido entra al saldo inicial igual que en el flujo.
        Assert.Equal(10_800m, FlujoDiarioCalculo.Calcular(Entrada(true)).Usd.SaldoInicial);

        // Un rango que empieza hoy no cambia.
        var normal = FlujoDiarioCalculo.Calcular(new EntradaFlujo(Hoy, Hoy.AddDays(3), Hoy, 500_000m, 10_000m, real, previsto, false, null, null));
        Assert.Equal(10_000m, normal.Usd.SaldoInicial);
        Assert.Equal(Hoy, normal.Filas.First().Fecha);
    }

    // ── CSV ───────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+54 11", "'+54 11")]
    [InlineData("-5", "'-5")]
    [InlineData("@SUMA(A1)", "'@SUMA(A1)")]
    [InlineData("Normal", "Normal")]
    [InlineData("", "")]
    public void Csv_NeutralizaFormulas_FuncionCompartida(string valor, string esperado) => Assert.Equal(esperado, CsvSeguro.Neutralizar(valor));

    [Fact]
    public void CsvPartidas_NeutralizaLasCeldasDeTexto_YLlevaVentaYComision()
    {
        var p = new Partida
        {
            Rubro = RubroPartida.CobroVenta, Tipo = TipoPartida.Ingreso, Fecha = Hoy, Concepto = "=HYPERLINK(\"x\")", Detalle = "+54 11 5555",
            Nota = "@nota", Moneda = MonedaCaja.USD, Importe = 850m, ImporteVenta = 6_100m, Comision = 850m, Estado = EstadoPartida.Pendiente
        };
        var texto = Encoding.UTF8.GetString(ContabilidadEndpoints.Csv([p], Hoy));
        Assert.Contains(";\"'=HYPERLINK(\"\"x\"\")\";", texto);
        Assert.Contains(";\"'+54 11 5555\";", texto);
        Assert.Contains(";\"'@nota\";", texto);
        Assert.EndsWith(";6.100,00;850,00\r\n", texto);
        Assert.Contains("Importe de venta (USD);Comisión (USD)", texto);
    }
}
