using System.Text.Json;
using Api.Shared.Database;

namespace Api.Shared.Common;

/// <summary>
/// Reglas de color (variante) y de control de stock compartidas por el ingreso de stock y la recepción de pedidos.
/// </summary>
internal static class StockColorRules
{
    internal static string[] Colors(TipoCesped product) => JsonSerializer.Deserialize<string[]>(product.ColoresJson) ?? [];

    /// <summary>
    /// Color del balde de stock. Con importaciones solo aplica a productos importados con código;
    /// sin importaciones, a cualquier producto con colores. Devuelve el valor tal como está configurado.
    /// </summary>
    internal static (string? Color, string? Error) NormalizeBucketColor(TipoCesped product, Guid? importacionId, string? requested,
        bool usaImportaciones = true)
    {
        if (usaImportaciones && (!product.EsImportado || !importacionId.HasValue)) return (null, null);
        var colors = Colors(product);
        if (colors.Length == 0) return (null, null);
        var color = colors.FirstOrDefault(x => string.Equals(x, requested?.Trim(), StringComparison.OrdinalIgnoreCase));
        return color is null ? (null, $"Seleccioná un color configurado para {product.Nombre}.") : (color, null);
    }

    /// <summary>
    /// Variante de un producto en una sucursal sin importaciones, en modo estricto: color obligatorio si el producto
    /// tiene colores y prohibido si no los tiene.
    /// </summary>
    internal static (string? Color, string? Error) NormalizeVariantColor(TipoCesped product, string? requested)
    {
        if (Colors(product).Length == 0)
            return string.IsNullOrWhiteSpace(requested) ? (null, null) : (null, $"{product.Nombre} no tiene colores configurados.");
        return NormalizeBucketColor(product, null, requested, usaImportaciones: false);
    }

    internal static async Task<IResult?> RejectIfNoStockControl(AppDbContext db, Guid depositoId, CancellationToken ct) =>
        await SucursalConfigService.ControlaStock(db, depositoId, ct)
            ? null
            : Results.Conflict(new { message = SucursalConfigService.DepositoSinControlDeStock });
}
