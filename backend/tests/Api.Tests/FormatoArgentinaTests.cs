using System.Globalization;
using Api.Features.Caja;
using Api.Shared.Common;
using Api.Shared.Database;

namespace Api.Tests;

/// <summary>Los montos en mensajes salen con formato argentino aunque el servidor use otra cultura (Linux en Railway).</summary>
public sealed class FormatoArgentinaTests
{
    [Fact]
    public void MensajesDeSaldo_UsanFormatoArgentino_ConCulturaInvariante()
    {
        var anterior = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            Assert.Equal("El retiro supera el saldo disponible en Caja chica (1.234,50).", CajaEndpoints.RetiroSuperaSaldo("Caja chica", 1234.5m));
            Assert.Equal("El retiro supera los pesos disponibles en caja (0,00).",
                CajaEndpoints.ValidateWithdrawal(TipoMovimiento.Retiro, 10m, 0m, MonedaCaja.ARS));
            decimal monto = 98765.4m;
            Assert.Equal("USD 98.765,40", FormatoArgentina.Texto($"USD {monto:N2}"));
        }
        finally { CultureInfo.CurrentCulture = anterior; }
    }
}
