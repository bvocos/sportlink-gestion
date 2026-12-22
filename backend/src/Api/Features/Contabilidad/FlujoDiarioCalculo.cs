using Api.Shared.Database;

namespace Api.Features.Contabilidad;

/// <summary>
/// Suma ya agregada (en base de datos) de una celda: día, moneda y columna. Importe en el sentido de la columna
/// (ver <see cref="SentidoColumna"/>). Ids: los componentes (movimientos de Caja, cuotas o partidas).
/// </summary>
public sealed record AporteFlujo(DateOnly Fecha, MonedaCaja Moneda, ColumnaFlujo Columna, decimal Importe, IReadOnlyList<Guid> Ids);

/// <param name="Real">Movimientos de Caja agregados por día (solo días ≤ hoy).</param>
/// <param name="Previsto">Partidas pendientes y cuotas agregadas por fecha prevista, incluidas las vencidas (fecha &lt; hoy).</param>
/// <param name="MostrarDesde">
/// Primer día que se devuelve, si es posterior a <paramref name="Desde"/>. Sirve para un rango que empieza en el futuro:
/// el cálculo arranca en hoy (saldo de Caja) y el saldo inicial del rango es el saldo de la víspera de este día, es
/// decir Caja + lo previsto neto entre hoy y "desde", con la misma regla de vencidos que el flujo (F-13).
/// </param>
public sealed record EntradaFlujo(
    DateOnly Desde, DateOnly Hasta, DateOnly Hoy, decimal SaldoInicialArs, decimal SaldoInicialUsd,
    IReadOnlyList<AporteFlujo> Real, IReadOnlyList<AporteFlujo> Previsto, bool IncluirVencidosEnHoy,
    decimal? MinimoArs, decimal? MinimoUsd, DateOnly? MostrarDesde = null);

public sealed record CeldaFlujo(decimal Importe, IReadOnlyList<Guid> Ids);

public sealed record MonedaDia(
    IReadOnlyDictionary<ColumnaFlujo, CeldaFlujo> Columnas,
    decimal TotalIngresosConfirmados, decimal TotalEgresos, decimal NetoDia,
    decimal SaldoFinal, decimal SaldoConProyectadas, EstadoCaja Estado, EstadoCaja EstadoConProyectadas);

/// <param name="Tramo">Real (antes de hoy), Hoy (real + previsto pendiente) o Previsto (después de hoy). Ver F-12.</param>
public sealed record FilaFlujo(DateOnly Fecha, bool EsHoy, bool EsReal, string Tramo, MonedaDia Ars, MonedaDia Usd);

public sealed record VencidoMoneda(int Cantidad, decimal Ingresos, decimal Egresos);
public sealed record ProximosMoneda(decimal Ingresos, decimal Egresos, decimal Proyectadas);

public sealed record IndicadoresMoneda(
    decimal SaldoInicial, decimal? SaldoHoy, decimal? SaldoMinimo, DateOnly? FechaSaldoMinimo, int DiasSinCaja,
    VencidoMoneda Vencido, ProximosMoneda Proximos7Dias, decimal? Minimo);

public sealed record ResultadoFlujo(IReadOnlyList<FilaFlujo> Filas, IndicadoresMoneda Ars, IndicadoresMoneda Usd);

/// <summary>Armado del flujo diario a partir de sumas ya agregadas. Puro: sin base de datos, sin reloj.</summary>
public static class FlujoDiarioCalculo
{
    public const string TramoReal = "Real";
    public const string TramoHoy = "Hoy";
    public const string TramoPrevisto = "Previsto";

    private static readonly ColumnaFlujo[] TodasLasColumnas = Enum.GetValues<ColumnaFlujo>();

