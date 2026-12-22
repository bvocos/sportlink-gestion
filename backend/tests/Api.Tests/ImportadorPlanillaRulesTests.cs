using System.IO.Compression;
using System.Text;
using Api.Features.Contabilidad.Importador;
using Api.Shared.Database;

namespace Api.Tests;

/// <summary>Importador de la planilla, Fase 2: lectura, mapeo por hoja, montos, estados, defectos, totales y CSV (sin base).</summary>
public sealed class ImportadorPlanillaRulesTests
{
    private static readonly DateOnly D = new(2026, 12, 10);

    private static (LecturaPlanilla Lectura, List<FilaInterpretada> Filas, List<DefectoPlanilla> Defectos) Leer(PlanillaSintetica p)
    {
        var lectura = PlanillaLector.Leer(p.Bytes());
        var defectos = new List<DefectoPlanilla>(lectura.Defectos);
        foreach (var h in lectura.Hojas) defectos.AddRange(h.Defectos);
        var filas = lectura.Hojas.Where(h => h.Importable).SelectMany(h => h.Filas.Select(f => PlanillaInterpretacion.Interpretar(h.Spec!, f, defectos)))
            .Where(f => !f.Vacia).ToList();
        return (lectura, filas, defectos);
    }

    // ── Mapeo por hoja ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Financiamiento", RubroPartida.Financiamiento)]
    [InlineData("Ventas confirmadas", RubroPartida.CobroVenta)]
    [InlineData("Deudores", RubroPartida.CobroVenta)]
    [InlineData("Ventas proyectadas", RubroPartida.VentaProyectada)]
    [InlineData("Gastos importación", RubroPartida.GastoImportacion)]
    [InlineData("Salidas bancarias", RubroPartida.SalidaBancaria)]
    [InlineData("Gastos operativos", RubroPartida.GastoOperativo)]
    [InlineData("Impuestos", RubroPartida.Impuesto)]
    [InlineData("Otros egresos", RubroPartida.OtroEgreso)]
    public void CadaHoja_UsdLiquidadoEnDolares_UnaPartidaEnUsd_YEnPesos_UsdPorTc(string hoja, RubroPartida rubro)
    {
        var (lectura, filas, _) = Leer(new PlanillaSintetica()
            .Movimiento(hoja, D, "Uno", "USD", usd: 1_000m)
            .Movimiento(hoja, D.AddDays(1), "Dos", "ARS", usd: 100m, tc: 1_450m));
        var h = lectura.Hojas.Single(x => x.Nombre == hoja);
        Assert.True(h.Importable, string.Join(" / ", h.ProblemasEncabezado));
        Assert.Equal(3, h.FilaEncabezado);
        Assert.Equal(2, filas.Count);
        Assert.All(filas, f => Assert.Equal(rubro, f.Spec.Rubro));
        Assert.Equal([new MontoFila(MonedaCaja.USD, 1_000m)], filas[0].Montos);
        Assert.Equal([new MontoFila(MonedaCaja.ARS, 145_000m)], filas[1].Montos);
        Assert.Equal(1_450m, filas[1].Cotizacion);
        Assert.Equal("Uno", filas[0].Concepto);
        Assert.Equal(D, filas[0].Fecha);
        // Control de totales: lo recalculado coincide con Total ARS / Total USD de la planilla.
        Assert.Equal(145_000m, h.TotalArsPlanilla);
        Assert.Equal(1_000m, h.TotalUsdPlanilla);
    }

    [Theory]
    [InlineData("Financiamiento")]
    [InlineData("Salidas bancarias")]
    public void ArsDirecto_ConUsdLiquidadoEnDolares_DaDosPartidas_YEnPesosSeSuma(string hoja)
    {
        var (lectura, filas, defectos) = Leer(new PlanillaSintetica()
            .Movimiento(hoja, D, "Mixta", "USD", usd: 500m, arsDirecto: 20_000m)
            .Movimiento(hoja, D, "Pesos", "ARS", usd: 10m, tc: 1_000m, arsDirecto: 5_000m));
        Assert.Equal([new MontoFila(MonedaCaja.USD, 500m), new MontoFila(MonedaCaja.ARS, 20_000m)], filas[0].Montos);
        Assert.Equal([new MontoFila(MonedaCaja.ARS, 15_000m)], filas[1].Montos);
        var h = lectura.Hojas.Single(x => x.Nombre == hoja);
        Assert.Equal(35_000m, h.TotalArsPlanilla); // la planilla suma el ARS directo en las dos liquidaciones
        Assert.DoesNotContain(defectos, d => d.Tipo == PlanillaInterpretacion.ArsDirectoNoSuma);
    }

