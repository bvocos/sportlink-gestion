using Api.Features.Contabilidad.Importador;
using ClosedXML.Excel;

namespace Api.Tests;

/// <summary>Valor cargado a mano en una columna que en la planilla real lleva fórmula.</summary>
internal sealed record Manual(object? Valor);

/// <summary>
/// Planilla "Flujo de Fondos" sintética con la misma forma que la real: título en la fila 1, encabezados en la 3,
/// datos desde la 4 y las columnas calculadas con fórmula (más algunas filas vacías con fórmula al final).
/// Los valores calculados se guardan en el archivo (como hace Excel), que es lo único que lee el importador.
/// </summary>
internal sealed class PlanillaSintetica
{
    private readonly Dictionary<string, List<Dictionary<RolColumna, object?>>> filas = new();
    private readonly List<(string Hoja, Action<IXLWorksheet> Ajuste)> ajustes = [];
    private readonly Dictionary<string, List<(string Encabezado, RolColumna Rol)>> columnasPropias = new();
    public bool ConFlujo { get; init; } = true;
    public bool ConTodasLasHojas { get; init; } = true;

    public PlanillaSintetica Fila(string hoja, params (RolColumna Rol, object? Valor)[] valores)
    {
        if (!filas.TryGetValue(hoja, out var lista)) filas[hoja] = lista = [];
        lista.Add(valores.ToDictionary(x => x.Rol, x => x.Valor));
        return this;
    }

    /// <summary>Fila típica de egreso o ingreso: fecha, concepto, moneda, importe USD (o ARS a mano) y estado.</summary>
    public PlanillaSintetica Movimiento(string hoja, DateOnly fecha, string concepto, string moneda, decimal? usd = null, decimal? tc = null,
        decimal? arsManual = null, string estado = "Pendiente", string? nota = null, decimal? arsDirecto = null, string? detalle = null)
    {
        var v = new List<(RolColumna, object?)> { (RolColumna.Fecha, fecha), (RolColumna.Concepto, concepto), (RolColumna.Moneda, moneda), (RolColumna.Estado, estado) };
        if (usd is not null) v.Add((RolColumna.ImporteUsd, usd));
        if (tc is not null) v.Add((RolColumna.Cotizacion, tc));
        if (arsManual is not null) v.Add((RolColumna.ImporteArsCalculado, new Manual(arsManual)));
        if (nota is not null) v.Add((RolColumna.Nota, nota));
        if (arsDirecto is not null) v.Add((RolColumna.ImporteArsDirecto, arsDirecto));
        if (detalle is not null) v.Add((RolColumna.Detalle, detalle));
        var spec = PlanillaHojas.Buscar(hoja)!;
        if (spec.EsCobro || spec.SoloPendientes) v[1] = (RolColumna.Cliente, concepto);
        return Fila(hoja, [.. v]);
    }

    public PlanillaSintetica Ajustar(string hoja, Action<IXLWorksheet> ajuste) { ajustes.Add((hoja, ajuste)); return this; }

    /// <summary>Reemplaza los encabezados de una hoja (para probar encabezados cambiados o columnas de más).</summary>
    public PlanillaSintetica Encabezados(string hoja, List<(string Encabezado, RolColumna Rol)> columnas) { columnasPropias[hoja] = columnas; return this; }

