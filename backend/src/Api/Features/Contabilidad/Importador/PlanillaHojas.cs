using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Api.Shared.Database;

namespace Api.Features.Contabilidad.Importador;

/// <summary>Qué representa una columna de una hoja de la planilla. <see cref="Ignorada"/>: se reconoce y no se importa.</summary>
public enum RolColumna
{
    Fecha, FechaAlternativa, Concepto, ConceptoExtra, Detalle, Cliente, Pedido, Cuota,
    ImporteUsd, ImporteArsDirecto, ImporteArsCalculado, Moneda, Cotizacion, TotalArs, TotalUsd,
    Estado, Nota, ImporteVentaOriginal, ImportePagado, Ignorada
}

/// <summary>Cómo arma cada hoja su "Total ARS" con el ARS directo.</summary>
public enum ArsDirecto
{
    /// <summary>La hoja no tiene columna de ARS directo.</summary>
    NoTiene,
    /// <summary>Total ARS = (liquidación ARS ? importe calculado : 0) + ARS directo (Financiamiento, Salidas bancarias).</summary>
    SumaAparte,
    /// <summary>El importe calculado ya incluye el ARS directo (Impuestos: USD × TC + ARS directo).</summary>
    IncluidoEnCalculado
}

public sealed record ColumnaHoja(string Encabezado, RolColumna Rol);

/// <param name="EsCobro">Ventas confirmadas y Deudores: se vinculan a ventas y cuotas.</param>
/// <param name="SoloPendientes">Ventas proyectadas: solo se importan las pendientes.</param>
public sealed record HojaSpec(string Nombre, RubroPartida Rubro, IReadOnlyList<ColumnaHoja> Columnas, ArsDirecto ArsDirecto,
    bool EsCobro = false, bool SoloPendientes = false);

/// <summary>Estado de una fila según la columna Estado de la planilla.</summary>
public enum EstadoFila { Pendiente, Hecho, Anulado, Cerrada, Desconocido }

/// <summary>
/// Mapeo de la planilla "SPORTLINK | Flujo de Fondos" (relevado sobre el archivo real: encabezados en la fila 3,
/// datos desde la 4, columnas calculadas con fórmula hasta la fila ~1000). Las columnas se buscan por el texto del
/// encabezado (sin tildes, mayúsculas ni espacios de más), nunca por letra.
/// </summary>
public static class PlanillaHojas
{
    public const int FilasBuscarEncabezado = 10;
    public const string HojaFlujo = "Flujo diario";

    private static ColumnaHoja C(string encabezado, RolColumna rol) => new(encabezado, rol);