    [Fact]
    public void Impuestos_ArsDirectoMasUsdPorTc_YEncabezadoDuplicadoSeResuelvePorOrden()
    {
        var (lectura, filas, defectos) = Leer(new PlanillaSintetica()
            .Movimiento("Impuestos", D, "Ganancias", "ARS", arsDirecto: 87_607.55m)
            .Movimiento("Impuestos", D, "Mixto", "ARS", usd: 10m, tc: 1_000m, arsDirecto: 500m)
            .Movimiento("Impuestos", D, "Dólares", "USD", usd: 20m, arsDirecto: 300m));
        var h = lectura.Hojas.Single(x => x.Nombre == "Impuestos");
        Assert.Equal("D", h.Letras[RolColumna.ImporteArsDirecto]);
        Assert.Equal("H", h.Letras[RolColumna.ImporteArsCalculado]);
        Assert.Equal([new MontoFila(MonedaCaja.ARS, 87_607.55m)], filas[0].Montos);
        Assert.Equal([new MontoFila(MonedaCaja.ARS, 10_500m)], filas[1].Montos);
        // Liquidación USD con ARS directo: dos partidas, y se avisa que la planilla no suma esos pesos.
        Assert.Equal([new MontoFila(MonedaCaja.USD, 20m), new MontoFila(MonedaCaja.ARS, 300m)], filas[2].Montos);
        Assert.Contains(defectos, d => d.Tipo == PlanillaInterpretacion.ArsDirectoNoSuma && d.Fila == 6);
    }

    /// <summary>H-1: el flujo de la planilla leía 'Gastos operativos'!D (USD) como pesos. Acá el gasto en pesos es una partida ARS.</summary>
    [Fact]
    public void H1_GastoOperativoEnPesos_EsPartidaEnPesos_YElDeDolaresSoloEnDolares()
    {
        var (lectura, filas, defectos) = Leer(new PlanillaSintetica()
            .Movimiento("Gastos operativos", D, "Gastos bancarios", "USD", usd: 1_087.40m, estado: "Pagado")
            .Movimiento("Gastos operativos", D.AddDays(5), "Pago cta cte", "ARS", arsManual: 340_000m, estado: "Pagado"));
        Assert.Equal([new MontoFila(MonedaCaja.USD, 1_087.40m)], filas[0].Montos);
        Assert.Equal([new MontoFila(MonedaCaja.ARS, 340_000m)], filas[1].Montos);
        var h = lectura.Hojas.Single(x => x.Nombre == "Gastos operativos");
        Assert.Equal(340_000m, h.TotalArsPlanilla);
        Assert.Equal(1_087.40m, h.TotalUsdPlanilla);
        // El importe en pesos está cargado a mano en la columna con fórmula: se usa y se informa.
        Assert.Contains(defectos, d => d.Tipo == PlanillaInterpretacion.PisadoAMano && d.Hoja == "Gastos operativos" && d.Columna == "G");
    }

