using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Api.Features.Cuotas;
using Api.Shared.Common;
using Api.Shared.Database;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Api.Tests.BranchTestHost;

namespace Api.Tests;

/// <summary>Cajas por cuenta (Fase 2): un mismo cobro repartido entre varias cajas.</summary>
public sealed class CobrosDivididosIntegrationTests
{
    private static readonly Guid Sf = SeedData.SanFranciscoSucursalId;
    private static readonly Guid Ba = SeedData.BuenosAiresSucursalId;
    private static DateOnly Hoy => FechaArgentina.Hoy();

    private sealed record Cajas(Guid EfectivoUsd, Guid EfectivoArs, Guid BancoArs, Guid BancoUsd);

    // ── Validador de partes ──────────────────────────────────────────────────
    [Fact]
    public async Task Validador_DePartes()
    {
        await WithDatabase("SportlinkPartesValidador", async factory =>
        {
            using var admin = await LoginAdmin(factory, Sf);
            var c = await SetupCajas(admin);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Task<PartesResueltas> R(decimal total, decimal? cot, params (Guid Caja, decimal Usd)[] partes) =>
                CuentasCajaService.ResolverPartes(db, Sf, partes.Select(x => new PagoParteRequest(x.Caja, x.Usd)).ToList(), total, cot);

            var ok = await R(3000m, 1250m, (c.EfectivoUsd, 1000m), (c.BancoArs, 2000m));
            Assert.Null(ok.Error);
            Assert.Equal(1250m, ok.Cotizacion);
            Assert.Equal((1000m, 1000m, (decimal?)null), (ok.Partes[0].ImporteUsd, ok.Partes[0].ImporteMoneda, ok.Partes[0].Cotizacion));
            Assert.Equal((2000m, 2_500_000m, (decimal?)1250m), (ok.Partes[1].ImporteUsd, ok.Partes[1].ImporteMoneda, ok.Partes[1].Cotizacion));
            Assert.Equal("La suma de las cajas (USD 2.999,00) no coincide con el total (USD 3.000,00).",
                (await R(3000m, 1250m, (c.EfectivoUsd, 999m), (c.BancoArs, 2000m))).Error);
            Assert.Equal(CuentasCajaService.CajaRepetida, (await R(20m, null, (c.EfectivoUsd, 10m), (c.EfectivoUsd, 10m))).Error);
            Assert.Equal(CuentasCajaService.ImporteParteInvalido, (await R(10m, null, (c.EfectivoUsd, 10m), (c.BancoUsd, 0m))).Error);
            Assert.Equal(CuentasCajaService.ImporteParteInvalido, (await R(10.005m, null, (c.EfectivoUsd, 10m), (c.BancoUsd, 0.005m))).Error);
            var sinCot = await R(30m, null, (c.EfectivoUsd, 10m), (c.BancoArs, 20m));
            Assert.Equal(("cotizacion", MonedaCajaService.CotizacionRequerida), (sinCot.Campo, sinCot.Error));
            // Todas en dólares: la cotización se ignora.
            var dolares = await R(30m, 1250m, (c.EfectivoUsd, 10m), (c.BancoUsd, 20m));
            Assert.Null(dolares.Error); Assert.Null(dolares.Cotizacion);
            Assert.All(dolares.Partes, p => Assert.Null(p.Cotizacion));
            // Caja de otra sucursal e inactiva.
            var deBa = (await CuentasCajaService.ResolverCaja(db, Ba, null, null)).Cuenta!.Id;
            Assert.Equal(CuentasCajaService.CajaInexistente, (await R(20m, null, (c.EfectivoUsd, 10m), (deBa, 10m))).Error);
            var vieja = new CuentaCaja { SucursalId = Sf, Nombre = "Vieja", Moneda = MonedaCaja.USD, Tipo = TipoCuentaCaja.Efectivo, Activa = false };
            db.CuentasCaja.Add(vieja); await db.SaveChangesAsync();
            Assert.Equal(CuentasCajaService.CajaInactiva, (await R(20m, null, (c.EfectivoUsd, 10m), (vieja.Id, 10m))).Error);
            // Varias partes en una sucursal sin varias cajas.
            var baUsd = (await CuentasCajaService.ResolverCaja(db, Ba, null, MonedaCaja.USD)).Cuenta!.Id;
            var baArs = (await CuentasCajaService.ResolverCaja(db, Ba, null, MonedaCaja.ARS)).Cuenta!.Id;
            Assert.Equal(CuentasCajaService.SucursalSinCuentas,
                (await CuentasCajaService.ResolverPartes(db, Ba, [new(baUsd, 10m), new(baArs, 10m)], 20m, 1000m)).Error);
            // Una sola parte vale aunque la sucursal no use varias cajas.
            Assert.Null((await CuentasCajaService.ResolverPartes(db, Ba, [new(baUsd, 20m)], 20m, null)).Error);
        });
    }

