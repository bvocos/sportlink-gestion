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
/// Rentabilidad debe contar los cobros de saldo (CobrosVenta no anulados) igual que Ventas.
/// </summary>
public sealed class RentabilidadCobrosSaldoIntegrationTests
{
    [Fact]
    public async Task Profitability_counts_active_balance_collections_like_sales()
    {
        var master = SqlIntegrationEnvironment.ConnectionOrSkip();
        if (master is null) return;
        var databaseName = $"SportlinkRentCobros_{Guid.NewGuid():N}";
        var connection = new NpgsqlConnectionStringBuilder(master) { Database = databaseName }.ConnectionString;
        await CreateDatabase(master, databaseName);
        try
        {
            await using (var schema = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options))
                await schema.Database.EnsureCreatedAsync();
            await using var factory = new BranchApiFactory(connection);
            _ = factory.CreateClient();
            var seeded = await Seed(factory.Services);
            using var admin = await LoginAdmin(factory, seeded.Branch);

            // Sin cobros: pendiente por el total.
            var row = await ProfitRow(admin, seeded.Sale);
            Assert.Equal("Pendiente de cobro", row.GetProperty("estadoFinanciero").GetString());
            Assert.Equal(1000m, row.GetProperty("totalPendiente").GetDecimal());

            // Cobro de saldo por el total: nada pendiente y se ve la rentabilidad real.
            var total = await RegisterCharge(admin, seeded.Sale, 1000m);
            row = await ProfitRow(admin, seeded.Sale);
            Assert.Equal(0m, row.GetProperty("totalPendiente").GetDecimal());
            Assert.Equal(1000m, row.GetProperty("totalCobrado").GetDecimal());
            Assert.Contains(row.GetProperty("estadoFinanciero").GetString(), new[] { "Rentable", "Muy rentable" });
            var pendingFilter = await admin.GetFromJsonAsync<JsonElement>(
                "/api/rentabilidad?buscar=Rentabilidad&estadoFinanciero=Pendiente%20de%20cobro");
            Assert.Equal(0, pendingFilter.GetProperty("total").GetInt32());
            var csv = await admin.GetStringAsync("/api/rentabilidad/exportar?buscar=Rentabilidad");
            Assert.DoesNotContain("Pendiente de cobro", csv);

            // Cobro anulado: vuelve a figurar pendiente por el total.
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync(
                $"/api/ventas/{seeded.Sale}/cobros/{total}/anular", new { motivo = "Prueba" })).StatusCode);
            row = await ProfitRow(admin, seeded.Sale);
            Assert.Equal("Pendiente de cobro", row.GetProperty("estadoFinanciero").GetString());
            Assert.Equal(1000m, row.GetProperty("totalPendiente").GetDecimal());
            Assert.Equal(0m, row.GetProperty("totalCobrado").GetDecimal());

            // Cobro parcial: el pendiente coincide con el "Debe" de Ventas.
            await RegisterCharge(admin, seeded.Sale, 307.5m);
            row = await ProfitRow(admin, seeded.Sale);
            var venta = await admin.GetFromJsonAsync<JsonElement>($"/api/ventas/{seeded.Sale}");
            Assert.Equal(692.5m, venta.GetProperty("saldoUsd").GetDecimal());
            Assert.Equal(venta.GetProperty("saldoUsd").GetDecimal(), row.GetProperty("totalPendiente").GetDecimal());
            Assert.Equal("Pendiente de cobro", row.GetProperty("estadoFinanciero").GetString());
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await DropDatabase(master, databaseName);
        }
    }

    private static async Task<JsonElement> ProfitRow(HttpClient client, Guid saleId)
    {
        var report = await client.GetFromJsonAsync<JsonElement>("/api/rentabilidad?buscar=Rentabilidad");
        return report.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == saleId);
    }

    private static async Task<Guid> RegisterCharge(HttpClient client, Guid saleId, decimal amount)
    {
        var response = await client.PostAsJsonAsync($"/api/ventas/{saleId}/cobros", new
            { importeUsd = amount, fechaCobro = FechaArgentina.Hoy(), monedaCobro = "USD", medioPago = "Efectivo" });
        Assert.True(response.StatusCode == HttpStatusCode.Created,
            $"Expected 201, got {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static async Task<(Guid Branch, Guid Sale)> Seed(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tax = await db.AlicuotasIva.IgnoreQueryFilters().FirstAsync();
        var admin = await db.Usuarios.IgnoreQueryFilters().SingleAsync(x => x.NombreUsuario == "admin");
        admin.DebeCambiarPassword = false;
        var deposit = new Deposito { Nombre = "Principal Rentabilidad", Activo = true };
        var branch = new Sucursal { Nombre = $"Rentabilidad {Guid.NewGuid():N}", DepositoPropioId = deposit.Id, Activo = true };
        db.AddRange(deposit, branch); await db.SaveChangesAsync();
        deposit.SucursalId = branch.Id; await db.SaveChangesAsync();
        var client = NewClient(branch.Id, "Rentabilidad");
        var product = NewProduct(deposit.Id, "Rentabilidad");
        db.AddRange(client, product); await db.SaveChangesAsync();
        var sale = NewSale(branch.Id, deposit.Id, client.Id, product.Id, tax.Id);
        sale.PrecioTotal = 1000m; sale.MontoEntrega = 0m; sale.SeguimientoSaldo = true;
        sale.CostoCompraTotal = 500m;
        db.Add(sale); await db.SaveChangesAsync();
        return (branch.Id, sale.Id);
    }
}