    [Fact]
    public void Cobros_ClienteEnConcepto_PedidoYCuotaEnDetalle_CodigoDeVentaYComision()
    {
        var (_, filas, _) = Leer(new PlanillaSintetica()
            .Fila("Deudores", (RolColumna.Cliente, "ANDRÉS PÉREZ"), (RolColumna.Cuota, "#3"), (RolColumna.FechaAlternativa, D), (RolColumna.Moneda, "USD"),
                (RolColumna.ImporteUsd, 1_234.5m), (RolColumna.Estado, "Pendiente"), (RolColumna.Nota, "Padelgrass · Venta 5152834d"))
            .Fila("Ventas confirmadas", (RolColumna.Pedido, "P-010"), (RolColumna.Cliente, "JUAN GOMEZ"), (RolColumna.Fecha, D), (RolColumna.Detalle, "2 canchas"),
                (RolColumna.ImporteVentaOriginal, 6_100m), (RolColumna.ImportePagado, 5_250m), (RolColumna.ImporteUsd, 6_100m), (RolColumna.Moneda, "USD"),
                (RolColumna.Estado, "Cobrado")));
        var deudor = filas.Single(f => f.Hoja == "Deudores");
        Assert.Equal("ANDRÉS PÉREZ", deudor.Concepto);
        Assert.Equal("Cuota #3", deudor.Detalle);
        Assert.Equal(3, deudor.NumeroCuota);
        Assert.Equal("5152834d", deudor.CodigoVenta);
        Assert.Equal(D, deudor.Fecha); // sin fecha de cobro: el vencimiento
        var venta = filas.Single(f => f.Hoja == "Ventas confirmadas");
        Assert.Equal("Pedido P-010 · 2 canchas", venta.Detalle);
        Assert.Equal(850m, venta.Comision);
        Assert.Equal(6_100m, venta.ImporteVenta);
        Assert.Equal(EstadoFila.Hecho, venta.Estado);
    }

    [Fact]
    public void Comision_SoloEnLasFilasQueLaTienen_ComoLaPlanilla()
    {
        var (_, filas, _) = Leer(new PlanillaSintetica()
            // Sin importe pagado (la planilla da Comision = F − 0): no hay comisión, no se guarda nada.
            .Fila("Ventas confirmadas", (RolColumna.Cliente, "A"), (RolColumna.Fecha, D), (RolColumna.ImporteVentaOriginal, 2_800m),
                (RolColumna.ImporteUsd, 2_800m), (RolColumna.Moneda, "USD"), (RolColumna.Estado, "Cobrado"))
            // Venta igual a lo pagado: comisión cero, no se guarda.
            .Fila("Ventas confirmadas", (RolColumna.Cliente, "B"), (RolColumna.Fecha, D), (RolColumna.ImporteVentaOriginal, 1_000m), (RolColumna.ImportePagado, 1_000m),
                (RolColumna.ImporteUsd, 1_000m), (RolColumna.Moneda, "USD"), (RolColumna.Estado, "Pendiente"))
            // Lo pagado supera la venta: no se calcula.
            .Fila("Ventas confirmadas", (RolColumna.Cliente, "C"), (RolColumna.Fecha, D), (RolColumna.ImporteVentaOriginal, 900m), (RolColumna.ImportePagado, 1_000m),
                (RolColumna.ImporteUsd, 900m), (RolColumna.Moneda, "USD"), (RolColumna.Estado, "Pendiente"))
            // Liquidada en pesos: la comisión queda en dólares, como en la planilla.
            .Fila("Ventas confirmadas", (RolColumna.Cliente, "D"), (RolColumna.Fecha, D), (RolColumna.ImporteVentaOriginal, 2_400m), (RolColumna.ImportePagado, 1_900m),
                (RolColumna.ImporteUsd, 2_400m), (RolColumna.Moneda, "ARS"), (RolColumna.Cotizacion, 1_615m), (RolColumna.Estado, "Cobrado")));
        var porCliente = filas.Where(f => f.Hoja == "Ventas confirmadas").ToDictionary(f => f.Concepto);
        foreach (var c in new[] { "A", "B", "C" }) { Assert.Null(porCliente[c].Comision); Assert.Null(porCliente[c].ImporteVenta); }
        Assert.Equal((2_400m, 500m), (porCliente["D"].ImporteVenta!.Value, porCliente["D"].Comision!.Value));
        Assert.Equal(MonedaCaja.ARS, porCliente["D"].Montos.Single().Moneda);
    }

    [Fact]
    public void HojasFueraDeAlcance_SeInforman_YNoSeImportan()
    {
        var lectura = PlanillaLector.Leer(new PlanillaSintetica().Bytes());
        foreach (var hoja in new[] { "Negocio", "Feriados", PlanillaHojas.HojaFlujo })
        {
            var h = lectura.Hojas.Single(x => x.Nombre == hoja);
            Assert.False(h.Importable);
            Assert.NotEmpty(h.ProblemasEncabezado);
        }
    }

    // ── Encabezados ───────────────────────────────────────────────────────────

