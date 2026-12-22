using Api.Shared.Common;
using Api.Shared.Database;

namespace Api.Features.Contabilidad;

/// <summary>Resultado de validar un cambio de moneda: la cotización implícita (pesos por dólar) o el error, por campo.</summary>
public sealed record CambioCalculado(decimal? Cotizacion, IReadOnlyDictionary<string, string> Errores)
{
    public bool Valido => Errores.Count == 0;
}

/// <summary>
/// F-22: un cambio de moneda es una sola operación con dos patas (una partida que sale en una moneda y otra que
/// entra en la otra), unidas por GrupoCambioId. Las monedas nunca se convierten en el flujo: cada pata cae en la suya.
/// La cotización implícita y la verificación usan la misma regla que una transferencia de Caja entre monedas
/// distintas (<see cref="CuentasCajaService.CalcularTransferencia"/>).
/// </summary>
public static class CambioMonedaRules
{
    public const string ConceptoPorDefecto = "Cambio de moneda";

    /// <summary>Cotización implícita (ARS por USD), redondeada a 4 decimales como la columna Cotizacion.</summary>
    public static decimal Cotizacion(decimal importeArs, decimal importeUsd) => Math.Round(importeArs / importeUsd, 4, MidpointRounding.AwayFromZero);

    public static CambioCalculado Calcular(MonedaCaja? monedaSale, decimal importeSale, MonedaCaja? monedaEntra, decimal importeEntra)
    {
        var e = new Dictionary<string, string>();
        if (monedaSale is null) e["monedaSale"] = "Elegí la moneda que sale (pesos o dólares).";
        if (monedaEntra is null) e["monedaEntra"] = "Elegí la moneda que entra (pesos o dólares).";
        if (monedaSale is not null && monedaSale == monedaEntra) e["monedaEntra"] = "Las dos monedas tienen que ser distintas: un cambio es de pesos a dólares o de dólares a pesos.";
        if (importeSale <= 0 || decimal.Round(importeSale, 2) != importeSale) e["importeSale"] = "El importe que sale tiene que ser mayor que cero, con hasta 2 decimales.";
        if (importeEntra <= 0 || decimal.Round(importeEntra, 2) != importeEntra) e["importeEntra"] = "El importe que entra tiene que ser mayor que cero, con hasta 2 decimales.";
        if (importeSale > 999_999_999_999m) e["importeSale"] = "El importe es demasiado grande.";
        if (importeEntra > 999_999_999_999m) e["importeEntra"] = "El importe es demasiado grande.";
        if (e.Count > 0) return new CambioCalculado(null, e);

        var (ars, usd) = monedaSale == MonedaCaja.ARS ? (importeSale, importeEntra) : (importeEntra, importeSale);
        var cotizacion = Cotizacion(ars, usd);
        if (cotizacion <= 0) return new CambioCalculado(null, new Dictionary<string, string> { ["importeEntra"] = "La cotización implícita da cero: revisá los importes." });

        // Verificación con la regla de Caja: lo que entraría transfiriendo lo que sale a esa cotización.
        var calculado = CuentasCajaService.CalcularTransferencia(monedaSale!.Value, monedaEntra!.Value, importeSale, cotizacion).ImporteDestino;
        // La cotización tiene 4 decimales: en pesos el redondeo puede mover hasta medio diezmilésimo por dólar.
        var tolerancia = 0.01m + (monedaEntra == MonedaCaja.ARS ? usd * 0.00005m : 0m);
        if (Math.Abs(calculado - importeEntra) > tolerancia)
            return new CambioCalculado(null, new Dictionary<string, string> { ["importeEntra"] = $"Con la cotización {cotizacion.ToString("0.####", FormatoArgentina.Cultura)} el importe que entra daría {calculado.ToString("N2", FormatoArgentina.Cultura)}." });
        return new CambioCalculado(cotizacion, e);
    }

    /// <summary>Por qué dos partidas no se pueden unir como un cambio de moneda, o null si pueden.</summary>
    public static string? ValidarUnion(Partida a, Partida b)
    {
        if (a.Id == b.Id) return "Elegí dos partidas distintas.";
        foreach (var p in new[] { a, b })
        {
            if (p.Estado != EstadoPartida.Pendiente || p.MovimientoCajaId is not null)
                return "Solo se unen partidas pendientes (sin conciliar ni anular).";
            if (p.Rubro == RubroPartida.CambioMoneda || p.GrupoCambioId is not null) return "Alguna de las partidas ya es parte de un cambio de moneda.";
        }
        if (a.Moneda == b.Moneda) return "Las dos partidas tienen que ser de monedas distintas.";
        if (a.Tipo == b.Tipo) return "Una partida tiene que ser un ingreso y la otra un egreso.";
        return null;
    }
}
