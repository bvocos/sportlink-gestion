using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Api.Shared.Common;
using Api.Shared.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Api.Tests.BranchTestHost;

namespace Api.Tests;

/// <summary>
/// Total de Caja con varias cajas (San Francisco): suma de las cajas, con las cajas en pesos a costo promedio,
/// para que una caja en pesos en cero no deje residuos de cotización. Buenos Aires (sin varias cajas) no cambia.
/// </summary>
public sealed class SaldoCajaCostoPromedioIntegrationTests
{
    private static readonly Guid Sf = SeedData.SanFranciscoSucursalId;
    private static readonly Guid Ba = SeedData.BuenosAiresSucursalId;

    [Fact]
    public async Task CajaEnPesosEnCero_TotalEsLaSumaDeLasCajasEnDolares()
    {
        await WithDatabase("SportlinkSaldoCajaCero", async factory =>
        {
            using var admin = await LoginAdmin(factory, Sf);
            var c = await SetupCajas(admin);
            await Mover(admin, "Ingreso", c["Efectivo dólares"], 3400m);
            await Mover(admin, "Ingreso", c["Banco pesos"], 1_000_000m, 1000m);   // USD 1.000
            await Mover(admin, "Retiro", c["Banco pesos"], 1_000_000m, 1200m);    // USD 833,33: hoy quedaría un residuo de 166,67

            var caja = await Get(admin);
            var banco = Cuenta(caja, "Banco pesos");
            Assert.Equal(0m, banco.GetProperty("saldo").GetDecimal());
            Assert.Equal(0m, banco.GetProperty("saldoUsdEquivalente").GetDecimal());
            Assert.Equal(3400m, caja.GetProperty("saldo").GetDecimal());
            AssertTotalEsSumaDeCajas(caja);
        });
    }

    [Fact]
    public async Task RetiroParcialYVariasCotizaciones_UsanCostoPromedio()
    {
        await WithDatabase("SportlinkSaldoCajaParcial", async factory =>
        {
            using var admin = await LoginAdmin(factory, Sf);
            var c = await SetupCajas(admin);
            // Retiro parcial: queda la mitad de los pesos y la mitad de los USD (500, no 583,33).
            await Mover(admin, "Ingreso", c["Efectivo pesos"], 1_000_000m, 1000m);
            await Mover(admin, "Retiro", c["Efectivo pesos"], 500_000m, 1200m);
            // Varios ingresos: 1.000.000 a 1.000 + 1.500.000 a 1.500 = USD 2.000; retiro de 1.000.000 → salen 800, quedan 1.200.
            await Mover(admin, "Ingreso", c["Banco pesos"], 1_000_000m, 1000m);
            await Mover(admin, "Ingreso", c["Banco pesos"], 1_500_000m, 1500m);
            await Mover(admin, "Retiro", c["Banco pesos"], 1_000_000m, 2000m);
            await Mover(admin, "Ingreso", c["Efectivo dólares"], 100m);

            var caja = await Get(admin);
            var efectivo = Cuenta(caja, "Efectivo pesos");
            Assert.Equal((500_000m, 500m), (efectivo.GetProperty("saldo").GetDecimal(), efectivo.GetProperty("saldoUsdEquivalente").GetDecimal()));
            var banco = Cuenta(caja, "Banco pesos");
            Assert.Equal((1_500_000m, 1200m), (banco.GetProperty("saldo").GetDecimal(), banco.GetProperty("saldoUsdEquivalente").GetDecimal()));
            Assert.Equal(1800m, caja.GetProperty("saldo").GetDecimal());
            AssertTotalEsSumaDeCajas(caja);
        });
    }