    public static readonly IReadOnlyList<HojaSpec> Importables =
    [
        new("Financiamiento", RubroPartida.Financiamiento,
        [
            C("Detalle", RolColumna.Concepto), C("Condiciones", RolColumna.Detalle), C("Fecha de Otorgamiento", RolColumna.Fecha),
            C("Importe Financiacion ARS", RolColumna.ImporteArsDirecto), C("Importe Financiacion USD", RolColumna.ImporteUsd),
            C("Moneda de Liquidacion Fin USD", RolColumna.Moneda), C("TC", RolColumna.Cotizacion), C("Importe $", RolColumna.ImporteArsCalculado),
            C("Total ARS", RolColumna.TotalArs), C("Total USD", RolColumna.TotalUsd), C("Estado", RolColumna.Estado), C("Nota", RolColumna.Nota)
        ], ArsDirecto.SumaAparte),
        new("Ventas confirmadas", RubroPartida.CobroVenta,
        [
            C("N° pedido", RolColumna.Pedido), C("Clientes", RolColumna.Cliente), C("Fecha de cobro", RolColumna.Fecha), C("Detalle", RolColumna.Detalle),
            C("Deposito", RolColumna.Ignorada), C("Importe de Venta USD", RolColumna.ImporteVentaOriginal), C("Importe Pagado", RolColumna.ImportePagado),
            C("Comision", RolColumna.Ignorada), C("Importe Venta USD", RolColumna.ImporteUsd), C("Moneda de Liquidacion Venta", RolColumna.Moneda),
            C("TC", RolColumna.Cotizacion), C("Importe Venta ARS", RolColumna.ImporteArsCalculado),
            C("Total ARS", RolColumna.TotalArs), C("Total USD", RolColumna.TotalUsd), C("Estado", RolColumna.Estado), C("Nota", RolColumna.Nota)
        ], ArsDirecto.NoTiene, EsCobro: true),
        new("Deudores", RubroPartida.CobroVenta,
        [
            C("Cliente", RolColumna.Cliente), C("Cuota", RolColumna.Cuota), C("Vencimiento", RolColumna.FechaAlternativa), C("Fecha de cobro", RolColumna.Fecha),
            C("Factura (SI/ NO)", RolColumna.Ignorada), C("Moneda de cobro ($ / USD)", RolColumna.Moneda), C("Importe Venta USD", RolColumna.ImporteUsd),
            C("TC", RolColumna.Cotizacion), C("Importe $", RolColumna.ImporteArsCalculado),
            C("Total ARS", RolColumna.TotalArs), C("Total USD", RolColumna.TotalUsd), C("Estado", RolColumna.Estado), C("Nota", RolColumna.Nota)
        ], ArsDirecto.NoTiene, EsCobro: true),
        new("Ventas proyectadas", RubroPartida.VentaProyectada,
        [
            C("N° pedido", RolColumna.Pedido), C("Clientes", RolColumna.Cliente), C("Fecha de cobro", RolColumna.Fecha), C("Detalle", RolColumna.Detalle),
            C("Importe Venta USD", RolColumna.ImporteUsd), C("Moneda de Liquidacion Venta", RolColumna.Moneda), C("TC", RolColumna.Cotizacion),
            C("Importe Venta ARS", RolColumna.ImporteArsCalculado),
            C("Total ARS", RolColumna.TotalArs), C("Total USD", RolColumna.TotalUsd), C("Estado", RolColumna.Estado), C("Nota", RolColumna.Nota)
        ], ArsDirecto.NoTiene, SoloPendientes: true),
        new("Gastos importación", RubroPartida.GastoImportacion,
        [
            C("Concepto", RolColumna.Concepto), C("Fecha de pago", RolColumna.Fecha), C("Detalle", RolColumna.Detalle),
            C("Importe Importación USD", RolColumna.ImporteUsd), C("Moneda de Liquidacion Importación", RolColumna.Moneda), C("TC", RolColumna.Cotizacion),
            C("Importe Importación ARS", RolColumna.ImporteArsCalculado),
            C("Total ARS", RolColumna.TotalArs), C("Total USD", RolColumna.TotalUsd), C("Estado", RolColumna.Estado), C("Nota", RolColumna.Nota)
        ], ArsDirecto.NoTiene),
        new("Salidas bancarias", RubroPartida.SalidaBancaria,
        [
            C("Banco", RolColumna.Concepto), C("Concepto", RolColumna.ConceptoExtra), C("Fecha de pago", RolColumna.Fecha), C("Detalle", RolColumna.Detalle),
            C("Importe ARS", RolColumna.ImporteArsDirecto), C("Importe USD", RolColumna.ImporteUsd), C("Moneda de Liquidacion", RolColumna.Moneda),
            C("TC", RolColumna.Cotizacion), C("Importe Liquidación ARS", RolColumna.ImporteArsCalculado),
            C("Total ARS", RolColumna.TotalArs), C("Total USD", RolColumna.TotalUsd), C("Estado", RolColumna.Estado), C("Nota", RolColumna.Nota)
        ], ArsDirecto.SumaAparte),
        new("Gastos operativos", RubroPartida.GastoOperativo,
        [
            C("Concepto", RolColumna.Concepto), C("Fecha de pago", RolColumna.Fecha), C("Detalle", RolColumna.Detalle),
            C("Importe USD", RolColumna.ImporteUsd), C("Moneda de Liquidacion", RolColumna.Moneda), C("TC", RolColumna.Cotizacion),
            C("Importe ARS", RolColumna.ImporteArsCalculado),
            C("Total ARS", RolColumna.TotalArs), C("Total USD", RolColumna.TotalUsd), C("Estado", RolColumna.Estado), C("Nota", RolColumna.Nota)
        ], ArsDirecto.NoTiene),
        // Dos encabezados "Importe ARS": el primero es el ARS directo (D) y el segundo el calculado (H = USD × TC + D).
        new("Impuestos", RubroPartida.Impuesto,
        [
            C("Concepto", RolColumna.Concepto), C("Fecha de pago", RolColumna.Fecha), C("Detalle", RolColumna.Detalle),
            C("Importe ARS", RolColumna.ImporteArsDirecto), C("Importe USD", RolColumna.ImporteUsd), C("Moneda de Liquidacion", RolColumna.Moneda),
            C("TC", RolColumna.Cotizacion), C("Importe ARS", RolColumna.ImporteArsCalculado),
            C("Total ARS", RolColumna.TotalArs), C("Total USD", RolColumna.TotalUsd), C("Estado", RolColumna.Estado), C("Nota", RolColumna.Nota)
        ], ArsDirecto.IncluidoEnCalculado),
        new("Otros egresos", RubroPartida.OtroEgreso,
        [
            C("Concepto", RolColumna.Concepto), C("Fecha de pago", RolColumna.Fecha), C("Detalle", RolColumna.Detalle),
            C("Importe USD", RolColumna.ImporteUsd), C("Moneda de Liquidacion", RolColumna.Moneda), C("TC", RolColumna.Cotizacion),
            C("Importe ARS", RolColumna.ImporteArsCalculado),
            C("Total ARS", RolColumna.TotalArs), C("Total USD", RolColumna.TotalUsd), C("Estado", RolColumna.Estado), C("Nota", RolColumna.Nota)
        ], ArsDirecto.NoTiene)
    ];