    // ── Entrega inicial ──────────────────────────────────────────────────────
    [Fact]
    public async Task EntregaInicial_DivididaEnCajas()
    {
        await WithDatabase("SportlinkPartesEntrega", async factory =>
        {
            using var admin = await LoginAdmin(factory, Sf);
            var c = await SetupCajas(admin);
            var s = await SeedVenta(factory, Sf, SeedData.SanFranciscoDepositoId);

            // Contado dividido: USD 1.000 en efectivo + USD 2.000 al banco en pesos (cotización 1.250).
            var alta = await admin.PostAsJsonAsync("/api/ventas", Venta(s, 3000m, 1250m, [new(c.EfectivoUsd, 1000m), new(c.BancoArs, 2000m)]));
            Assert.Equal(HttpStatusCode.Created, alta.StatusCode);
            var venta = await alta.Content.ReadFromJsonAsync<JsonElement>();
            var ventaId = venta.GetProperty("id").GetGuid();
            Assert.Equal(JsonValueKind.Null, venta.GetProperty("cuentaCajaEntregaId").ValueKind);
            var entrega = await Entrega(factory, ventaId);
            Assert.Equal(2, entrega.Count);
            Assert.Single(entrega.Select(x => x.GrupoPagoId).Distinct());
            Assert.NotNull(entrega[0].GrupoPagoId);
            var saldos = Saldos(await Get(admin));
            Assert.Equal(1000m, saldos["Efectivo dólares"]);
            Assert.Equal(2_500_000m, saldos["Banco pesos"]);
            Assert.Equal(3000m, (await Get(admin)).GetProperty("saldo").GetDecimal());
            var detalle = await admin.GetFromJsonAsync<JsonElement>($"/api/ventas/{ventaId}");
            Assert.Equal(2, detalle.GetProperty("partesEntrega").GetArrayLength());
            var cobros = await admin.GetFromJsonAsync<JsonElement>($"/api/ventas/{ventaId}/cobros");
            Assert.Equal("Efectivo dólares + Banco pesos", cobros.GetProperty("entrega").GetProperty("cuentaNombre").GetString());
            Assert.Equal(2_500_000m, cobros.GetProperty("entrega").GetProperty("partes")[1].GetProperty("importeMoneda").GetDecimal());
            // Suma que no coincide con la entrega.
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/ventas", Venta(s, 3000m, 1250m, [new(c.EfectivoUsd, 1000m), new(c.BancoArs, 1000m)]))).StatusCode);

            // Editar sin PagosEntrega y sin cambiar el monto: no toca los movimientos.
            var antes = entrega.Select(x => x.Id).ToHashSet();
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/ventas/{ventaId}", Venta(s, 3000m, null, null, "Nota"))).StatusCode);
            Assert.Equal(antes, (await Entrega(factory, ventaId)).Select(x => x.Id).ToHashSet());
            // Cambiar el monto sin indicar las cajas: 400.
            var sinCajas = await admin.PutAsJsonAsync($"/api/ventas/{ventaId}", Venta(s, 2500m, null, null));
            Assert.Equal(HttpStatusCode.BadRequest, sinCajas.StatusCode);
            Assert.Contains("Indicá en qué cajas se cobra la entrega.", await sinCajas.Content.ReadAsStringAsync());
            // Cambiar las partes.
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/ventas/{ventaId}",
                Venta(s, 3000m, null, [new(c.EfectivoUsd, 1500m), new(c.BancoUsd, 1500m)]))).StatusCode);
            saldos = Saldos(await Get(admin));
            Assert.Equal(1500m, saldos["Efectivo dólares"]);
            Assert.Equal(1500m, saldos["Banco dólares"]);
            Assert.Equal(0m, saldos["Banco pesos"]);
            // Volver a una sola caja con el contrato de la Fase 1.
            var una = await admin.PutAsJsonAsync($"/api/ventas/{ventaId}", Venta(s, 3000m, null, null, caja: c.BancoUsd));
            Assert.Equal(HttpStatusCode.OK, una.StatusCode);
            Assert.Equal(c.BancoUsd, (await una.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("cuentaCajaEntregaId").GetGuid());
            Assert.Equal(3000m, Saldos(await Get(admin))["Banco dólares"]);
            // Dividir de nuevo y cancelar la venta: cada caja vuelve a como estaba.
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/ventas/{ventaId}",
                Venta(s, 3000m, 1250m, [new(c.EfectivoUsd, 1000m), new(c.BancoArs, 2000m)]))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/ventas/{ventaId}", Venta(s, 3000m, null, null, estado: "Cancelada"))).StatusCode);
            Assert.All(Saldos(await Get(admin)).Values, v => Assert.Equal(0m, v));
        });
    }

    // ── Cobro de saldo ───────────────────────────────────────────────────────
    [Fact]
    public async Task CobroDeSaldo_DivididoYAnulado()
    {
        await WithDatabase("SportlinkPartesCobro", async factory =>
        {
            using var admin = await LoginAdmin(factory, Sf);
            var c = await SetupCajas(admin);
            var s = await SeedVenta(factory, Sf, SeedData.SanFranciscoDepositoId);
            var alta = await admin.PostAsJsonAsync("/api/ventas", Venta(s, 0m, null, null));
            var ventaId = (await alta.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

            var cobro = await admin.PostAsJsonAsync($"/api/ventas/{ventaId}/cobros", new
            {
                importeUsd = 1000m, fechaCobro = Hoy, medioPago = "Efectivo + Transferencia", cotizacion = 1250m,
                pagos = new[] { new { cuentaCajaId = c.EfectivoUsd, importeUsd = 400m }, new { cuentaCajaId = c.BancoArs, importeUsd = 600m } }
            });
            Assert.Equal(HttpStatusCode.Created, cobro.StatusCode);
            var creado = await cobro.Content.ReadFromJsonAsync<JsonElement>();
            var cobroId = creado.GetProperty("id").GetGuid();
            Assert.Equal(2000m, creado.GetProperty("saldoUsd").GetDecimal());
            var detalle = await admin.GetFromJsonAsync<JsonElement>($"/api/ventas/{ventaId}/cobros");
            Assert.Equal(1000m, detalle.GetProperty("cobradoUsd").GetDecimal());
            Assert.Equal(2000m, detalle.GetProperty("saldoUsd").GetDecimal());
            var c0 = detalle.GetProperty("cobros")[0];
            Assert.Equal(2, c0.GetProperty("partes").GetArrayLength());
            Assert.Equal("Efectivo dólares + Banco pesos", c0.GetProperty("cuentaNombre").GetString());
            Assert.Equal(JsonValueKind.Null, c0.GetProperty("cuentaCajaId").ValueKind);
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var partes = await db.MovimientosCaja.IgnoreQueryFilters().Where(x => x.CobroVentaId == cobroId).ToListAsync();
                Assert.Single(partes, x => x.NumeroRecibo != null);
                Assert.Equal(creado.GetProperty("numeroRecibo").GetInt32(), partes.Single(x => x.NumeroRecibo != null).NumeroRecibo);
                Assert.Single(partes.Select(x => x.GrupoPagoId).Distinct());
            }
            var saldos = Saldos(await Get(admin));
            Assert.Equal(400m, saldos["Efectivo dólares"]);
            Assert.Equal(750_000m, saldos["Banco pesos"]);
            var recibo = await admin.GetAsync($"/api/ventas/{ventaId}/cobros/{cobroId}/recibo");
            Assert.Equal(HttpStatusCode.OK, recibo.StatusCode);
            Assert.Equal("application/pdf", recibo.Content.Headers.ContentType!.MediaType);

            // Anulación: un retiro por parte, en su caja; no se anula dos veces.
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/api/ventas/{ventaId}/cobros/{cobroId}/anular", new { motivo = "Error" })).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"/api/ventas/{ventaId}/cobros/{cobroId}/anular", new { motivo = "Error" })).StatusCode);
            Assert.All(Saldos(await Get(admin)).Values, v => Assert.Equal(0m, v));
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                Assert.Equal(2, await db.MovimientosCaja.IgnoreQueryFilters().CountAsync(x => x.CobroVentaId == cobroId && x.Tipo == TipoMovimiento.Retiro));
            }

            // Cobro de una sola caja (Fase 1) sigue igual.
            var simple = await admin.PostAsJsonAsync($"/api/ventas/{ventaId}/cobros",
                new { importeUsd = 100m, fechaCobro = Hoy, medioPago = "Efectivo", cuentaCajaId = c.EfectivoUsd });
            Assert.Equal(HttpStatusCode.Created, simple.StatusCode);
            var simpleId = (await simple.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            Assert.Equal(c.EfectivoUsd, (await admin.GetFromJsonAsync<JsonElement>($"/api/ventas/{ventaId}/cobros"))
                .GetProperty("cobros")[1].GetProperty("cuentaCajaId").GetGuid());
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/api/ventas/{ventaId}/cobros/{simpleId}/anular", new { motivo = "x" })).StatusCode);

            // Concurrencia: dos cobros divididos que juntos superan el saldo; números de recibo sin duplicar.
            var paralelos = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => admin.PostAsJsonAsync($"/api/ventas/{ventaId}/cobros", new
            {
                importeUsd = 2000m, fechaCobro = Hoy, medioPago = "Efectivo",
                pagos = new[] { new { cuentaCajaId = c.EfectivoUsd, importeUsd = 1000m }, new { cuentaCajaId = c.BancoUsd, importeUsd = 1000m } }
            })));
            Assert.Equal(1, paralelos.Count(x => x.StatusCode == HttpStatusCode.Created));
            Assert.Equal(1, paralelos.Count(x => x.StatusCode == HttpStatusCode.Conflict));
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var numeros = await db.MovimientosCaja.IgnoreQueryFilters().Where(x => x.SucursalId == Sf && x.NumeroRecibo != null)
                    .Select(x => x.NumeroRecibo).ToListAsync();
                Assert.Equal(numeros.Count, numeros.Distinct().Count());
            }
            // Una caja de otra sucursal en Pagos se rechaza.
            using var adminBa = await LoginAdmin(factory, Ba);
            var cajaBa = (await Get(adminBa)).GetProperty("cuentas")[0].GetProperty("id").GetGuid();
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"/api/ventas/{ventaId}/cobros", new
            {
                importeUsd = 10m, fechaCobro = Hoy, medioPago = "Efectivo",
                pagos = new[] { new { cuentaCajaId = c.EfectivoUsd, importeUsd = 5m }, new { cuentaCajaId = cajaBa, importeUsd = 5m } }
            })).StatusCode);
        });
    }

    // ── Cuotas ───────────────────────────────────────────────────────────────
    [Fact]
    public async Task Cuotas_PagoDivididoEnAmbasSucursales()
    {
        await WithDatabase("SportlinkPartesCuotas", async factory =>
        {
            using var admin = await LoginAdmin(factory, Sf);
            var c = await SetupCajas(admin);
            var (ventaSf, cuotaSf) = await SeedCuotas(factory, Sf, SeedData.SanFranciscoDepositoId);

            // San Francisco: USD 120 (distinto a la cuota de 100) dividido; el recálculo se aplica una vez sobre el total.
            var pago = await Pagar(admin, cuotaSf, 120m, 1250m, (c.EfectivoUsd, 50m), (c.BancoArs, 70m));
            Assert.Equal(HttpStatusCode.OK, pago.StatusCode);
            Assert.Equal([120m, 90m, 90m], await Pactados(factory, ventaSf));
            var saldos = Saldos(await Get(admin));
            Assert.Equal(50m, saldos["Efectivo dólares"]);
            Assert.Equal(87_500m, saldos["Banco pesos"]);
            var comprobante = await admin.GetFromJsonAsync<JsonElement>($"/api/cuotas/{cuotaSf}/comprobante");
            var partes = comprobante.GetProperty("pago").GetProperty("partes");
            Assert.Equal(2, partes.GetArrayLength());
            Assert.Equal("Banco pesos", partes[1].GetProperty("caja").GetString());
            Assert.True(comprobante.GetProperty("numeroRecibo").GetInt32() > 0);
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"/api/cuotas/{cuotaSf}/recibo")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/cuotas/{cuotaSf}/anular-pago", null)).StatusCode);
            Assert.All(Saldos(await Get(admin)).Values, v => Assert.Equal(0m, v));
            Assert.NotEqual(HttpStatusCode.OK, (await admin.PostAsync($"/api/cuotas/{cuotaSf}/anular-pago", null)).StatusCode);

            // Buenos Aires: sin varias cajas, dos partes se rechazan.
            using var adminBa = await LoginAdmin(factory, Ba);
            var (ventaBa, cuotaBa) = await SeedCuotas(factory, Ba, SeedData.BuenosAiresDepositoId);
            var baCajas = (await Get(adminBa)).GetProperty("cuentas").EnumerateArray()
                .ToDictionary(x => x.GetProperty("nombre").GetString()!, x => x.GetProperty("id").GetGuid());
            var rechazo = await Pagar(adminBa, cuotaBa, 40m, 1000m, (baCajas["Efectivo dólares"], 20m), (baCajas["Efectivo pesos"], 20m));
            Assert.Equal(HttpStatusCode.BadRequest, rechazo.StatusCode);
            Assert.Contains(CuentasCajaService.SucursalSinCuentas, await rechazo.Content.ReadAsStringAsync());
            // Caja de otra sucursal.
            await ActivarCuentas(adminBa, Ba);
            baCajas = (await Get(adminBa)).GetProperty("cuentas").EnumerateArray()
                .ToDictionary(x => x.GetProperty("nombre").GetString()!, x => x.GetProperty("id").GetGuid());
            Assert.Equal(HttpStatusCode.BadRequest, (await Pagar(adminBa, cuotaBa, 40m, null, (baCajas["Efectivo dólares"], 20m), (c.BancoUsd, 20m))).StatusCode);
            // Con varias cajas activadas (solo en el test, sin recálculo): dos pagos parciales con distintas particiones.
            Assert.Equal(HttpStatusCode.OK, (await Pagar(adminBa, cuotaBa, 40m, 1000m, (baCajas["Efectivo dólares"], 20m), (baCajas["Efectivo pesos"], 20m))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Pagar(adminBa, cuotaBa, 60m, 1100m, (baCajas["Efectivo pesos"], 45m), (baCajas["Efectivo dólares"], 15m))).StatusCode);
            Assert.Equal([100m, 100m, 100m], await Pactados(factory, ventaBa));
            var ba = Saldos(await Get(adminBa));
            Assert.Equal(35m, ba["Efectivo dólares"]);
            Assert.Equal(20_000m + 49_500m, ba["Efectivo pesos"]);
            Assert.Equal(HttpStatusCode.OK, (await adminBa.PostAsync($"/api/cuotas/{cuotaBa}/anular-pago", null)).StatusCode);
            Assert.All(Saldos(await Get(adminBa)).Values, v => Assert.Equal(0m, v));
            Assert.NotEqual(HttpStatusCode.OK, (await adminBa.PostAsync($"/api/cuotas/{cuotaBa}/anular-pago", null)).StatusCode);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await db.MovimientosCaja.IgnoreQueryFilters().AnyAsync(x => x.Tipo == TipoMovimiento.Retiro && x.NumeroRecibo != null));

            // Concurrencia sobre la misma cuota: no se supera el saldo ni se duplican recibos.
            var paralelos = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
                Pagar(adminBa, cuotaBa, 70m, null, (baCajas["Efectivo dólares"], 35m), (baCajas["Banco BA"], 35m))));
            Assert.Equal(1, paralelos.Count(x => x.StatusCode == HttpStatusCode.OK));
            var numeros = await db.MovimientosCaja.IgnoreQueryFilters().Where(x => x.SucursalId == Ba && x.NumeroRecibo != null)
                .Select(x => x.NumeroRecibo).ToListAsync();
            Assert.Equal(numeros.Count, numeros.Distinct().Count());
        });
    }

    // ── Recibo PDF ───────────────────────────────────────────────────────────
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public void ReciboPdf_ConPartes(int cantidad)
    {
        var partes = Enumerable.Range(1, cantidad).Select(i => new ReciboPagoParteDto($"Caja {i}",
            i % 2 == 0 ? MonedaCaja.ARS : MonedaCaja.USD, 100m, i % 2 == 0 ? 125_000m : 100m, i % 2 == 0 ? 1250m : null)).ToList();
        var data = new ReciboData(Guid.NewGuid(), false, null, 10, 1, new DateOnly(2026, 12, 4),
            new ReciboEmisorDto("Sucursal", "", "", "", "", "", "", "", ""),
            new ReciboClienteDto("PÉREZ, ANA", "", "", "", "CONSUMIDOR FINAL", ""), new ReciboCuotaDto(1, 3, "Césped"),
            new ReciboPagoDto(100m * cantidad, "Efectivo + Transferencia", NumerosEnLetras.ConvertirDolares(100m * cantidad), null,
                Caja: cantidad == 1 ? "Caja 1" : null, Partes: cantidad == 1 ? null : partes));
        var pdf = CuotaReciboPdf.Generate(data);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        Assert.Equal("Caja 1 — USD 100,00", CuotaReciboPdf.LineaParte(partes[0]));
        if (cantidad > 1) Assert.Equal("Caja 2 — ARS 125.000,00 (cotización 1.250,00)", CuotaReciboPdf.LineaParte(partes[1]));
    }

    // ── Infraestructura ──────────────────────────────────────────────────────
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

    private static async Task ActivarCuentas(HttpClient admin, Guid id)
    {
        var sucursal = (await admin.GetFromJsonAsync<JsonElement>("/api/sucursales")).EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == id);
        var response = await admin.PutAsJsonAsync($"/api/sucursales/{id}", new
        {
            nombre = sucursal.GetProperty("nombre").GetString(), depositoPropioId = sucursal.GetProperty("depositoPropioId").GetGuid(),
            puntoVentaAfip = (int?)null, activo = true, usaImportaciones = true, usaCuentasCaja = true
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        if (id == Ba)
            Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/caja/cuentas", new { nombre = "Banco BA", moneda = "USD", tipo = "Banco" })).StatusCode);
    }

    private static async Task<Guid> CrearCaja(HttpClient admin, string nombre, string moneda, string tipo)
    {
        var response = await admin.PostAsJsonAsync("/api/caja/cuentas", new { nombre, moneda, tipo });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static async Task<Cajas> SetupCajas(HttpClient admin)
    {
        await ActivarCuentas(admin, Sf);
        var bancoArs = await CrearCaja(admin, "Banco pesos", "ARS", "Banco");
        var bancoUsd = await CrearCaja(admin, "Banco dólares", "USD", "Banco");
        var cuentas = (await Get(admin)).GetProperty("cuentas").EnumerateArray()
            .ToDictionary(x => x.GetProperty("nombre").GetString()!, x => x.GetProperty("id").GetGuid());
        return new(cuentas["Efectivo dólares"], cuentas["Efectivo pesos"], bancoArs, bancoUsd);
    }

    private static async Task<JsonElement> Get(HttpClient client) => await client.GetFromJsonAsync<JsonElement>("/api/caja");

    private static Dictionary<string, decimal> Saldos(JsonElement caja) => caja.GetProperty("cuentas").EnumerateArray()
        .ToDictionary(x => x.GetProperty("nombre").GetString()!, x => x.GetProperty("saldo").GetDecimal());

    private static async Task<List<MovimientoCaja>> Entrega(BranchApiFactory factory, Guid venta)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().MovimientosCaja.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.VentaId == venta && x.CuotaId == null && x.CobroVentaId == null).OrderBy(x => x.Monto).ToListAsync();
    }

    private sealed record VentaSeed(Guid Cliente, Guid Producto, Guid Iva, Guid Deposito);

    private static async Task<VentaSeed> SeedVenta(BranchApiFactory factory, Guid sucursal, Guid deposito)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var cliente = NewClient(sucursal, "Partes"); var producto = NewProduct(deposito, "Partes"); producto.ControlPorLotes = false;
        db.AddRange(cliente, producto);
        await db.SaveChangesAsync();
        db.MovimientosStock.Add(new MovimientoStock { DepositoId = deposito, TipoCespedId = producto.Id, Tipo = TipoMovimientoStock.Ingreso, CantidadM2 = 5000m, Fecha = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return new(cliente.Id, producto.Id, (await db.AlicuotasIva.FirstAsync()).Id, deposito);
    }

    private static object Venta(VentaSeed s, decimal entrega, decimal? cotizacion, PagoParteRequest[]? pagos, string obs = "",
        Guid? caja = null, string estado = "Confirmada") => new
    {
        clienteId = s.Cliente, fechaVenta = Hoy, tipoCespedId = s.Producto, color = (string?)null,
        cantidadM2 = 150m, precioUnitario = 20m, precioTotal = 3000m, montoEntrega = entrega, formaPago = "Contado",
        cantidadCuotas = (int?)null, estado, fechaEntregaEstimada = (DateOnly?)null, observaciones = obs,
        costoCompraUnitario = 10m, costoEnvio = 0m, otrosCostos = 0m, alicuotaIvaId = s.Iva, depositoId = s.Deposito,
        cotizacionEntrega = cotizacion, cuentaCajaEntregaId = caja,
        pagosEntrega = pagos?.Select(x => new { cuentaCajaId = x.CuentaCajaId, importeUsd = x.ImporteUsd }).ToArray(),
        lineas = new[] { new { tipoCespedId = s.Producto, color = (string?)null, cantidadM2 = 150m, precioCompraM2 = 10m, precioVentaM2 = 20m, total = 3000m } }
    };

    private static async Task<(Guid Venta, Guid Cuota)> SeedCuotas(BranchApiFactory factory, Guid sucursal, Guid deposito)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var cliente = NewClient(sucursal, "Cuotas"); var producto = NewProduct(deposito, "Cuotas");
        db.AddRange(cliente, producto);
        await db.SaveChangesAsync();
        var venta = NewSale(sucursal, deposito, cliente.Id, producto.Id, (await db.AlicuotasIva.FirstAsync()).Id);
        venta.FormaPago = FormaPago.Cuotas; venta.CantidadCuotas = 3; venta.PrecioTotal = 300;
        db.Ventas.Add(venta);
        await db.SaveChangesAsync();
        var cuotas = Enumerable.Range(1, 3).Select(i => NewInstallment(sucursal, deposito, venta.Id, cliente.Id, i)).ToList();
        db.Cuotas.AddRange(cuotas);
        await db.SaveChangesAsync();
        return (venta.Id, cuotas[0].Id);
    }

    private static async Task<decimal[]> Pactados(BranchApiFactory factory, Guid venta)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Cuotas.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.VentaId == venta).OrderBy(x => x.Numero).Select(x => x.ImportePactado).ToArrayAsync();
    }

    private static Task<HttpResponseMessage> Pagar(HttpClient client, Guid cuota, decimal importe, decimal? cotizacion, params (Guid Caja, decimal Usd)[] partes) =>
        client.PostAsJsonAsync($"/api/cuotas/{cuota}/pagos", new
        {
            importe, medioPago = "Efectivo + Transferencia", fechaPago = Hoy, cotizacion,
            pagos = partes.Select(x => new { cuentaCajaId = x.Caja, importeUsd = x.Usd }).ToArray()
        });
}