    [Fact]
    public void EncabezadoNoReconocido_OFaltante_LaHojaNoSeImporta_YLasDemasSi()
    {
        var spec = PlanillaHojas.Buscar("Gastos operativos")!;
        var conDeMas = spec.Columnas.Select(c => (c.Encabezado, c.Rol)).Append(("Responsable", RolColumna.Ignorada)).ToList();
        var sinTc = spec.Columnas.Where(c => c.Rol != RolColumna.Cotizacion).Select(c => (c.Encabezado, c.Rol)).ToList();
        var (lectura, filas, _) = Leer(new PlanillaSintetica()
            .Encabezados("Gastos operativos", conDeMas).Movimiento("Gastos operativos", D, "X", "USD", usd: 1m)
            .Encabezados("Otros egresos", sinTc.Select(c => (c.Encabezado, c.Rol == RolColumna.ImporteArsCalculado ? RolColumna.ImporteArsCalculado : c.Rol)).ToList())
            .Movimiento("Otros egresos", D, "Y", "USD", usd: 1m)
            .Movimiento("Impuestos", D, "Z", "ARS", arsDirecto: 1m));
        var operativos = lectura.Hojas.Single(x => x.Nombre == "Gastos operativos");
        Assert.False(operativos.Importable);
        Assert.Contains(operativos.ProblemasEncabezado, x => x.Contains("Responsable"));
        var otros = lectura.Hojas.Single(x => x.Nombre == "Otros egresos");
        Assert.False(otros.Importable);
        Assert.Contains(otros.ProblemasEncabezado, x => x.Contains("\"TC\""));
        Assert.Single(filas);
        Assert.Equal("Impuestos", filas[0].Hoja);
    }

    [Fact]
    public void Encabezados_SinTildesNiMayusculasNiEspacios()
    {
        var spec = PlanillaHojas.Buscar("Gastos operativos")!;
        var raros = spec.Columnas.Select(c => ($"  {c.Encabezado.ToUpperInvariant().Replace("Ó", "O")}  ", c.Rol)).ToList();
        var (lectura, filas, _) = Leer(new PlanillaSintetica().Encabezados("Gastos operativos", raros).Movimiento("Gastos operativos", D, "X", "USD", usd: 7m));
        Assert.True(lectura.Hojas.Single(x => x.Nombre == "Gastos operativos").Importable);
        Assert.Equal(7m, Assert.Single(filas).Montos.Single().Importe);
    }

    // ── Estados ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Pendiente", EstadoFila.Pendiente)] [InlineData("Vencida", EstadoFila.Pendiente)] [InlineData("VENCIDO", EstadoFila.Pendiente)]
    [InlineData("Cobrado", EstadoFila.Hecho)] [InlineData("Pagado", EstadoFila.Hecho)] [InlineData("pagada", EstadoFila.Hecho)] [InlineData("Liquidado", EstadoFila.Hecho)]
    [InlineData("Anulado", EstadoFila.Anulado)] [InlineData("Anulada", EstadoFila.Anulado)] [InlineData("Cerrada", EstadoFila.Cerrada)]
    [InlineData("En revisión", EstadoFila.Desconocido)]
    public void Estado_SeMapea(string texto, EstadoFila esperado) => Assert.Equal(esperado, PlanillaHojas.Estado(texto));

    [Fact]
    public void EstadoVacioORaro_NoSeImporta_YSeInforma()
    {
        var (_, filas, defectos) = Leer(new PlanillaSintetica()
            .Movimiento("Otros egresos", D, "Vacío", "USD", usd: 1m, estado: "")
            .Movimiento("Otros egresos", D, "Raro", "USD", usd: 2m, estado: "En revisión")
            .Movimiento("Otros egresos", D, "Cerrada fuera de proyectadas", "USD", usd: 3m, estado: "Cerrada"));
        Assert.All(filas, f => Assert.NotNull(f.Omitida));
        Assert.Contains(defectos, d => d.Tipo == PlanillaInterpretacion.EstadoVacio && d.Fila == 4);
        Assert.Equal(2, defectos.Count(d => d.Tipo == PlanillaInterpretacion.EstadoRaro));
    }

    // ── Defectos ──────────────────────────────────────────────────────────────

