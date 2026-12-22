using System.Globalization;
using Api.Shared.Database;

namespace Api.Features.Contabilidad.Importador;

/// <summary>Valor ya calculado de una celda (nunca la fórmula). <see cref="Formula"/>: la celda tiene fórmula.</summary>
public sealed record Celda(string Columna, decimal? Numero, DateOnly? Fecha, string? Texto, bool Formula, bool Error = false)
{
    public bool Vacia => Numero is null && Fecha is null && Texto is null && !Error;
}

/// <param name="ColumnasSinEncabezado">Letras de columnas con datos en esta fila que no tienen encabezado.</param>
public sealed record FilaCruda(int Numero, IReadOnlyDictionary<RolColumna, Celda> Celdas, IReadOnlyList<string> ColumnasSinEncabezado);

public sealed record DefectoPlanilla(string Hoja, int? Fila, string? Columna, string Tipo, string Mensaje);

/// <param name="Spec">null: la hoja no se importa (fuera de alcance o desconocida).</param>
/// <param name="ProblemasEncabezado">Si no está vacía, la hoja no se importa.</param>
/// <param name="TotalArsPlanilla">Suma de las celdas numéricas de "Total ARS" debajo del encabezado.</param>
public sealed record HojaLeida(string Nombre, HojaSpec? Spec, int? FilaEncabezado, IReadOnlyDictionary<RolColumna, string> Letras,
    IReadOnlyList<string> ProblemasEncabezado, IReadOnlyList<FilaCruda> Filas, decimal TotalArsPlanilla, decimal TotalUsdPlanilla,
    IReadOnlyList<DefectoPlanilla> Defectos)
{
    public bool Importable => Spec is not null && ProblemasEncabezado.Count == 0;
}

public sealed record LecturaPlanilla(IReadOnlyList<HojaLeida> Hojas, IReadOnlyList<DefectoPlanilla> Defectos);

public sealed record MontoFila(MonedaCaja Moneda, decimal Importe);

/// <summary>Una fila de una hoja importable, ya interpretada. Sin base de datos.</summary>
/// <param name="Omitida">Motivo por el que la fila no se puede importar (error de la planilla), o null.</param>
/// <param name="Montos">Una o dos partidas (ARS directo + USD liquidado en dólares).</param>
public sealed record FilaInterpretada(
    string Hoja, int Fila, HojaSpec Spec, DateOnly? Fecha, EstadoFila? Estado, string? EstadoTexto,
    string Concepto, string? Detalle, string? Nota, string? Cliente, string? CodigoVenta, int? NumeroCuota,
    decimal? Cotizacion, IReadOnlyList<MontoFila> Montos, decimal TotalArsPlanilla, decimal TotalUsdPlanilla,
    decimal ImporteUsdInformado, decimal? Comision, string? Omitida, bool Vacia, IReadOnlyList<MontoFila>? MontosEntrada = null,
    decimal? ImporteVenta = null);

/// <summary>Interpretación pura de la planilla: encabezados, fechas, monedas, importes, estados y defectos.</summary>
public static class PlanillaInterpretacion
{
    public const string PisadoAMano = "Importe cargado a mano en columna con fórmula";
    public const string TotalDistintoVenta = "Total distinto del importe de venta (informativo)";
    public const string TotalDistintoImporte = "Total distinto del importe (informativo)";
    public const string TotalArsFaltante = "Falta Total ARS";
    public const string TotalUsdFaltante = "Falta Total USD";
    public const string FlujoSinFormula = "Fila del flujo sin fórmula";
    public const string MonedaFaltante = "Falta la moneda";
    public const string MonedaDesconocida = "Moneda desconocida";
    public const string TcFaltante = "Falta el TC";
    public const string FechaFaltante = "Falta la fecha";
    public const string FechaImposible = "Fecha imposible";
    public const string EstadoRaro = "Estado raro";
    public const string EstadoVacio = "Estado vacío";
    public const string ImporteFaltante = "Falta el importe";
    public const string ImporteInvalido = "Importe inválido";
    public const string CalculoDistinto = "Cálculo distinto al esperado";
    public const string ArsDirectoNoSuma = "ARS directo fuera del total";
    public const string DatosSinEncabezado = "Datos sin encabezado";
    public const string DatosSobreEncabezado = "Datos arriba del encabezado";
    public const string Encabezado = "Encabezado";

