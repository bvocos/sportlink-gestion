using System.Globalization;

namespace Api.Shared.Common;

/// <summary>
/// Números con formato argentino (1.234,56) en los mensajes, sin depender del idioma del servidor
/// (en Linux/Railway la cultura por defecto es la invariante y mostraría 1,234.56).
/// </summary>
public static class FormatoArgentina
{
    public static readonly CultureInfo Cultura = CultureInfo.GetCultureInfo("es-AR");

    /// <summary>Arma el texto interpolado con la cultura argentina: Texto($"… {monto:N2}").</summary>
    public static string Texto(FormattableString texto) => texto.ToString(Cultura);
}
