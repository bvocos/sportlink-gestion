using Api.Shared.Common;
using Api.Shared.Database;

namespace Api.Tests;

/// <summary>Equivalente USD de una caja en pesos a costo promedio (sin residuos de cotización).</summary>
public sealed class CostoPromedioCajaTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private static int _orden;

    private static MovimientoCostoPromedio Mov(TipoMovimiento tipo, decimal pesos, decimal cotizacion, int minuto)
    {
        var fecha = T0.AddMinutes(minuto);
        return new(Guid.NewGuid(), tipo, fecha, fecha.AddTicks(Interlocked.Increment(ref _orden)), pesos,
            MonedaCajaService.MontoUsd(pesos, MonedaCaja.ARS, cotizacion));
    }
    private static MovimientoCostoPromedio Ingreso(decimal pesos, decimal cotizacion, int minuto) => Mov(TipoMovimiento.Ingreso, pesos, cotizacion, minuto);
    private static MovimientoCostoPromedio Retiro(decimal pesos, decimal cotizacion, int minuto) => Mov(TipoMovimiento.Retiro, pesos, cotizacion, minuto);

    [Fact]
    public void SinMovimientos_EsCero() => Assert.Equal(0m, CuentasCajaService.CostoPromedioUsd([]));

    [Fact]
    public void EntraAUnaCotizacionYSaleTodoAOtra_QuedaEnCero()
    {
        // Hoy (suma de Monto) daría 1.000 − 833,33 = 166,67 de residuo.
        var movs = new[] { Ingreso(1_000_000m, 1000m, 0), Retiro(1_000_000m, 1200m, 1) };
        Assert.Equal(0m, CuentasCajaService.CostoPromedioUsd(movs));
    }

    [Fact]
    public void RetiroParcial_SacaUsdEnProporcionALosPesos()
    {
        // Queda la mitad de los pesos → la mitad de los USD (500, no 1.000 − 416,67 = 583,33).
        var movs = new[] { Ingreso(1_000_000m, 1000m, 0), Retiro(500_000m, 1200m, 1) };
        Assert.Equal(500m, CuentasCajaService.CostoPromedioUsd(movs));
    }

    [Fact]
    public void VariosIngresosACotizacionesDistintas_PromedioPonderado()
    {
        // 1.000.000 a 1.000 (USD 1.000) + 1.500.000 a 1.500 (USD 1.000) = 2.500.000 por USD 2.000 (promedio 1.250).
        // Retiro de 1.000.000 a 2.000 → salen USD 800 (no 500); quedan 1.500.000 por USD 1.200.
        var movs = new[] { Ingreso(1_000_000m, 1000m, 0), Ingreso(1_500_000m, 1500m, 1), Retiro(1_000_000m, 2000m, 2) };
        Assert.Equal(1200m, CuentasCajaService.CostoPromedioUsd(movs));
    }

    [Fact]
    public void OrdenaPorFechaAunqueLleguenDesordenados()
    {
        var movs = new[] { Retiro(500_000m, 1200m, 5), Ingreso(1_000_000m, 1000m, 0), Ingreso(1_000_000m, 2000m, 10) };
        // Ingreso 1.000.000 (USD 1.000), retiro de la mitad (USD 500), ingreso 1.000.000 (USD 500) → USD 1.000.
        Assert.Equal(1000m, CuentasCajaService.CostoPromedioUsd(movs));
    }

    [Fact]
    public void CasoProduccion_CajaEnPesosEnCero_NoDejaResiduo()
    {
        // Entra a 1.645 y sale a 1.726 (como el "pago de importación"): la caja en pesos queda en 0 y su equivalente también.
        var movs = new[] { Ingreso(8_670_017m, 1645m, 0), Retiro(8_670_017m, 1726m, 1) };
        Assert.Equal(0m, CuentasCajaService.CostoPromedioUsd(movs));
    }

    [Fact]
    public void RetiroSinPesos_UsaSuMonto()
    {
        var movs = new[] { Retiro(100_000m, 1000m, 0), Ingreso(300_000m, 1000m, 1) };
        // El retiro sin pesos deja la caja negativa: el equivalente se pone en 0 y el ingreso posterior suma su USD.
        Assert.Equal(300m, CuentasCajaService.CostoPromedioUsd(movs));
    }
}