    [Fact]
    public async Task TransferenciaDolaresAPesosYDeVuelta_SinResiduos()
    {
        await WithDatabase("SportlinkSaldoCajaTransfer", async factory =>
        {
            using var admin = await LoginAdmin(factory, Sf);
            var c = await SetupCajas(admin);
            await Mover(admin, "Ingreso", c["Efectivo dólares"], 3000m);
            await Transferir(admin, c["Efectivo dólares"], c["Banco pesos"], 1000m, 1000m);      // entran 1.000.000 pesos
            await Transferir(admin, c["Banco pesos"], c["Efectivo dólares"], 1_000_000m, 1200m); // vuelven USD 833,33

            var caja = await Get(admin);
            var banco = Cuenta(caja, "Banco pesos");
            Assert.Equal((0m, 0m), (banco.GetProperty("saldo").GetDecimal(), banco.GetProperty("saldoUsdEquivalente").GetDecimal()));
            Assert.Equal(2833.33m, Cuenta(caja, "Efectivo dólares").GetProperty("saldo").GetDecimal());
            Assert.Equal(2833.33m, caja.GetProperty("saldo").GetDecimal());
            AssertTotalEsSumaDeCajas(caja);

            // Una caja inactiva con movimientos sigue sumando al total (el endpoint no deja desactivar con saldo:
            // se marca inactiva directo en la base para cubrir datos viejos).
            await Mover(admin, "Ingreso", c["Caja chica"], 50m);
            await using (var scope = factory.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AppDbContext>().CuentasCaja.IgnoreQueryFilters()
                    .Where(x => x.Id == c["Caja chica"]).ExecuteUpdateAsync(s => s.SetProperty(x => x.Activa, false));
            var conInactiva = await Get(admin);
            Assert.Equal(2883.33m, conInactiva.GetProperty("saldo").GetDecimal());
            AssertTotalEsSumaDeCajas(conInactiva);
        });
    }

    [Fact]
    public async Task SucursalSinVariasCajas_SaldosComoAntes()
    {
        await WithDatabase("SportlinkSaldoCajaBa", async factory =>
        {
            using var admin = await LoginAdmin(factory, Ba);
            await Mover(admin, "Ingreso", null, 3400m, moneda: "USD");
            await Mover(admin, "Ingreso", null, 1_000_000m, 1000m, "ARS");
            await Mover(admin, "Retiro", null, 1_000_000m, 1200m, "ARS");
            await Mover(admin, "Ingreso", null, 200_000m, 1500m, "ARS");

            var caja = await Get(admin);
            // Igual que antes: saldo = suma de Monto firmada de todos los movimientos (sin costo promedio).
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var movs = await db.MovimientosCaja.IgnoreQueryFilters().Where(x => x.SucursalId == Ba).ToListAsync();
            decimal Firmado(MovimientoCaja x, decimal v) => x.Tipo == TipoMovimiento.Ingreso ? v : -v;
            var saldoAnterior = movs.Sum(x => Firmado(x, x.Monto));
            Assert.Equal(3400m + 1000m - 833.33m + 133.33m, saldoAnterior);
            Assert.Equal(saldoAnterior, caja.GetProperty("saldo").GetDecimal());
            Assert.Equal(movs.Where(x => x.MonedaCobro == MonedaCaja.USD).Sum(x => Firmado(x, x.ImporteMonedaCobro)), caja.GetProperty("saldoUsd").GetDecimal());
            Assert.Equal(200_000m, caja.GetProperty("saldoArs").GetDecimal());
            Assert.Equal(3400m, caja.GetProperty("saldoUsd").GetDecimal());
        });
    }

    private static void AssertTotalEsSumaDeCajas(JsonElement caja) => Assert.Equal(
        caja.GetProperty("cuentas").EnumerateArray().Sum(x => x.GetProperty("saldoUsdEquivalente").GetDecimal()),
        caja.GetProperty("saldo").GetDecimal());

    private static JsonElement Cuenta(JsonElement caja, string nombre) =>
        caja.GetProperty("cuentas").EnumerateArray().Single(x => x.GetProperty("nombre").GetString() == nombre);

    private static async Task<JsonElement> Get(HttpClient client) => await client.GetFromJsonAsync<JsonElement>("/api/caja");

    private static async Task Mover(HttpClient client, string tipo, Guid? caja, decimal monto, decimal? cotizacion = null, string? moneda = null)
    {
        var response = await client.PostAsJsonAsync("/api/caja/movimientos", new { tipo, monto, concepto = "Prueba", cuentaCajaId = caja, cotizacion, moneda });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private static async Task Transferir(HttpClient client, Guid origen, Guid destino, decimal importe, decimal? cotizacion)
    {
        var response = await client.PostAsJsonAsync("/api/caja/transferencias", new { origenId = origen, destinoId = destino, importe, cotizacion, observacion = "Prueba" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private static async Task<Dictionary<string, Guid>> SetupCajas(HttpClient admin)
    {
        var sucursal = (await admin.GetFromJsonAsync<JsonElement>("/api/sucursales")).EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == Sf);
        var body = new
        {
            nombre = sucursal.GetProperty("nombre").GetString(), depositoPropioId = sucursal.GetProperty("depositoPropioId").GetGuid(),
            puntoVentaAfip = (int?)null, activo = true, usaImportaciones = true, usaCuentasCaja = true
        };
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/sucursales/{Sf}", body)).StatusCode);
        foreach (var (nombre, moneda, tipo) in new[] { ("Banco pesos", "ARS", "Banco"), ("Banco dólares", "USD", "Banco"), ("Caja chica", "USD", "Efectivo") })
            Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/caja/cuentas", new { nombre, moneda, tipo })).StatusCode);
        return (await Get(admin)).GetProperty("cuentas").EnumerateArray()
            .ToDictionary(x => x.GetProperty("nombre").GetString()!, x => x.GetProperty("id").GetGuid());
    }

    private static async Task WithDatabase(string prefix, Func<BranchApiFactory, Task> test)
    {
        var master = SqlIntegrationEnvironment.ConnectionOrSkip(); if (master is null) return;
        var name = $"{prefix}_{Guid.NewGuid():N}";
        var connection = new NpgsqlConnectionStringBuilder(master) { Database = name }.ConnectionString;
        await CreateDatabase(master, name);
        try
        {
            await using (var schema = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options))
                await schema.Database.EnsureCreatedAsync();
            await using var factory = new BranchApiFactory(connection); _ = factory.CreateClient();
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                (await db.Usuarios.SingleAsync(x => x.NombreUsuario == "admin")).DebeCambiarPassword = false;
                await db.SaveChangesAsync();
            }
            await test(factory);
        }
        finally { NpgsqlConnection.ClearAllPools(); await DropDatabase(master, name); }
    }
}