    [Fact]
    public void Defectos_FechasMonedaTcYFilasVacias()
    {
        var (lectura, filas, defectos) = Leer(new PlanillaSintetica()
            .Movimiento("Gastos importación", D, "Sin moneda", "", usd: 100m)
            .Movimiento("Gastos importación", D, "Moneda rara", "EUR", usd: 100m)
            .Movimiento("Gastos importación", D, "Sin TC", "ARS", usd: 100m)
            .Fila("Gastos importación", (RolColumna.Concepto, "Sin fecha"), (RolColumna.Moneda, "USD"), (RolColumna.ImporteUsd, 50m), (RolColumna.Estado, "Pendiente"))
            .Fila("Gastos importación", (RolColumna.Concepto, "Fecha imposible"), (RolColumna.Fecha, "31/02/2026"), (RolColumna.Moneda, "USD"), (RolColumna.ImporteUsd, 50m), (RolColumna.Estado, "Pendiente"))
            .Fila("Gastos importación", (RolColumna.Concepto, "Fecha fuera de rango"), (RolColumna.Fecha, new DateOnly(1999, 1, 1)), (RolColumna.Moneda, "USD"), (RolColumna.ImporteUsd, 50m), (RolColumna.Estado, "Pendiente"))
            .Fila("Gastos importación", (RolColumna.Concepto, "Solo texto, sin fecha ni importe"))
            .Movimiento("Gastos importación", D, "Fecha en texto", "USD", usd: 9m)
            .Ajustar("Gastos importación", ws => ws.Cell("B11").Value = "15/12/2026"));
        Assert.Contains(defectos, d => d.Tipo == PlanillaInterpretacion.MonedaFaltante && d.Fila == 4);
        Assert.Contains(defectos, d => d.Tipo == PlanillaInterpretacion.MonedaDesconocida && d.Fila == 5);
        Assert.Contains(defectos, d => d.Tipo == PlanillaInterpretacion.TcFaltante && d.Fila == 6);
        Assert.Contains(defectos, d => d.Tipo == PlanillaInterpretacion.FechaFaltante && d.Fila == 7);
        Assert.Contains(defectos, d => d.Tipo == PlanillaInterpretacion.FechaImposible && d.Fila == 8);
        Assert.Contains(defectos, d => d.Tipo == PlanillaInterpretacion.FechaImposible && d.Fila == 9);
        Assert.Equal(6, filas.Count(f => f.Omitida is not null));
        // Una fila con solo texto (sin fecha ni importe) se ignora sin avisar; las filas vacías con fórmula también.
        Assert.DoesNotContain(filas, f => f.Fila == 10);
        Assert.DoesNotContain(defectos, d => d.Fila == 10);
        Assert.Equal(new DateOnly(2026, 12, 15), filas.Single(f => f.Fila == 11).Fecha);
        Assert.Null(filas.Single(f => f.Fila == 11).Omitida);
        Assert.True(lectura.Hojas.Single(h => h.Nombre == "Gastos importación").Filas.Count > filas.Count);
    }