    private static readonly CultureInfo Ar = CultureInfo.GetCultureInfo("es-AR");

    /// <summary>
    /// Asigna cada columna esperada a la primera columna (de izquierda a derecha) con ese encabezado; así una hoja
    /// con dos encabezados iguales ("Importe ARS" en Impuestos) se resuelve por orden. Devuelve los problemas:
    /// encabezados que faltan y encabezados que no se reconocen (cualquiera de los dos impide importar la hoja).
    /// </summary>
    public static (Dictionary<RolColumna, string> Letras, List<string> Problemas, int Coincidencias) AsignarColumnas(
        HojaSpec spec, IReadOnlyList<(string Letra, string Texto)> encabezados)
    {
        var libres = encabezados.Where(x => PlanillaHojas.Normalizar(x.Texto).Length > 0).ToList();
        var letras = new Dictionary<RolColumna, string>();
        var problemas = new List<string>();
        var coincidencias = 0;
        var ignoradas = 0;
        foreach (var col in spec.Columnas)
        {
            var i = libres.FindIndex(x => PlanillaHojas.Normalizar(x.Texto) == PlanillaHojas.Normalizar(col.Encabezado));
            if (i < 0) { problemas.Add($"Falta la columna \"{col.Encabezado}\"."); continue; }
            coincidencias++;
            if (col.Rol == RolColumna.Ignorada) ignoradas++;
            else letras[col.Rol] = libres[i].Letra;
            libres.RemoveAt(i);
        }
        problemas.AddRange(libres.Select(x => $"Encabezado no reconocido en la columna {x.Letra}: \"{x.Texto.Trim()}\"."));
        return (letras, problemas, coincidencias);
    }

    /// <summary>Texto informativo de la diferencia entre la entrada y el total: "venta USD 27.104, cobrado USD 11.512".</summary>
    public static string Observacion(HojaSpec spec, EstadoFila? estado, string nombreEntrada, decimal entrada, decimal total, MonedaCaja moneda)
    {
        var ingreso = spec.EsCobro || spec.SoloPendientes || spec.Rubro == RubroPartida.Financiamiento;
        var nombreTotal = estado switch
        {
            EstadoFila.Hecho => ingreso ? "cobrado" : "pagado",
            EstadoFila.Pendiente => ingreso ? "a cobrar" : "a pagar",
            _ => "total"
        };
        string M(decimal v) => $"{moneda} {v.ToString("#,##0.##", Ar)}";
        return $"{nombreEntrada} {M(entrada)}, {nombreTotal} {M(total)}";
    }

    public static decimal? Numero(Celda? c, out bool textoInvalido)
    {
        textoInvalido = false;
        if (c is null) return null;
        if (c.Numero is { } n) return n;
        if (string.IsNullOrWhiteSpace(c.Texto)) return null;
        var t = c.Texto.Trim().Replace("$", "").Replace("USD", "", StringComparison.OrdinalIgnoreCase).Trim();
        if (decimal.TryParse(t, NumberStyles.Number, Ar, out var ar)) return ar;
        if (decimal.TryParse(t, NumberStyles.Number, CultureInfo.InvariantCulture, out var inv)) return inv;
        textoInvalido = true;
        return null;
    }

    public static DateOnly? Fecha(Celda? c, out bool imposible)
    {
        imposible = false;
        if (c is null || c.Vacia) return null;
        DateOnly? f = c.Fecha;
        if (f is null && c.Numero is { } serial && serial is > 0 and < 2_958_466)
            f = DateOnly.FromDateTime(DateTime.FromOADate((double)serial));
        if (f is null && !string.IsNullOrWhiteSpace(c.Texto))
        {
            string[] formatos = ["d/M/yyyy", "dd/MM/yyyy", "d/M/yy", "yyyy-MM-dd", "d-M-yyyy"];
            if (DateOnly.TryParseExact(c.Texto.Trim(), formatos, CultureInfo.InvariantCulture, DateTimeStyles.None, out var p)) f = p;
            else { imposible = true; return null; }
        }
        if (c.Error) { imposible = true; return null; }
        if (f is { Year: < 2000 or > 2100 }) { imposible = true; return null; }
        return f;
    }

