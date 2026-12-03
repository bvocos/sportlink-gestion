using System.Text.Json;
using Api.Features.Ventas;
using Api.Shared.Database;

namespace Api.Tests;

/// <summary>Reglas puras de depósitos sin control de stock y del código de importación obligatorio.</summary>
public sealed class DepositoSinControlStockRulesTests
{
    private static readonly Guid Importado = Guid.NewGuid();
    private static readonly Guid Nacional = Guid.NewGuid();
    private static readonly Guid PorLotes = Guid.NewGuid();
    private static readonly Dictionary<Guid, VentaService.ProductoImportacion> Productos = new()
    {
        [Importado] = new("Importado", true, false),
        [Nacional] = new("Nacional", false, false),
        [PorLotes] = new("Por lotes", true, true),
    };

    private static VentaLineaCommand L(Guid producto, string? color = null, Guid? importacion = null) =>
        new(producto, color, 1m, 10m, 20m, 20m, null, importacion);

    [Fact]
    public void ValoresPorDefecto_ControlanYMuevenStock()
    {
        Assert.True(new Deposito().ControlaStock);
        Assert.True(new Venta().MueveStock);
    }

    [Fact]
    public void ImportadoSinCodigo_SeRechazaSiempreAlCrear()
    {
        Assert.Equal("Importado", VentaService.MissingImportCode([L(Importado, "Verde")], Productos, null));
        Assert.Null(VentaService.MissingImportCode([L(Importado, "Verde", Guid.NewGuid())], Productos, null));
        Assert.Null(VentaService.MissingImportCode([L(Nacional)], Productos, null));
    }

    [Fact]
    public void ProductoPorLotes_QuedaExceptuado()
    {
        Assert.Null(VentaService.MissingImportCode([L(PorLotes)], Productos, null));
    }

    [Fact]
    public void AlEditar_SeToleraSoloLaMismaLineaSinCodigoDeLaVentaOriginal()
    {
        var original = new[] { L(Importado, "Verde") };
        Assert.Null(VentaService.MissingImportCode([L(Importado, "verde")], Productos, original));
        Assert.Equal("Importado", VentaService.MissingImportCode([L(Importado, "Verde"), L(Importado, "Arena")], Productos, original));
        // Si la original tenía código, quitarlo no se tolera.
        Assert.Equal("Importado", VentaService.MissingImportCode([L(Importado, "Verde")], Productos, [L(Importado, "Verde", Guid.NewGuid())]));
    }

    [Fact]
    public void VentaViejaDeUnSoloProducto_SeLeeComoUnaLinea()
    {
        var venta = new Venta { TipoCespedId = Importado, Color = "Verde", CantidadM2 = 4m, PrecioUnitario = 20m, PrecioTotal = 80m };
        var line = Assert.Single(VentaService.SavedLines(venta));
        Assert.Equal((Importado, "Verde", (Guid?)null), (line.TipoCespedId, line.Color, line.ImportacionId));
        venta.LineasJson = JsonSerializer.Serialize(new[] { L(Nacional), L(Importado, "Arena") });
        Assert.Equal(2, VentaService.SavedLines(venta).Count);
    }

    [Fact]
    public void DepositoFicticio_NoAdmiteCodigoYGuardaLineasSinLote()
    {
        Assert.Throws<KeyNotFoundException>(() => VentaService.ValidateNoImportCodes([L(Importado, "Verde", Guid.NewGuid())]));
        VentaService.ValidateNoImportCodes([L(Importado, "Verde")]);
        var request = new RegistrarVentaCommand(Guid.NewGuid(), new DateOnly(2026, 12, 1), PorLotes, 1m, 20m, 20m, 0m,
            FormaPago.Contado, null, EstadoVenta.Confirmada, null, null, 10m, 0m, 0m, Guid.NewGuid(),
            Lineas: [L(PorLotes) with { LoteStockId = Guid.NewGuid() }]);
        Assert.All(VentaService.WithoutLots(request).Lineas!, x => Assert.Null(x.LoteStockId));
    }
}
