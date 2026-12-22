using System.IO.Compression;
using ClosedXML.Excel;

namespace Api.Features.Contabilidad.Importador;

/// <summary>
/// Lee el .xlsx con ClosedXML (MIT). Toma siempre el valor ya calculado por Excel (CachedValue), nunca recalcula
/// ni interpreta fórmulas: solo registra si la celda tiene fórmula, para detectar importes cargados a mano.
/// </summary>
public static class PlanillaLector
{
    public const long MaxBytes = 10 * 1024 * 1024;
    /// <summary>Tope de lo descomprimido (un .xlsx es un zip): evita archivos que explotan al abrirse.</summary>
    public const long MaxDescomprimido = 150 * 1024 * 1024;
    public const int MaxFilas = 5_000;
    public const int MaxColumnas = 60;

    /// <summary>Por qué el archivo no se acepta, o null si es un .xlsx razonable.</summary>
    public static string? ValidarArchivo(string? nombre, byte[] contenido)
    {
        if (string.IsNullOrWhiteSpace(nombre) || !nombre.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
            return "El archivo tiene que ser una planilla .xlsx.";
        if (contenido.Length == 0) return "El archivo está vacío.";
        if (contenido.Length > MaxBytes) return $"El archivo no puede superar {MaxBytes / 1024 / 1024} MB.";
        if (contenido.Length < 4 || contenido[0] != 'P' || contenido[1] != 'K' || contenido[2] != 3 || contenido[3] != 4)
            return "El archivo no es un .xlsx válido.";
        try
        {
            using var zip = new ZipArchive(new MemoryStream(contenido), ZipArchiveMode.Read);
            if (zip.GetEntry("xl/workbook.xml") is null) return "El archivo no es un .xlsx válido.";
            if (zip.Entries.Sum(e => e.Length) > MaxDescomprimido) return "El archivo es demasiado grande una vez descomprimido.";
        }
        catch (InvalidDataException) { return "El archivo no es un .xlsx válido."; }
        return null;
    }

    public static LecturaPlanilla Leer(byte[] contenido)
    {
        using var wb = new XLWorkbook(new MemoryStream(contenido));
        var hojas = new List<HojaLeida>();
        var defectos = new List<DefectoPlanilla>();
        foreach (var ws in wb.Worksheets)
        {
            var nombre = ws.Name;
            var spec = PlanillaHojas.Buscar(nombre);
            if (spec is not null) { hojas.Add(LeerHoja(ws, spec)); continue; }
            string motivo;
            if (PlanillaHojas.Normalizar(nombre) == PlanillaHojas.Normalizar(PlanillaHojas.HojaFlujo))
            {
                defectos.AddRange(RevisarFlujo(ws));
                motivo = "Es el cálculo del flujo: no se importa (se revisan sus fórmulas).";
            }
            else if (PlanillaHojas.NoImportadas.Any(x => PlanillaHojas.Normalizar(x) == PlanillaHojas.Normalizar(nombre)))
                motivo = "Fuera de alcance: no se importa.";
            else motivo = "Hoja desconocida: no se importa.";
            hojas.Add(new HojaLeida(nombre, null, null, new Dictionary<RolColumna, string>(), [motivo], [], 0, 0, []));
        }
        foreach (var spec in PlanillaHojas.Importables.Where(s => !hojas.Any(h => h.Spec == s)))
            hojas.Add(new HojaLeida(spec.Nombre, spec, null, new Dictionary<RolColumna, string>(), ["La hoja no está en el archivo."], [], 0, 0, []));
        return new LecturaPlanilla(hojas, defectos);
    }

    internal static Celda ACelda(IXLCell cell)
    {
        var letra = cell.Address.ColumnLetter;
        var formula = cell.HasFormula;
        var v = formula ? cell.CachedValue : cell.Value;
        if (v.IsBlank) return new Celda(letra, null, null, null, formula);
        if (v.IsNumber) return new Celda(letra, ADecimal(v.GetNumber()), null, null, formula);
        if (v.IsDateTime) return new Celda(letra, null, DateOnly.FromDateTime(v.GetDateTime()), null, formula);
        if (v.IsText) { var t = v.GetText(); return new Celda(letra, null, null, string.IsNullOrWhiteSpace(t) ? null : t.Trim(), formula); }
        if (v.IsBoolean) return new Celda(letra, null, null, v.GetBoolean() ? "VERDADERO" : "FALSO", formula);
        if (v.IsTimeSpan) return new Celda(letra, ADecimal(v.GetTimeSpan().TotalDays), null, null, formula);
        return new Celda(letra, null, null, null, formula, Error: true);
    }

    private static decimal? ADecimal(double d) =>
        double.IsFinite(d) && Math.Abs(d) < 1e15 ? Math.Round((decimal)d, 6) : null;

    private static HojaLeida LeerHoja(IXLWorksheet ws, HojaSpec spec)
    {
        var usado = ws.RangeUsed();
        if (usado is null)
            return new HojaLeida(ws.Name, spec, null, new Dictionary<RolColumna, string>(), ["La hoja está vacía."], [], 0, 0, []);
        var ultimaFila = Math.Min(usado.LastRow().RowNumber(), MaxFilas);
        var ultimaCol = Math.Min(usado.LastColumn().ColumnNumber(), MaxColumnas);

        // Fila de encabezados: la que más columnas esperadas reconoce entre las primeras filas.
        (int Fila, Dictionary<RolColumna, string> Letras, List<string> Problemas, int Coincidencias, List<(string Letra, string Texto)> Textos)? mejor = null;
        for (var r = 1; r <= Math.Min(PlanillaHojas.FilasBuscarEncabezado, ultimaFila); r++)
        {
            var textos = Enumerable.Range(1, ultimaCol).Select(c => ws.Cell(r, c)).Where(c => !c.HasFormula && c.Value.IsText)
                .Select(c => (c.Address.ColumnLetter, c.Value.GetText())).ToList();
            var (letras, problemas, coincidencias) = PlanillaInterpretacion.AsignarColumnas(spec, textos);
            if (mejor is null || coincidencias > mejor.Value.Coincidencias) mejor = (r, letras, problemas, coincidencias, textos);
        }
        if (mejor is null || mejor.Value.Coincidencias < 3)
            return new HojaLeida(ws.Name, spec, null, new Dictionary<RolColumna, string>(),
                ["No se encontró la fila de encabezados (se buscó en las primeras 10 filas)."], [], 0, 0, []);
        var (filaEnc, letrasRol, problemasEnc, _, textosEnc) = mejor.Value;
        var conEncabezado = textosEnc.Where(x => PlanillaHojas.Normalizar(x.Texto).Length > 0).Select(x => x.Letra).ToHashSet();

        var defectos = new List<DefectoPlanilla>();
        for (var r = 2; r < filaEnc; r++)
            if (Enumerable.Range(1, ultimaCol).Select(c => ws.Cell(r, c)).Any(c => !c.HasFormula && (c.Value.IsNumber || c.Value.IsDateTime)))
                defectos.Add(new DefectoPlanilla(ws.Name, r, null, PlanillaInterpretacion.DatosSobreEncabezado,
                    $"La fila {r} tiene importes o fechas arriba del encabezado (fila {filaEnc}): no se importa."));

        var filas = new List<FilaCruda>();
        decimal totalArs = 0, totalUsd = 0;
        for (var r = filaEnc + 1; r <= ultimaFila; r++)
        {
            var celdas = letrasRol.ToDictionary(x => x.Key, x => ACelda(ws.Cell($"{x.Value}{r}")));
            totalArs += celdas.GetValueOrDefault(RolColumna.TotalArs)?.Numero ?? 0;
            totalUsd += celdas.GetValueOrDefault(RolColumna.TotalUsd)?.Numero ?? 0;
            var sinEncabezado = Enumerable.Range(1, ultimaCol).Select(c => ws.Cell(r, c))
                .Where(c => !conEncabezado.Contains(c.Address.ColumnLetter) && !c.HasFormula && !ACelda(c).Vacia)
                .Select(c => c.Address.ColumnLetter).ToList();
            filas.Add(new FilaCruda(r, celdas, sinEncabezado));
        }
        if (usado.LastRow().RowNumber() > MaxFilas)
            defectos.Add(new DefectoPlanilla(ws.Name, MaxFilas, null, PlanillaInterpretacion.Encabezado, $"Se leyeron solo las primeras {MaxFilas} filas."));
        return new HojaLeida(ws.Name, spec, filaEnc, letrasRol, problemasEnc, filas,
            PartidaRules.Redondear(totalArs), PartidaRules.Redondear(totalUsd), defectos);
    }

    /// <summary>Hoja "Flujo diario": cada fila con fecha tiene que tener fórmula en todas sus columnas calculadas.</summary>
    private static IEnumerable<DefectoPlanilla> RevisarFlujo(IXLWorksheet ws)
    {
        var usado = ws.RangeUsed();
        if (usado is null) yield break;
        var ultimaFila = Math.Min(usado.LastRow().RowNumber(), MaxFilas);
        var ultimaCol = Math.Min(usado.LastColumn().ColumnNumber(), MaxColumnas);
        // Encabezado: la fila que dice "Fecha" en alguna columna; los datos empiezan cuando aparece una fecha.
        int? filaEnc = null, colFecha = null;
        for (var r = 1; r <= Math.Min(PlanillaHojas.FilasBuscarEncabezado, ultimaFila) && filaEnc is null; r++)
            for (var c = 1; c <= ultimaCol; c++)
                if (ws.Cell(r, c).Value.IsText && PlanillaHojas.Normalizar(ws.Cell(r, c).Value.GetText()) == "fecha") { filaEnc = r; colFecha = c; break; }
        if (filaEnc is null || colFecha is null) yield break;
        var columnas = Enumerable.Range(colFecha.Value + 1, Math.Max(0, ultimaCol - colFecha.Value))
            .Where(c => Enumerable.Range(filaEnc.Value - 1, 3).Any(r => r >= 1 && ws.Cell(r, c).Value.IsText)).ToList();
        for (var r = filaEnc.Value + 1; r <= ultimaFila; r++)
        {
            if (PlanillaInterpretacion.Fecha(ACelda(ws.Cell(r, colFecha.Value)), out _) is null) continue;
            foreach (var c in columnas)
            {
                var cell = ws.Cell(r, c);
                if (!cell.HasFormula)
                    yield return new DefectoPlanilla(ws.Name, r, cell.Address.ColumnLetter, PlanillaInterpretacion.FlujoSinFormula,
                        $"La celda {cell.Address.ColumnLetter}{r} del flujo no tiene fórmula{(ACelda(cell).Vacia ? " (está vacía)" : " (tiene un valor cargado a mano)")}.");
            }
        }
    }
}
