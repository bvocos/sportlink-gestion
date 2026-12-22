using System.Text;
using Api.Features.Contabilidad;
using Api.Shared.Database;

namespace Api.Tests;

/// <summary>Reglas puras de Contabilidad: catálogo de fórmulas, armado del flujo, estados y CSV. Sin base de datos.</summary>
public sealed class ContabilidadRulesTests
{
    private static readonly DateOnly Hoy = new(2026, 12, 1);

    private static AporteFlujo A(DateOnly fecha, MonedaCaja moneda, ColumnaFlujo columna, decimal importe) =>
        new(fecha, moneda, columna, importe, [Guid.NewGuid()]);

    private static ResultadoFlujo Calcular(DateOnly desde, DateOnly hasta, IEnumerable<AporteFlujo>? real = null,
        IEnumerable<AporteFlujo>? previsto = null, decimal saldoArs = 0, decimal saldoUsd = 0, bool incluirVencidos = false,
        decimal? minimoArs = null, decimal? minimoUsd = null) =>
        FlujoDiarioCalculo.Calcular(new EntradaFlujo(desde, hasta, Hoy, saldoArs, saldoUsd,
            (real ?? []).ToList(), (previsto ?? []).ToList(), incluirVencidos, minimoArs, minimoUsd));

    // ── Catálogo de fórmulas ───────────────────────────────────────────────────
    [Fact]
    public void Catalogo_TodaColumnaTieneFormula_YNingunaFormulaQuedaHuerfana()
    {
        var ids = FormulasContables.Todas.Select(x => x.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        var referenciadas = FormulasContables.Columnas.Select(x => x.FormulaId)
            .Concat(FormulasContables.Indicadores.Select(x => x.FormulaId))
            .Concat(FormulasContables.Enlaces.Select(x => x.FormulaId)).ToHashSet();
        Assert.All(referenciadas, id => Assert.Contains(id, ids));
        foreach (var f in FormulasContables.Todas)
        {
            Assert.True(f.DeApoyo || referenciadas.Contains(f.Id), $"{f.Id} no está referenciada ni marcada como de apoyo");
            foreach (var texto in new[] { f.Nombre, f.Explicacion, f.Expresion, f.Fuentes, f.Ejemplo, f.EquivalentePlanilla })
                Assert.False(string.IsNullOrWhiteSpace(texto), $"{f.Id} incompleta");
        }
        // Las del relevamiento, como mínimo.
        foreach (var id in new[] { "F-01", "F-02", "F-03", "F-05", "F-06", "F-07", "F-08", "F-09", "F-10", "F-11" }) Assert.Contains(id, ids);
        // Toda columna del flujo (los rubros y las dos de Caja) aparece en la respuesta con su fórmula.
        foreach (var c in Enum.GetValues<ColumnaFlujo>())
            Assert.Contains(FormulasContables.Columnas, x => x.Clave == c.ToString());
        Assert.Contains("'Gastos operativos'!D", FormulasContables.Buscar("F-05")!.DiferenciaConPlanilla);
        Assert.NotNull(FormulasContables.Buscar("F-11")!.DiferenciaConPlanilla);
        Assert.All(FormulasContables.Enlaces, e => Assert.False(string.IsNullOrWhiteSpace(e.EquivalentePlanilla), $"enlace {e.Columna} sin equivalente"));
    }

    [Theory]
    [InlineData("F-01", "Financiamiento!H")]
    [InlineData("F-02", "Financiamiento!I")]
    [InlineData("F-03", "Gastos operativos!I")]
    [InlineData("F-05", "Flujo diario!C:V")]
    [InlineData("F-06", "Flujo diario!I:J")]
    [InlineData("F-07", "Flujo diario!W:X")]
    [InlineData("F-08", "Flujo diario!Y:Z")]
    [InlineData("F-09", "Flujo diario!AA:AB")]
    [InlineData("F-10", "Flujo diario!AC:AD")]
    [InlineData("F-11", "Flujo diario!AE")]
    [InlineData("F-13", "Flujo diario!E2")]
    [InlineData("F-18", "Flujo diario!E:F")]
    public void Catalogo_EquivalenteDirecto_TieneHojaYColumna(string id, string esperado) =>
        Assert.Contains(esperado, FormulasContables.Buscar(id)!.EquivalentePlanilla);

    [Fact]
    public void Catalogo_ReglasNuevas_DicenQueNoTienenEquivalente_YLaH1QuedaDocumentada()
    {
        // Corte real/previsto, vencidas, conciliación, cambio de moneda, otros movimientos de Caja y gastos registrados.
        foreach (var id in new[] { "F-12", "F-14", "F-15", "F-16", "F-17", "F-19" })
            Assert.Equal(FormulasContables.SinEquivalente, FormulasContables.Buscar(id)!.EquivalentePlanilla);
        var h1 = FormulasContables.Buscar("F-05")!.DiferenciaConPlanilla!;
        Assert.Contains("Flujo diario!Q", h1);
        Assert.Contains("+216.161,52", h1);
        Assert.Contains("−122.751,08", h1);
        Assert.Contains("$I$2", FormulasContables.Buscar("F-11")!.DiferenciaConPlanilla);
    }

    [Fact]
    public void Rubros_TipoDerivado_YColumnas()
    {
        Assert.Equal(TipoPartida.Ingreso, PartidaRules.TipoDe(RubroPartida.Financiamiento));
        Assert.Equal(TipoPartida.Ingreso, PartidaRules.TipoDe(RubroPartida.CobroVenta));
        Assert.Equal(TipoPartida.Ingreso, PartidaRules.TipoDe(RubroPartida.VentaProyectada));
        foreach (var r in new[] { RubroPartida.GastoImportacion, RubroPartida.SalidaBancaria, RubroPartida.GastoOperativo, RubroPartida.Impuesto, RubroPartida.OtroEgreso })
            Assert.Equal(TipoPartida.Egreso, PartidaRules.TipoDe(r));
        foreach (var r in Enum.GetValues<RubroPartida>().Where(r => r != RubroPartida.CambioMoneda)) Assert.Equal(r.ToString(), PartidaRules.ColumnaPrevista(r).ToString());
        // Fase 3a: el cambio de moneda no fija el tipo (cada pata guarda el suyo) y va a la columna de cambio y transferencias.
        Assert.Null(PartidaRules.TipoFijo(RubroPartida.CambioMoneda));
        Assert.Throws<ArgumentException>(() => PartidaRules.TipoDe(RubroPartida.CambioMoneda));
        Assert.Equal(ColumnaFlujo.CambioMonedaYTransferencias, PartidaRules.ColumnaPrevista(RubroPartida.CambioMoneda));
        Assert.Equal(ColumnaFlujo.CambioMonedaYTransferencias, PartidaRules.ColumnaReal(RubroPartida.CambioMoneda));
        Assert.Equal(ColumnaFlujo.CobroVenta, PartidaRules.ColumnaReal(RubroPartida.VentaProyectada));
        Assert.Equal(272.00m, PartidaRules.ImporteUsd(340_000, MonedaCaja.ARS, 1250));
        Assert.Null(PartidaRules.ImporteUsd(340_000, MonedaCaja.ARS, null));
        Assert.Equal(1087.40m, PartidaRules.ImporteUsd(1087.40m, MonedaCaja.USD, null));
    }

    [Fact]
    public void ClasificacionDeMovimientos_PartidaVentaTransferenciaYResto()
    {
        Assert.Equal(ColumnaFlujo.Impuesto, PartidaRules.ClasificarMovimiento(RubroPartida.Impuesto, true, false));
        Assert.Equal(ColumnaFlujo.CobroVenta, PartidaRules.ClasificarMovimiento(null, true, false));
        Assert.Equal(ColumnaFlujo.CambioMonedaYTransferencias, PartidaRules.ClasificarMovimiento(null, false, true));
        Assert.Equal(ColumnaFlujo.OtrosMovimientosCaja, PartidaRules.ClasificarMovimiento(null, false, false));
        Assert.Equal(100, PartidaRules.ImporteEnColumna(ColumnaFlujo.Impuesto, TipoMovimiento.Retiro, 100));
        Assert.Equal(-100, PartidaRules.ImporteEnColumna(ColumnaFlujo.CobroVenta, TipoMovimiento.Retiro, 100));
        Assert.Equal(-100, PartidaRules.ImporteEnColumna(ColumnaFlujo.OtrosMovimientosCaja, TipoMovimiento.Retiro, 100));
    }

    [Fact]
    public void Conciliacion_SoloMismaMonedaYTipoCoherente()
    {
        Assert.Null(PartidaRules.ValidarConciliacion(TipoPartida.Egreso, MonedaCaja.ARS, MonedaCaja.ARS, TipoMovimiento.Retiro, false));
        Assert.Null(PartidaRules.ValidarConciliacion(TipoPartida.Ingreso, MonedaCaja.USD, MonedaCaja.USD, TipoMovimiento.Ingreso, false));
        Assert.NotNull(PartidaRules.ValidarConciliacion(TipoPartida.Egreso, MonedaCaja.ARS, MonedaCaja.USD, TipoMovimiento.Retiro, false));
        Assert.NotNull(PartidaRules.ValidarConciliacion(TipoPartida.Egreso, MonedaCaja.ARS, MonedaCaja.ARS, TipoMovimiento.Ingreso, false));
        Assert.NotNull(PartidaRules.ValidarConciliacion(TipoPartida.Ingreso, MonedaCaja.ARS, MonedaCaja.ARS, TipoMovimiento.Ingreso, true));
        Assert.True(PartidaRules.CuentaComoPrevista(EstadoPartida.Pendiente, null));
        Assert.False(PartidaRules.CuentaComoPrevista(EstadoPartida.Realizada, Guid.NewGuid()));
        Assert.True(PartidaRules.CuentaComoPrevista(EstadoPartida.Realizada, null)); // su movimiento se borró
        Assert.False(PartidaRules.CuentaComoPrevista(EstadoPartida.Anulada, null));
    }

    // ── Flujo ──────────────────────────────────────────────────────────────────
    [Fact]
    public void RegresionH1_GastosOperativos_CadaMonedaSoloEnSuSaldo()
    {
        var dia = new DateOnly(2026, 12, 15);
        var r = Calcular(Hoy, new DateOnly(2026, 12, 31), previsto:
        [
            A(dia, MonedaCaja.ARS, ColumnaFlujo.GastoOperativo, 340_000m),
            A(dia, MonedaCaja.USD, ColumnaFlujo.GastoOperativo, 1_087.40m)
        ], saldoArs: 1_000_000, saldoUsd: 5_000);
        var fila = r.Filas.Single(x => x.Fecha == dia);
        Assert.Equal(340_000m, fila.Ars.Columnas[ColumnaFlujo.GastoOperativo].Importe);
        Assert.Equal(1_087.40m, fila.Usd.Columnas[ColumnaFlujo.GastoOperativo].Importe);
        Assert.Equal(660_000m, fila.Ars.SaldoFinal);
        Assert.Equal(3_912.60m, fila.Usd.SaldoFinal);
        Assert.Equal(340_000m, fila.Ars.TotalEgresos);
        Assert.Equal(1_087.40m, fila.Usd.TotalEgresos);
        var anterior = r.Filas.Single(x => x.Fecha == dia.AddDays(-1));
        Assert.Equal(1_000_000m, anterior.Ars.SaldoFinal); Assert.Equal(5_000m, anterior.Usd.SaldoFinal);
    }

    [Fact]
    public void CorteEnHoy_PasadoSoloReal_FuturoSoloPrevisto_HoyAmbos()
    {
        var ayer = Hoy.AddDays(-1); var manana = Hoy.AddDays(1);
        var r = Calcular(Hoy.AddDays(-3), Hoy.AddDays(3),
            real: [A(ayer, MonedaCaja.USD, ColumnaFlujo.CobroVenta, 100), A(Hoy, MonedaCaja.USD, ColumnaFlujo.CobroVenta, 10),
                   A(manana, MonedaCaja.USD, ColumnaFlujo.CobroVenta, 999)], // un real "futuro" se ignora
            previsto: [A(ayer, MonedaCaja.USD, ColumnaFlujo.CobroVenta, 50), A(Hoy, MonedaCaja.USD, ColumnaFlujo.CobroVenta, 20),
                       A(manana, MonedaCaja.USD, ColumnaFlujo.CobroVenta, 30)]);
        Assert.Equal(100, r.Filas.Single(x => x.Fecha == ayer).Usd.Columnas[ColumnaFlujo.CobroVenta].Importe);
        Assert.Equal(30, r.Filas.Single(x => x.Fecha == Hoy).Usd.Columnas[ColumnaFlujo.CobroVenta].Importe);
        Assert.Equal(30, r.Filas.Single(x => x.Fecha == manana).Usd.Columnas[ColumnaFlujo.CobroVenta].Importe);
        Assert.Equal(["Real", "Real", "Real", "Hoy", "Previsto", "Previsto", "Previsto"], r.Filas.Select(x => x.Tramo));
        Assert.True(r.Filas[0].EsReal); Assert.False(r.Filas[3].EsReal); Assert.True(r.Filas[3].EsHoy);
        // Vencido (previsto de ayer): fuera del flujo, informado en el panel.
        Assert.Equal(new VencidoMoneda(1, 50, 0), r.Usd.Vencido);
        Assert.Equal(130, r.Usd.SaldoHoy); // 100 de ayer + 10 real y 20 previsto de hoy
        Assert.Equal(160, r.Filas.Last().Usd.SaldoFinal); // + 30 de mañana
    }

    [Fact]
    public void Vencidos_SeSumanEnHoySoloConElInterruptor()
    {
        var previsto = new[] { A(Hoy.AddDays(-5), MonedaCaja.ARS, ColumnaFlujo.Impuesto, 1_000) };
        var sin = Calcular(Hoy, Hoy.AddDays(2), previsto: previsto);
        var con = Calcular(Hoy, Hoy.AddDays(2), previsto: previsto, incluirVencidos: true);
        Assert.Equal(0, sin.Filas[0].Ars.Columnas[ColumnaFlujo.Impuesto].Importe);
        Assert.Equal(1_000, con.Filas[0].Ars.Columnas[ColumnaFlujo.Impuesto].Importe);
        Assert.Equal(-1_000, con.Filas[0].Ars.SaldoFinal);
        Assert.Equal(new VencidoMoneda(1, 0, 1_000), sin.Ars.Vencido);
    }

    [Fact]
    public void Saldos_Acumulan_ConProyectadas_YEstadosPorMonedaYLinea()
    {
        var r = Calcular(Hoy, Hoy.AddDays(3), saldoArs: 100_000, saldoUsd: 100, minimoArs: 90_000,
            previsto:
            [
                A(Hoy.AddDays(1), MonedaCaja.ARS, ColumnaFlujo.GastoOperativo, 20_000), // 80.000 → MÍNIMO
                A(Hoy.AddDays(1), MonedaCaja.ARS, ColumnaFlujo.VentaProyectada, 50_000), // con proyectadas 130.000 → OK
                A(Hoy.AddDays(2), MonedaCaja.USD, ColumnaFlujo.Impuesto, 150), // −50 → SIN CAJA (la planilla no lo marcaba)
                A(Hoy.AddDays(3), MonedaCaja.ARS, ColumnaFlujo.Financiamiento, 200_000)
            ]);
        var d1 = r.Filas[1]; var d2 = r.Filas[2]; var d3 = r.Filas[3];
        Assert.Equal(80_000, d1.Ars.SaldoFinal); Assert.Equal(EstadoCaja.Minimo, d1.Ars.Estado);
        Assert.Equal(130_000, d1.Ars.SaldoConProyectadas); Assert.Equal(EstadoCaja.Ok, d1.Ars.EstadoConProyectadas);
        Assert.Equal(-20_000, d1.Ars.NetoDia); // la proyectada no entra al neto
        Assert.Equal(-50, d2.Usd.SaldoFinal); Assert.Equal(EstadoCaja.SinCaja, d2.Usd.Estado);
        Assert.Equal(EstadoCaja.Ok, r.Filas[0].Usd.Estado); // sin mínimo en dólares: nunca MÍNIMO
        Assert.Equal(280_000, d3.Ars.SaldoFinal); Assert.Equal(330_000, d3.Ars.SaldoConProyectadas);
        Assert.Equal(-50, r.Usd.SaldoMinimo); Assert.Equal(Hoy.AddDays(2), r.Usd.FechaSaldoMinimo);
        Assert.Equal(2, r.Usd.DiasSinCaja); Assert.Equal(0, r.Ars.DiasSinCaja);
        Assert.Equal(100_000, r.Ars.SaldoHoy);
        Assert.Equal(new ProximosMoneda(200_000, 20_000, 50_000), r.Ars.Proximos7Dias);
        Assert.Equal(EstadoCaja.SinCaja, PartidaRules.Estado(-0.01m, null));
        Assert.Equal(EstadoCaja.Ok, PartidaRules.Estado(0, 0));
    }

    [Fact]
    public void ColumnasMixtas_SumanAIngresosOEgresosSegunElSigno()
    {
        var r = Calcular(Hoy.AddDays(-1), Hoy, real:
        [
            A(Hoy.AddDays(-1), MonedaCaja.USD, ColumnaFlujo.CambioMonedaYTransferencias, -1_000),
            A(Hoy.AddDays(-1), MonedaCaja.ARS, ColumnaFlujo.CambioMonedaYTransferencias, 1_250_000),
            A(Hoy.AddDays(-1), MonedaCaja.ARS, ColumnaFlujo.OtrosMovimientosCaja, -20_000)
        ], saldoUsd: 2_000);
        var f = r.Filas[0];
        Assert.Equal(1_000, f.Usd.TotalEgresos); Assert.Equal(1_000, f.Usd.SaldoFinal);
        Assert.Equal(1_250_000, f.Ars.TotalIngresosConfirmados); Assert.Equal(20_000, f.Ars.TotalEgresos);
        Assert.Equal(1_230_000, f.Ars.SaldoFinal);
    }

    [Fact]
    public void Csv_FormatoArgentino()
    {
        var csv = Encoding.UTF8.GetString(ContabilidadEndpoints.Csv(
        [
            new Partida { Rubro = RubroPartida.GastoOperativo, Tipo = TipoPartida.Egreso, Fecha = new DateOnly(2026, 12, 15), Concepto = "Alquiler; \"local\"",
                Moneda = MonedaCaja.ARS, Importe = 340_000m, Cotizacion = 1250m, ImporteUsd = 272m, Estado = EstadoPartida.Pendiente }
        ], new DateOnly(2026, 12, 21)));
        Assert.StartsWith("\uFEFFFecha;Rubro;Tipo;", csv);
        Assert.Contains("15/12/2026;\"Gastos operativos\";Egreso;\"Alquiler; \"\"local\"\"\";;ARS;340.000,00;1.250,0000;272,00;Vencida;;", csv);
    }
}