    /// <summary>Hojas que se reconocen y no se importan (fuera de alcance de la Fase 2).</summary>
    public static readonly IReadOnlyList<string> NoImportadas = ["Importacion", "Negocio", "Feriados"];

    public static HojaSpec? Buscar(string hoja) => Importables.FirstOrDefault(x => Normalizar(x.Nombre) == Normalizar(hoja));

    /// <summary>Sin tildes, en minúscula, sin espacios de más. "Moneda de Liquidacion " = "moneda de liquidación".</summary>
    public static string Normalizar(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto)) return "";
        var sinTildes = new StringBuilder();
        foreach (var c in texto.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sinTildes.Append(c);
        return Regex.Replace(sinTildes.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant().Replace('\u00a0', ' '), @"\s+", " ").Trim();
    }

    /// <summary>Palabras de un nombre, sin tildes ni signos (para comparar "PEREZ JUAN" con "Juan Pérez").</summary>
    public static HashSet<string> Palabras(string? texto) =>
        Regex.Split(Normalizar(texto), @"[^a-z0-9ñ]+").Where(x => x.Length > 0).ToHashSet();

    public static EstadoFila? Estado(string? texto) => Normalizar(texto) switch
    {
        "" => null,
        "pendiente" or "vencida" or "vencido" => EstadoFila.Pendiente,
        "cobrado" or "cobrada" or "pagado" or "pagada" or "liquidado" or "liquidada" => EstadoFila.Hecho,
        "anulado" or "anulada" => EstadoFila.Anulado,
        "cerrada" or "cerrado" => EstadoFila.Cerrada,
        _ => EstadoFila.Desconocido
    };

    /// <summary>Moneda de liquidación. null si está vacía; Desconocida si el texto no es una moneda.</summary>
    public static (MonedaCaja? Moneda, bool Desconocida) Moneda(string? texto) => Normalizar(texto) switch
    {
        "" => (null, false),
        "usd" or "u$s" or "us$" or "dolar" or "dolares" => (MonedaCaja.USD, false),
        "ars" or "$" or "pesos" or "peso" => (MonedaCaja.ARS, false),
        _ => (null, true)
    };

    /// <summary>"Venta 5152834D" en la nota: los primeros 8 caracteres hexadecimales del Id de la venta.</summary>
    public static string? CodigoVenta(params string?[] textos)
    {
        foreach (var t in textos)
        {
            if (string.IsNullOrEmpty(t)) continue;
            var m = Regex.Match(t, @"\bventa\s*(?:n[°º]?\s*)?#?\s*([0-9a-f]{8})\b", RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups[1].Value.ToLowerInvariant();
        }
        return null;
    }

    /// <summary>"#3", "3", "Cuota 3" → 3.</summary>
    public static int? NumeroCuota(string? texto)
    {
        var m = Regex.Match(texto ?? "", @"(\d+)");
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : null;
    }
}