    public byte[] Bytes()
    {
        using var wb = new XLWorkbook();
        if (ConTodasLasHojas) wb.AddWorksheet("Negocio").Cell("A2").Value = "Notas del negocio";
        foreach (var spec in PlanillaHojas.Importables)
        {
            if (!ConTodasLasHojas && !filas.ContainsKey(spec.Nombre)) continue;
            var ws = wb.AddWorksheet(spec.Nombre);
            ws.Cell("A1").Value = spec.Nombre.ToUpperInvariant();
            var columnas = columnasPropias.GetValueOrDefault(spec.Nombre) ?? spec.Columnas.Select(c => (c.Encabezado, c.Rol)).ToList();
            string Letra(RolColumna rol) => XLHelper.GetColumnLetterFromNumber(columnas.FindIndex(c => c.Rol == rol) + 1);
            bool Tiene(RolColumna rol) => columnas.Any(c => c.Rol == rol);
            for (var i = 0; i < columnas.Count; i++) ws.Cell(3, i + 1).Value = columnas[i].Encabezado;
            var datos = filas.GetValueOrDefault(spec.Nombre) ?? [];
            for (var r = 0; r < datos.Count + 3; r++)
            {
                var fila = r + 4;
                var valores = r < datos.Count ? datos[r] : new Dictionary<RolColumna, object?>();
                for (var c = 0; c < columnas.Count; c++)
                {
                    var rol = columnas[c].Rol;
                    var cell = ws.Cell(fila, c + 1);
                    if (valores.TryGetValue(rol, out var valor)) { Escribir(cell, valor is Manual m ? m.Valor : valor); continue; }
                    string Ref(RolColumna x) => Tiene(x) ? $"{Letra(x)}{fila}" : "0";
                    var mon = Ref(RolColumna.Moneda);
                    switch (rol)
                    {
                        case RolColumna.ImporteArsCalculado:
                            cell.FormulaA1 = spec.ArsDirecto == ArsDirecto.IncluidoEnCalculado
                                ? $"{Ref(RolColumna.ImporteUsd)}*{Ref(RolColumna.Cotizacion)}+{Ref(RolColumna.ImporteArsDirecto)}"
                                : $"{Ref(RolColumna.ImporteUsd)}*{Ref(RolColumna.Cotizacion)}";
                            break;
                        case RolColumna.TotalArs:
                            cell.FormulaA1 = $"IF({mon}=\"USD\",0,IF({mon}=\"ARS\",{Ref(RolColumna.ImporteArsCalculado)},0))"
                                + (spec.ArsDirecto == ArsDirecto.SumaAparte ? $"+{Ref(RolColumna.ImporteArsDirecto)}" : "");
                            break;
                        case RolColumna.TotalUsd:
                            cell.FormulaA1 = $"IF({mon}=\"ARS\",\" \",IF({mon}=\"USD\",{Ref(RolColumna.ImporteUsd)},0))";
                            break;
                    }
                }
            }
        }
        if (ConFlujo)
        {
            var ws = wb.AddWorksheet(PlanillaHojas.HojaFlujo);
            ws.Cell("A1").Value = "FLUJO DE FONDOS DIARIO";
            ws.Cell("B2").Value = new DateTime(2026, 12, 1);
            ws.Cell("A4").Value = "Día"; ws.Cell("B4").Value = "Fecha"; ws.Cell("C4").Value = "Financiamiento"; ws.Cell("D4").Value = "Neto";
            for (var r = 6; r <= 10; r++)
            {
                ws.Cell(r, 2).FormulaA1 = r == 6 ? "$B$2" : $"B{r - 1}+1";
                ws.Cell(r, 3).FormulaA1 = $"Financiamiento!I{r}*0";
                ws.Cell(r, 4).FormulaA1 = $"C{r}*1";
            }
        }
        if (ConTodasLasHojas) wb.AddWorksheet("Feriados").Cell("A1").Value = "DIA / MES";
        foreach (var (hoja, ajuste) in ajustes) ajuste(wb.Worksheet(hoja));
        using var ms = new MemoryStream();
        // Como Excel: el archivo guarda el valor calculado de cada fórmula (el importador lee solo eso).
        wb.SaveAs(ms, new SaveOptions { EvaluateFormulasBeforeSaving = true });
        return ms.ToArray();
    }

    private static void Escribir(IXLCell cell, object? valor)
    {
        switch (valor)
        {
            case null: cell.Clear(); break;
            case DateOnly d: cell.Value = d.ToDateTime(TimeOnly.MinValue); break;
            case decimal n: cell.Value = (double)n; break;
            case int n: cell.Value = n; break;
            case string s: cell.Value = s; break;
            default: cell.Value = valor.ToString(); break;
        }
    }
}
