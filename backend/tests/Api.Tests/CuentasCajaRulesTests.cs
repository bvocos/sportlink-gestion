using System.Security.Claims;
using Api.Shared.Common;
using Api.Shared.Database;

namespace Api.Tests;

public sealed class CuentasCajaRulesTests
{
    [Theory]
    // origen, destino, importe, cotización → USD de ambas patas, lo que sale, lo que entra
    [InlineData(MonedaCaja.USD, MonedaCaja.USD, "100", null, "100", "100", "100")]
    [InlineData(MonedaCaja.USD, MonedaCaja.ARS, "50", "1000", "50", "50", "50000")]
    [InlineData(MonedaCaja.ARS, MonedaCaja.USD, "20000", "1000", "20", "20000", "20")]
    [InlineData(MonedaCaja.ARS, MonedaCaja.ARS, "10000", "1000", "10", "10000", "10000")]
    // Redondeo a 2 decimales con el punto medio hacia arriba (1001 / 200 = 5,005).
    [InlineData(MonedaCaja.ARS, MonedaCaja.USD, "1001", "200", "5.01", "1001", "5.01")]
    [InlineData(MonedaCaja.ARS, MonedaCaja.ARS, "1000.5", "200", "5", "1000.5", "1000.5")]
    [InlineData(MonedaCaja.USD, MonedaCaja.ARS, "0.125", "1", "0.13", "0.13", "0.13")]
    public void CalculaLasDosPatasDeUnaTransferencia(MonedaCaja origen, MonedaCaja destino, string importe, string? cotizacion,
        string usd, string sale, string entra)
    {
        static decimal D(string v) => decimal.Parse(v, System.Globalization.CultureInfo.InvariantCulture);
        var r = CuentasCajaService.CalcularTransferencia(origen, destino, D(importe), cotizacion is null ? null : D(cotizacion));
        Assert.Equal(D(usd), r.MontoUsd);
        Assert.Equal(D(sale), r.ImporteOrigen);
        Assert.Equal(D(entra), r.ImporteDestino);
    }

    [Fact]
    public void ConPesosLaCotizacionEsObligatoria()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CuentasCajaService.CalcularTransferencia(MonedaCaja.ARS, MonedaCaja.ARS, 10, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => CuentasCajaService.CalcularTransferencia(MonedaCaja.USD, MonedaCaja.ARS, 10, 0));
    }

    [Fact]
    public void Banco_IngresoConPermiso_RetiroSoloAdministrador()
    {
        var banco = new CuentaCaja { Tipo = TipoCuentaCaja.Banco };
        var efectivo = new CuentaCaja { Tipo = TipoCuentaCaja.Efectivo };
        static ClaimsPrincipal Usuario(string rol, params string[] permisos) => new(new ClaimsIdentity(
            permisos.Select(p => new Claim("permiso", p)).Prepend(new Claim(ClaimTypes.Role, rol)), "test"));
        var sinPermiso = Usuario("Usuario", "caja.ver", "caja.crear");
        var conPermiso = Usuario("Usuario", "caja.ver", "caja.crear", "caja.ingresarBanco");
        var admin = Usuario("Administrador");

        foreach (var tipo in new[] { TipoMovimiento.Ingreso, TipoMovimiento.Retiro })
        {
            // Efectivo: alcanza caja.crear. Administrador: todo.
            Assert.True(CuentasCajaService.PuedeMoverManualmente(sinPermiso, efectivo, tipo));
            Assert.True(CuentasCajaService.PuedeMoverManualmente(conPermiso, efectivo, tipo));
            Assert.True(CuentasCajaService.PuedeMoverManualmente(admin, banco, tipo));
        }
        Assert.Equal(CuentasCajaService.SinPermisoIngresoBanco, CuentasCajaService.MotivoBloqueoManual(sinPermiso, banco, TipoMovimiento.Ingreso));
        Assert.Null(CuentasCajaService.MotivoBloqueoManual(conPermiso, banco, TipoMovimiento.Ingreso));
        Assert.Equal(CuentasCajaService.SoloAdministradorRetiroBanco, CuentasCajaService.MotivoBloqueoManual(sinPermiso, banco, TipoMovimiento.Retiro));
        Assert.Equal(CuentasCajaService.SoloAdministradorRetiroBanco, CuentasCajaService.MotivoBloqueoManual(conPermiso, banco, TipoMovimiento.Retiro));
    }

    [Fact]
    public void MensajesYNombresPredeterminados()
    {
        Assert.Equal("La caja elegida es en pesos.", CuentasCajaService.MonedaContradice(MonedaCaja.ARS));
        Assert.Equal("La caja elegida es en dólares.", CuentasCajaService.MonedaContradice(MonedaCaja.USD));
        Assert.Equal("Efectivo dólares", CuentasCajaService.NombrePredeterminada(MonedaCaja.USD));
        Assert.Equal("Efectivo pesos", CuentasCajaService.NombrePredeterminada(MonedaCaja.ARS));
    }
}