    [Fact]
    public void Defectos_TotalesPisadosOFaltantes_FlujoSinFormula_DatosSinEncabezado_YArribaDelEncabezado()
    {
        var (_, filasVc, defectos) = Leer(new PlanillaSintetica()
            .Fila("Ventas confirmadas", (RolColumna.Cliente, "A"), (RolColumna.Fecha, D), (RolColumna.ImporteUsd, 27_104m), (RolColumna.Moneda, "USD"),
                (RolColumna.TotalUsd, new Manual(11_512m)), (RolColumna.Estado, "Cobrado"))
            .Fila("Ventas confirmadas", (RolColumna.Cliente, "B"), (RolColumna.Fecha, D), (RolColumna.ImporteUsd, 10m), (RolColumna.TotalArs, new Manual(null)),
                (RolColumna.Moneda, "ARS"), (RolColumna.Cotizacion, 1_000m), (RolColumna.Estado, "Pendiente"))
            .Movimiento("Financiamiento", D, "Préstamo", "USD", usd: 1_000m, estado: "Liquidado")
            .Ajustar("Financiamiento", ws => ws.Cell("O4").Value = "DUDA")
            .Ajustar("Gastos importación", ws => { ws.Cell("C2").Value = "Garantía"; ws.Cell("D2").Value = 500; })
            .Ajustar(PlanillaHojas.HojaFlujo, ws => ws.Cell("D8").Value = 123));
        // Total tipeado a mano distinto de la entrada: informativo, no defecto de importe.
        Assert.Contains(defectos, d => d.Tipo == PlanillaInterpretacion.TotalDistintoVenta && d.Hoja == "Ventas confirmadas" && d.Fila == 4 && d.Columna == "N"
            && d.Mensaje.StartsWith("venta USD 27.104, cobrado USD 11.512"));
        Assert.DoesNotContain(defectos, d => d.Tipo == PlanillaInterpretacion.PisadoAMano && d.Hoja == "Ventas confirmadas");
        var cobrada = filasVc.Single(f => f.Hoja == "Ventas confirmadas" && f.Fila == 4);
        Assert.Equal([new MontoFila(MonedaCaja.USD, 11_512m)], cobrada.Montos);
        Assert.Equal([new MontoFila(MonedaCaja.USD, 27_104m)], cobrada.MontosEntrada!);
        Assert.Contains(defectos, d => d.Tipo == PlanillaInterpretacion.TotalArsFaltante && d.Hoja == "Ventas confirmadas" && d.Fila == 5);
        Assert.Contains(defectos, d => d.Tipo == PlanillaInterpretacion.FlujoSinFormula && d.Fila == 8 && d.Columna == "D");
        Assert.Single(defectos, d => d.Tipo == PlanillaInterpretacion.FlujoSinFormula);
        Assert.Contains(defectos, d => d.Tipo == PlanillaInterpretacion.DatosSinEncabezado && d.Hoja == "Financiamiento" && d.Mensaje.Contains('O'));
        Assert.Contains(defectos, d => d.Tipo == PlanillaInterpretacion.DatosSobreEncabezado && d.Hoja == "Gastos importación" && d.Fila == 2);
    }

    // ── Control de totales ────────────────────────────────────────────────────

    [Fact]
    public void ControlDeTotales_CoincideConLaPlanilla_YUnTotalTipeadoManda()
    {
        var limpia = new PlanillaSintetica()
            .Movimiento("Salidas bancarias", D, "Macro", "USD", usd: 35_440m, estado: "Pagada")
            .Movimiento("Salidas bancarias", D, "Ajuste", "ARS", usd: 2_325.12m, tc: 1_640m, estado: "Pagada");
        var (lectura, filas, _) = Leer(limpia);
        var h = lectura.Hojas.Single(x => x.Nombre == "Salidas bancarias");
        Assert.Equal(h.TotalUsdPlanilla, filas.SelectMany(f => f.Montos).Where(m => m.Moneda == MonedaCaja.USD).Sum(m => m.Importe));
        Assert.Equal(h.TotalArsPlanilla, filas.SelectMany(f => f.Montos).Where(m => m.Moneda == MonedaCaja.ARS).Sum(m => m.Importe));

        var sembrada = new PlanillaSintetica()
            .Movimiento("Salidas bancarias", D, "Macro", "USD", usd: 35_440m, estado: "Pagada")
            .Ajustar("Salidas bancarias", ws => ws.Cell("K4").Value = 35_000);
        var (l2, f2, d2) = Leer(sembrada);
        var h2 = l2.Hojas.Single(x => x.Nombre == "Salidas bancarias");
        Assert.Equal(35_000m, h2.TotalUsdPlanilla);
        // Se importa lo que la planilla suma en su flujo (el total tipeado); la entrada queda informativa.
        Assert.Equal(35_000m, f2.Single().Montos.Single().Importe);
        Assert.Equal(35_440m, f2.Single().MontosEntrada!.Single().Importe);
        Assert.Contains(d2, d => d.Tipo == PlanillaInterpretacion.TotalDistintoImporte && d.Columna == "K" && d.Mensaje.StartsWith("importe USD 35.440, pagado USD 35.000"));
        Assert.DoesNotContain(d2, d => d.Tipo == PlanillaInterpretacion.PisadoAMano);
    }

