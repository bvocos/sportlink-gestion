namespace Api.Shared.Common;

/// <summary>
/// Celdas de texto seguras para los CSV que se abren con Excel (exportación de partidas, reporte del importador).
/// Excel toma como fórmula una celda que empieza con =, +, -, @ (o tabulador / retorno de carro): se le antepone un
/// apóstrofo para que quede como texto.
/// </summary>
public static class CsvSeguro
{
    public static string Neutralizar(string? valor)
    {
        if (string.IsNullOrEmpty(valor)) return "";
        return valor[0] is '=' or '+' or '-' or '@' or '\t' or '\r' ? "'" + valor : valor;
    }

    /// <summary>Celda de texto entre comillas, neutralizada y con las comillas internas duplicadas. null = celda vacía.</summary>
    public static string Texto(string? valor) => valor is null ? "" : $"\"{Neutralizar(valor).Replace("\"", "\"\"")}\"";
}