    private static string? Texto(Celda? c) => c switch
    {
        null => null,
        { Texto: { } t } when !string.IsNullOrWhiteSpace(t) => t.Trim(),
        { Numero: { } n } => n.ToString(CultureInfo.InvariantCulture),
        { Fecha: { } f } => f.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
        _ => null
    };

    private static string? Unir(string separador, params string?[] partes)
    {
        var p = partes.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        return p.Count == 0 ? null : string.Join(separador, p);
    }

    public static FilaInterpretada Interpretar(HojaSpec spec, FilaCruda f, List<DefectoPlanilla> defectos)
    {
        Celda? G(RolColumna r) => f.Celdas.GetValueOrDefault(r);
        void Defecto(RolColumna? rol, string tipo, string mensaje) =>
            defectos.Add(new DefectoPlanilla(spec.Nombre, f.Numero, rol is { } r ? G(r)?.Columna : null, tipo, mensaje));
        decimal Importe(RolColumna rol)
        {
            var v = Numero(G(rol), out var invalido);
            if (invalido) Defecto(rol, ImporteInvalido, $"La columna {G(rol)?.Columna} tiene texto donde va un importe.");
            return v ?? 0;
        }

        // Importes y totales (valores ya calculados por Excel).
        var usd = Importe(RolColumna.ImporteUsd);
        var arsDir = Importe(RolColumna.ImporteArsDirecto);
        var celdaCalc = G(RolColumna.ImporteArsCalculado);
        var arsCalc = Numero(celdaCalc, out _) ?? 0;
        var tcLeido = Numero(G(RolColumna.Cotizacion), out _);
        decimal? tc = tcLeido is > 0 ? tcLeido : null;
        var celdaTotalArs = G(RolColumna.TotalArs);
        var celdaTotalUsd = G(RolColumna.TotalUsd);
        var totalArs = celdaTotalArs?.Numero ?? 0;
        var totalUsd = celdaTotalUsd?.Numero ?? 0;

        // Fecha: la de la columna principal; si está vacía, la alternativa (Deudores: vencimiento).
        var fecha = Fecha(G(RolColumna.Fecha), out var imposible);
        if (fecha is null && !imposible) fecha = Fecha(G(RolColumna.FechaAlternativa), out imposible);

        var estadoTexto = Texto(G(RolColumna.Estado));
        var estado = PlanillaHojas.Estado(estadoTexto);
        var vacia = fecha is null && !imposible && usd == 0 && arsDir == 0 && arsCalc == 0 && totalArs == 0 && totalUsd == 0;

        // Texto de la partida.
        var detalleCol = Texto(G(RolColumna.Detalle));
        var cliente = Texto(G(RolColumna.Cliente));
        var pedido = Texto(G(RolColumna.Pedido));
        var cuotaTexto = Texto(G(RolColumna.Cuota));
        var concepto = spec.EsCobro || spec.SoloPendientes ? cliente : Unir(" · ", Texto(G(RolColumna.Concepto)), Texto(G(RolColumna.ConceptoExtra)));
        var detalle = Unir(" · ", pedido is null ? null : $"Pedido {pedido}", detalleCol, cuotaTexto is null ? null : $"Cuota {cuotaTexto}");
        if (concepto is null) { concepto = detalleCol ?? spec.Nombre; if (detalleCol is not null) detalle = Unir(" · ", pedido is null ? null : $"Pedido {pedido}", cuotaTexto is null ? null : $"Cuota {cuotaTexto}"); }
        var nota = Texto(G(RolColumna.Nota));

        if (vacia)
            return new FilaInterpretada(spec.Nombre, f.Numero, spec, null, estado, estadoTexto, concepto, detalle, nota, cliente, null, null,
                null, [], 0, 0, 0, null, null, true);

        if (f.ColumnasSinEncabezado.Count > 0)
            Defecto(null, DatosSinEncabezado, $"Hay datos en {(f.ColumnasSinEncabezado.Count == 1 ? "la columna" : "las columnas")} {string.Join(", ", f.ColumnasSinEncabezado)}, sin encabezado: no se importan.");

        // Montos según la moneda de liquidación.
        var montos = new List<MontoFila>();
        string? omitida = null;
        var (moneda, monedaDesconocida) = PlanillaHojas.Moneda(Texto(G(RolColumna.Moneda)));
        if (usd < 0 || arsDir < 0 || arsCalc < 0)
        {
            omitida = "Importe negativo.";
            Defecto(null, ImporteInvalido, "Hay un importe negativo: la planilla carga egresos e ingresos en positivo.");
        }
        else if (monedaDesconocida)
        {
            omitida = "Moneda de liquidación desconocida.";
            Defecto(RolColumna.Moneda, MonedaDesconocida, $"La moneda de liquidación no es ARS ni USD.");
        }
        else if (moneda is null)
        {
            if (usd == 0 && arsCalc == 0 && arsDir > 0 && spec.ArsDirecto == ArsDirecto.SumaAparte) montos.Add(new(MonedaCaja.ARS, arsDir));
            else
            {
                omitida = "Falta la moneda de liquidación.";
                Defecto(RolColumna.Moneda, MonedaFaltante, "Falta la moneda de liquidación (ARS o USD).");
            }
        }
        else if (moneda == MonedaCaja.USD)
        {
            if (usd > 0) montos.Add(new(MonedaCaja.USD, usd));
            if (arsDir > 0)
            {
                montos.Add(new(MonedaCaja.ARS, arsDir));
                if (spec.ArsDirecto == ArsDirecto.IncluidoEnCalculado)
                    Defecto(RolColumna.ImporteArsDirecto, ArsDirectoNoSuma, "Liquidación en USD con ARS directo: la planilla no suma esos pesos en Total ARS; acá se importan como una partida en pesos.");
            }
        }
        else
        {
            var esperado = usd * (tc ?? 0) + (spec.ArsDirecto == ArsDirecto.IncluidoEnCalculado ? arsDir : 0);
            if (celdaCalc is { Formula: false } && arsCalc != 0)
                Defecto(RolColumna.ImporteArsCalculado, PisadoAMano, $"La columna {celdaCalc.Columna} lleva fórmula y en esta fila tiene un importe cargado a mano.");
            else if (celdaCalc is { Formula: true } && usd > 0 && tc is null && arsCalc == 0)
                Defecto(RolColumna.Cotizacion, TcFaltante, "Liquidación en pesos sin TC: el importe en pesos da cero.");
            else if (celdaCalc is { Formula: true } && tc is not null && Math.Abs(arsCalc - esperado) > 0.01m)
                Defecto(RolColumna.ImporteArsCalculado, CalculoDistinto, $"La columna {celdaCalc.Columna} no da USD × TC{(spec.ArsDirecto == ArsDirecto.IncluidoEnCalculado ? " + ARS directo" : "")}.");
            var ars = arsCalc + (spec.ArsDirecto == ArsDirecto.SumaAparte ? arsDir : 0);
            if (ars > 0) montos.Add(new(MonedaCaja.ARS, PartidaRules.Redondear(ars)));
        }

        // El importe de cada partida es el que la planilla suma en su propio flujo: Total ARS y Total USD, aunque
        // estén tipeados a mano. Lo calculado desde las columnas de entrada (importe de venta, USD × TC) queda como
        // dato informativo. Si falta el total de una moneda que la entrada sí tiene, se usa la entrada (defecto aparte).
        var entrada = montos.ToList();
        if (omitida is null)
        {
            montos.Clear();
            foreach (var (moneda2, celda) in new[] { (MonedaCaja.USD, celdaTotalUsd), (MonedaCaja.ARS, celdaTotalArs) })
            {
                var deEntrada = entrada.Where(m => m.Moneda == moneda2).Sum(m => m.Importe);
                if (celda?.Numero is decimal total && total > 0) montos.Add(new(moneda2, PartidaRules.Redondear(total)));
                else if (deEntrada > 0) montos.Add(new(moneda2, deEntrada));
            }
            // Orden estable: el mismo que antes (USD primero cuando se liquida en dólares, ARS primero si no).
            if (entrada.Count > 0 && entrada[0].Moneda == MonedaCaja.ARS) montos.Reverse();
        }

        // Totales de la planilla: tipeados a mano (informativo si difieren de la entrada) o faltantes.
        foreach (var (celda, rol, moneda2) in new[] { (celdaTotalArs, RolColumna.TotalArs, MonedaCaja.ARS), (celdaTotalUsd, RolColumna.TotalUsd, MonedaCaja.USD) })
        {
            if (celda is not { Formula: false, Numero: not null and not 0 }) continue;
            var deEntrada = entrada.Where(m => m.Moneda == moneda2).Sum(m => m.Importe);
            if (Math.Abs(celda.Numero!.Value - deEntrada) <= 0.01m) continue;
            var (tipo, nombreEntrada) = spec.EsCobro || spec.SoloPendientes ? (TotalDistintoVenta, "venta") : (TotalDistintoImporte, "importe");
            Defecto(rol, tipo, $"{Observacion(spec, estado, nombreEntrada, deEntrada, celda.Numero.Value, moneda2)} (columna {celda.Columna} tipeada a mano; se importa el total).");
        }
        if (entrada.Any(m => m.Moneda == MonedaCaja.ARS) && celdaTotalArs?.Numero is null)
            Defecto(RolColumna.TotalArs, TotalArsFaltante, "La fila tiene pesos y la celda Total ARS está vacía: el flujo de la planilla no los suma.");
        if (entrada.Any(m => m.Moneda == MonedaCaja.USD) && celdaTotalUsd?.Numero is null)
            Defecto(RolColumna.TotalUsd, TotalUsdFaltante, "La fila tiene dólares y la celda Total USD está vacía: el flujo de la planilla no los suma.");

        // Fecha y estado: sin ellos la fila no se importa (sus importes igual entran al control de totales).
        if (omitida is null && montos.Count == 0)
        {
            omitida = "La fila no tiene importe.";
            Defecto(null, ImporteFaltante, "La fila tiene datos pero ningún importe.");
        }
        if (imposible)
        {
            omitida ??= "Fecha imposible.";
            Defecto(RolColumna.Fecha, FechaImposible, "La fecha no se puede leer o está fuera de rango.");
        }
        else if (fecha is null)
        {
            omitida ??= "Falta la fecha.";
            Defecto(RolColumna.Fecha, FechaFaltante, "La fila tiene importe pero no tiene fecha.");
        }
        if (estado is null)
        {
            omitida ??= "Falta el estado.";
            Defecto(RolColumna.Estado, EstadoVacio, "La columna Estado está vacía.");
        }
        else if (estado == EstadoFila.Desconocido || estado == EstadoFila.Cerrada && !spec.SoloPendientes)
        {
            omitida ??= $"Estado desconocido: \"{estadoTexto}\".";
            Defecto(RolColumna.Estado, EstadoRaro, $"Estado \"{estadoTexto}\": no es Pendiente, Vencida, Cobrado, Pagado, Liquidado ni Anulado.");
        }

        var original = Numero(G(RolColumna.ImporteVentaOriginal), out _);
        var pagado = Numero(G(RolColumna.ImportePagado), out _);
        // F-21: comisión como la planilla (Comision = Importe de Venta USD − Importe Pagado). Solo en las filas que la tienen
        // se guardan el importe de venta y la comisión en la partida.
        var comision = PartidaRules.CalcularComision(original, pagado) is { } c && c != 0 ? c : (decimal?)null;
        var importeVenta = comision is null ? null : original is { } o ? PartidaRules.Redondear(o) : (decimal?)null;

        return new FilaInterpretada(spec.Nombre, f.Numero, spec, fecha, estado, estadoTexto, concepto, detalle, nota, cliente,
            PlanillaHojas.CodigoVenta(nota, detalleCol), PlanillaHojas.NumeroCuota(cuotaTexto),
            tc, montos, totalArs, totalUsd, usd, comision, omitida, false, entrada, importeVenta);
    }
}