    public static ResultadoFlujo Calcular(EntradaFlujo e)
    {
        // F-12: lo real solo hasta hoy; lo previsto desde hoy. Lo previsto anterior a hoy es vencido (F-14).
        var real = e.Real.Where(a => a.Fecha <= e.Hoy).ToList();
        var previsto = e.Previsto.Where(a => a.Fecha >= e.Hoy).ToList();
        var vencido = e.Previsto.Where(a => a.Fecha < e.Hoy).ToList();
        var delDia = real.Concat(previsto);
        if (e.IncluirVencidosEnHoy) delDia = delDia.Concat(vencido.Select(a => a with { Fecha = e.Hoy }));
        var porCelda = delDia.GroupBy(a => (a.Fecha, a.Moneda, a.Columna))
            .ToDictionary(g => g.Key, g => new CeldaFlujo(g.Sum(a => a.Importe), g.SelectMany(a => a.Ids).ToList()));

        var filas = new List<FilaFlujo>();
        var saldo = new Dictionary<MonedaCaja, (decimal Confirmado, decimal ConProyectadas)>
        {
            [MonedaCaja.ARS] = (e.SaldoInicialArs, e.SaldoInicialArs),
            [MonedaCaja.USD] = (e.SaldoInicialUsd, e.SaldoInicialUsd)
        };
        for (var dia = e.Desde; dia <= e.Hasta; dia = dia.AddDays(1))
        {
            MonedaDia Moneda(MonedaCaja moneda, decimal? minimo)
            {
                var columnas = TodasLasColumnas.ToDictionary(c => c, c => porCelda.GetValueOrDefault((dia, moneda, c)) ?? new CeldaFlujo(0, []));
                var (ingresos, egresos) = Totales(columnas);
                var neto = ingresos - egresos; // F-08
                var (anterior, anteriorProy) = saldo[moneda];
                var saldoFinal = anterior + neto; // F-09
                var conProyectadas = anteriorProy + neto + columnas[ColumnaFlujo.VentaProyectada].Importe; // F-10
                saldo[moneda] = (saldoFinal, conProyectadas);
                return new MonedaDia(columnas, ingresos, egresos, neto, saldoFinal, conProyectadas,
                    PartidaRules.Estado(saldoFinal, minimo), PartidaRules.Estado(conProyectadas, minimo));
            }
            var ars = Moneda(MonedaCaja.ARS, e.MinimoArs);
            var usd = Moneda(MonedaCaja.USD, e.MinimoUsd);
            var tramo = dia < e.Hoy ? TramoReal : dia == e.Hoy ? TramoHoy : TramoPrevisto;
            filas.Add(new FilaFlujo(dia, dia == e.Hoy, dia < e.Hoy, tramo, ars, usd));
        }

        // Rango que empieza en el futuro: se calculó desde hoy; el saldo inicial es el de la víspera de "desde".
        decimal saldoInicialArs = e.SaldoInicialArs, saldoInicialUsd = e.SaldoInicialUsd;
        if (e.MostrarDesde is { } mostrar && mostrar > e.Desde)
        {
            var vispera = filas.LastOrDefault(x => x.Fecha < mostrar);
            if (vispera is not null) { saldoInicialArs = vispera.Ars.SaldoFinal; saldoInicialUsd = vispera.Usd.SaldoFinal; }
            filas = filas.Where(x => x.Fecha >= mostrar).ToList();
        }

        return new ResultadoFlujo(filas,
            Indicadores(MonedaCaja.ARS, saldoInicialArs, e.MinimoArs, filas, x => x.Ars, vencido, e),
            Indicadores(MonedaCaja.USD, saldoInicialUsd, e.MinimoUsd, filas, x => x.Usd, vencido, e));
    }

    /// <summary>Lo que un aporte suma como ingreso: su importe en columnas de ingreso; en las mixtas, solo si es positivo.</summary>
    private static decimal ComoIngreso(AporteFlujo a) => PartidaRules.Sentido(a.Columna) switch
    {
        SentidoColumna.Ingreso => a.Importe,
        SentidoColumna.Mixto => a.Importe > 0 ? a.Importe : 0,
        _ => 0
    };

    /// <summary>Lo que un aporte suma como egreso (en positivo): su importe en columnas de egreso; en las mixtas, solo si es negativo.</summary>
    private static decimal ComoEgreso(AporteFlujo a) => PartidaRules.Sentido(a.Columna) switch
    {
        SentidoColumna.Egreso => a.Importe,
        SentidoColumna.Mixto => a.Importe < 0 ? -a.Importe : 0,
        _ => 0
    };

    /// <summary>F-06 y F-07. Las columnas mixtas (Caja sin rubro) suman a ingresos si el neto es positivo y a egresos si es negativo.</summary>
    public static (decimal Ingresos, decimal Egresos) Totales(IReadOnlyDictionary<ColumnaFlujo, CeldaFlujo> columnas)
    {
        decimal ingresos = 0, egresos = 0;
        foreach (var (columna, celda) in columnas)
        {
            if (columna == ColumnaFlujo.VentaProyectada) continue; // solo en la línea con proyectadas (F-10)
            switch (PartidaRules.Sentido(columna))
            {
                case SentidoColumna.Ingreso: ingresos += celda.Importe; break;
                case SentidoColumna.Egreso: egresos += celda.Importe; break;
                default:
                    if (celda.Importe > 0) ingresos += celda.Importe; else egresos -= celda.Importe;
                    break;
            }
        }
        return (ingresos, egresos);
    }

    private static IndicadoresMoneda Indicadores(MonedaCaja moneda, decimal saldoInicial, decimal? minimo, List<FilaFlujo> filas,
        Func<FilaFlujo, MonedaDia> de, List<AporteFlujo> vencido, EntradaFlujo e)
    {
        var hoy = filas.FirstOrDefault(x => x.EsHoy);
        var minima = filas.OrderBy(x => de(x).SaldoFinal).ThenBy(x => x.Fecha).FirstOrDefault();
        var vencidoMoneda = vencido.Where(a => a.Moneda == moneda).ToList();
        // Próximos 7 días (hoy incluido): solo lo previsto, aunque el rango elegido termine antes.
        var proximos = e.Previsto.Where(a => a.Moneda == moneda && a.Fecha >= e.Hoy && a.Fecha <= e.Hoy.AddDays(6)).ToList();
        return new IndicadoresMoneda(
            saldoInicial,
            hoy is null ? null : de(hoy).SaldoFinal,
            minima is null ? null : de(minima).SaldoFinal,
            minima?.Fecha,
            filas.Count(x => de(x).SaldoFinal < 0),
            new VencidoMoneda(vencidoMoneda.Sum(a => a.Ids.Count),
                vencidoMoneda.Sum(ComoIngreso),
                vencidoMoneda.Sum(ComoEgreso)),
            new ProximosMoneda(
                proximos.Where(a => a.Columna != ColumnaFlujo.VentaProyectada).Sum(ComoIngreso),
                proximos.Sum(ComoEgreso),
                proximos.Where(a => a.Columna == ColumnaFlujo.VentaProyectada).Sum(a => a.Importe)),
            minimo);
    }
}