    [Fact]
    public void Observacion_MuestraEntradaYTotal_SegunHojaYEstado()
    {
        var vc = PlanillaHojas.Importables.Single(h => h.Nombre == "Ventas confirmadas");
        var gastos = PlanillaHojas.Importables.Single(h => h.Nombre == "Gastos operativos");
        Assert.Equal("venta USD 27.104, cobrado USD 11.512", PlanillaInterpretacion.Observacion(vc, EstadoFila.Hecho, "venta", 27_104m, 11_512m, MonedaCaja.USD));
        Assert.Equal("venta USD 6.100, a cobrar USD 850", PlanillaInterpretacion.Observacion(vc, EstadoFila.Pendiente, "venta", 6_100m, 850m, MonedaCaja.USD));
        Assert.Equal("importe ARS 1.000,5, pagado ARS 900", PlanillaInterpretacion.Observacion(gastos, EstadoFila.Hecho, "importe", 1_000.5m, 900m, MonedaCaja.ARS));
    }

    // ── Texto, códigos y archivo ──────────────────────────────────────────────

    [Theory]
    [InlineData("Padelgrass 12 mm · Venta 5152834D", "5152834d")]
    [InlineData("venta n° abcdef12 cobrada", "abcdef12")]
    [InlineData("Sin código", null)]
    [InlineData("Venta 12345", null)]
    public void CodigoDeVenta(string nota, string? esperado) => Assert.Equal(esperado, PlanillaHojas.CodigoVenta(nota));

    [Fact]
    public void Palabras_SinTildesNiOrden() =>
        Assert.True(PlanillaHojas.Palabras("ANDRÉS  SANTARROSA").SetEquals(PlanillaHojas.Palabras("Santarrosa, Andres")));

    [Theory]
    [InlineData("=HYPERLINK(\"x\")", "'=HYPERLINK(\"x\")")]
    [InlineData("+54 351", "'+54 351")]
    [InlineData("-1", "'-1")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("Pago normal", "Pago normal")]
    public void Csv_NeutralizaFormulas(string valor, string esperado) => Assert.Equal(esperado, ImportadorPlanillaService.Neutralizar(valor));

    [Fact]
    public void Csv_FormatoArgentino_ConBom_YCeldasNeutralizadas()
    {
        var fila = new FilaReporte("Gastos operativos", 4, "planilla:Gastos operativos:4", DestinoFila.NuevaPendiente, RubroPartida.GastoOperativo,
            MonedaCaja.ARS, 1_234.5m, D, "=cmd|' /C calc'!A0", "@detalle", "Pendiente", null, false, null, null, null, null, null, null);
        var efecto = new EfectoMoneda(0, 0, null, 0, 0, 0, 0);
        var r = new ReporteImportacion("x.xlsx", DateTimeOffset.UtcNow, false, [], [fila], [], [], [], [],
            new EfectoFlujo(D, D, D, efecto, efecto, efecto, efecto), new Dictionary<string, int>(), [], []);
        var bytes = ImportadorPlanillaService.Csv(r);
        Assert.Equal(Encoding.UTF8.GetPreamble(), bytes[..3]);
        var texto = Encoding.UTF8.GetString(bytes[3..]);
        Assert.Contains("\"'=cmd|' /C calc'!A0\"", texto);
        Assert.Contains("\"'@detalle\"", texto);
        Assert.Contains("1.234,50", texto);
        Assert.Contains("10/12/2026", texto);
        Assert.Contains(';', texto.Split("\r\n")[0]);
    }

    [Fact]
    public void ValidarArchivo_TipoTamanioYContenido()
    {
        var valido = new PlanillaSintetica().Bytes();
        Assert.Null(PlanillaLector.ValidarArchivo("planilla.xlsx", valido));
        Assert.NotNull(PlanillaLector.ValidarArchivo("planilla.csv", valido));
        Assert.NotNull(PlanillaLector.ValidarArchivo("planilla.xlsx", Encoding.UTF8.GetBytes("hola;chau")));
        Assert.NotNull(PlanillaLector.ValidarArchivo("planilla.xlsx", []));
        Assert.NotNull(PlanillaLector.ValidarArchivo("planilla.xlsx", new byte[PlanillaLector.MaxBytes + 1]));
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true)) zip.CreateEntry("otra-cosa.txt");
        Assert.NotNull(PlanillaLector.ValidarArchivo("planilla.xlsx", ms.ToArray()));
    }
}
