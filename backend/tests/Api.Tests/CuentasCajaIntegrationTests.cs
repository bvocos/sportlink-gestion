using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Api.Features.Auth;
using Api.Shared.Common;
using Api.Shared.Database;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Api.Tests.BranchTestHost;

namespace Api.Tests;

/// <summary>
/// Cajas por cuenta (Fase 1): San Francisco trabaja con varias cajas; Buenos Aires sigue con las dos predeterminadas.
/// </summary>
public sealed class CuentasCajaIntegrationTests
{
    private static readonly Guid Sf = SeedData.SanFranciscoSucursalId;
    private static readonly Guid Ba = SeedData.BuenosAiresSucursalId;
    private static DateOnly Hoy => FechaArgentina.Hoy();

    private sealed record Cajas(Guid EfectivoUsd, Guid EfectivoArs, Guid BancoArs, Guid BancoUsd, Guid CajaChica);

    // ── Servicio y administración ───────────────────────────────────────────────
    [Fact]
    public async Task Servicio_ResuelveLasCajasSegunLaSucursal()
    {
        await WithDatabase("SportlinkCajasServicio", async factory =>
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            // EnsureDefaults es idempotente.
            await CuentasCajaService.EnsureDefaults(db, Sf);
            await CuentasCajaService.EnsureDefaults(db, Sf);
            Assert.Equal(2, await db.CuentasCaja.IgnoreQueryFilters().CountAsync(x => x.SucursalId == Sf));
            Assert.Equal(2, await db.CuentasCaja.IgnoreQueryFilters().CountAsync(x => x.SucursalId == Ba));

            var usd = await CuentasCajaService.ResolverCaja(db, Sf, null, null);
            Assert.Equal(("Efectivo dólares", MonedaCaja.USD), (usd.Cuenta!.Nombre, usd.Cuenta.Moneda));
            var ars = await CuentasCajaService.ResolverCaja(db, Sf, null, MonedaCaja.ARS);
            Assert.Equal("Efectivo pesos", ars.Cuenta!.Nombre);
            // Moneda que contradice la caja, caja de otra sucursal, caja inexistente.
            Assert.Equal("La caja elegida es en pesos.", (await CuentasCajaService.ResolverCaja(db, Sf, ars.Cuenta.Id, MonedaCaja.USD)).Error);
            Assert.Equal(ars.Cuenta.Id, (await CuentasCajaService.ResolverCaja(db, Sf, ars.Cuenta.Id, MonedaCaja.ARS)).Cuenta!.Id);
            var deBa = await CuentasCajaService.ResolverCaja(db, Ba, null, null);
            Assert.Equal(CuentasCajaService.CajaInexistente, (await CuentasCajaService.ResolverCaja(db, Sf, deBa.Cuenta!.Id, null)).Error);
            Assert.Equal(CuentasCajaService.CajaInexistente, (await CuentasCajaService.ResolverCaja(db, Sf, Guid.NewGuid(), null)).Error);

            // Sin varias cajas solo valen las predeterminadas; con varias cajas, una inactiva se rechaza.
            var banco = new CuentaCaja { SucursalId = Sf, Nombre = "Banco", Moneda = MonedaCaja.ARS, Tipo = TipoCuentaCaja.Banco };
            db.CuentasCaja.Add(banco); await db.SaveChangesAsync();
            Assert.Equal(CuentasCajaService.SucursalSinCuentas, (await CuentasCajaService.ResolverCaja(db, Sf, banco.Id, null)).Error);
            await db.Sucursales.Where(x => x.Id == Sf).ExecuteUpdateAsync(s => s.SetProperty(x => x.UsaCuentasCaja, true));
            Assert.Equal(banco.Id, (await CuentasCajaService.ResolverCaja(db, Sf, banco.Id, null)).Cuenta!.Id);
            banco.Activa = false; await db.SaveChangesAsync();
            Assert.Equal(CuentasCajaService.CajaInactiva, (await CuentasCajaService.ResolverCaja(db, Sf, banco.Id, null)).Error);
        });
    }

    [Fact]
    public async Task Administracion_DeCajasSoloConVariasCajas()
    {
        await WithDatabase("SportlinkCajasAdmin", async factory =>
        {
            await SeedUser(factory);
            using var admin = await LoginAdmin(factory, Sf);
            // Sin varias cajas: los endpoints de administración se rechazan y /me lo informa.
            Assert.Equal(HttpStatusCode.Conflict, (await admin.GetAsync("/api/caja/cuentas")).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/caja/cuentas", new { nombre = "Banco", moneda = "ARS", tipo = "Banco" })).StatusCode);
            Assert.False((await admin.GetFromJsonAsync<JsonElement>("/api/auth/me")).GetProperty("usaCuentasCaja").GetBoolean());

            await ActivarCuentas(admin, Sf, true);
            Assert.True((await admin.GetFromJsonAsync<JsonElement>("/api/auth/me")).GetProperty("usaCuentasCaja").GetBoolean());
            var bancoArs = await CrearCaja(admin, "Banco pesos", "ARS", "Banco");
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/caja/cuentas", new { nombre = "BANCO PESOS", moneda = "ARS", tipo = "Banco" })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/caja/cuentas", new { nombre = "Sin moneda" })).StatusCode);
            var lista = await admin.GetFromJsonAsync<JsonElement>("/api/caja/cuentas");
            Assert.Equal(["Efectivo dólares", "Efectivo pesos", "Banco pesos"], lista.EnumerateArray().Select(x => x.GetProperty("nombre").GetString()));

            var predeterminada = lista[0].GetProperty("id").GetGuid();
            // Predeterminada: se renombra, pero no se desactiva ni cambia de moneda o tipo.
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/caja/cuentas/{predeterminada}", new { nombre = "Caja dólares" })).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync($"/api/caja/cuentas/{predeterminada}", new { nombre = "Caja dólares", moneda = "ARS" })).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PatchAsJsonAsync($"/api/caja/cuentas/{predeterminada}/estado", new { activa = false })).StatusCode);
            // Sin movimientos se puede cambiar tipo; con movimientos y saldo, no se cambia moneda ni se desactiva.
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/caja/cuentas/{bancoArs}", new { nombre = "Banco pesos", tipo = "Efectivo" })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/caja/cuentas/{bancoArs}", new { nombre = "Banco pesos", tipo = "Banco" })).StatusCode);
            await Ingreso(admin, bancoArs, 1000m, 1000m);
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync($"/api/caja/cuentas/{bancoArs}", new { nombre = "Banco pesos", moneda = "USD" })).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PatchAsJsonAsync($"/api/caja/cuentas/{bancoArs}/estado", new { activa = false })).StatusCode);
            // Desactivar una caja sin saldo: deja de aparecer para elegir y no se puede usar.
            var vacia = await CrearCaja(admin, "Vacía", "USD", "Efectivo");
            Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsJsonAsync($"/api/caja/cuentas/{vacia}/estado", new { activa = false })).StatusCode);
            var disponibles = await admin.GetFromJsonAsync<JsonElement>("/api/caja/cuentas/disponibles");
            Assert.DoesNotContain(disponibles.GetProperty("cuentas").EnumerateArray(), x => x.GetProperty("id").GetGuid() == vacia);
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/caja/movimientos", new { tipo = "Ingreso", monto = 1m, concepto = "x", cuentaCajaId = vacia })).StatusCode);

            // Un usuario sin rol administrador no administra cajas, pero ve las disponibles.
            using var usuario = await LoginUser(factory, "cajero", "Test123!");
            Assert.Equal(HttpStatusCode.Forbidden, (await usuario.GetAsync("/api/caja/cuentas")).StatusCode);
            Assert.Equal(3, (await usuario.GetFromJsonAsync<JsonElement>("/api/caja/cuentas/disponibles")).GetProperty("cuentas").GetArrayLength());
            // Otra sucursal: no ve ni toca las cajas de San Francisco.
            using var adminBa = await LoginAdmin(factory, Ba);
            Assert.Equal(HttpStatusCode.Conflict, (await adminBa.GetAsync("/api/caja/cuentas")).StatusCode);
            await ActivarCuentas(adminBa, Ba, true);
            Assert.Equal(HttpStatusCode.NotFound, (await adminBa.PutAsJsonAsync($"/api/caja/cuentas/{bancoArs}", new { nombre = "Robada" })).StatusCode);
            Assert.Equal(2, (await adminBa.GetFromJsonAsync<JsonElement>("/api/caja/cuentas")).GetArrayLength());
            // No se deja de usar varias cajas con saldo en cajas adicionales.
            var desactivar = await admin.PutAsJsonAsync($"/api/sucursales/{Sf}", await SucursalBody(admin, Sf, false));
            Assert.Equal(HttpStatusCode.Conflict, desactivar.StatusCode);
        });
    }

    // ── Movimientos manuales y transferencias ───────────────────────────────────
    [Fact]
    public async Task MovimientosYTransferencias_PorCaja()
    {
        await WithDatabase("SportlinkCajasMovimientos", async factory =>
        {
            await SeedUser(factory);
            using var admin = await LoginAdmin(factory, Sf);
            var c = await SetupCajas(admin);

            // Ingreso a Banco pesos con cotización: el monto es en pesos y el equivalente USD se calcula.
            var ingreso = await Ingreso(admin, c.BancoArs, 100_000m, 1000m);
            Assert.Equal(100m, ingreso.GetProperty("monto").GetDecimal());
            Assert.Equal("Banco pesos", ingreso.GetProperty("cuentaNombre").GetString());
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/caja/movimientos", new { tipo = "Ingreso", monto = 1m, concepto = "x", cuentaCajaId = c.BancoArs })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/caja/movimientos", new { tipo = "Ingreso", monto = 1m, concepto = "x", cuentaCajaId = c.BancoArs, moneda = "USD" })).StatusCode);
            await Ingreso(admin, c.EfectivoUsd, 500m);

            // El retiro se valida contra el saldo de esa caja (no del total ni de otra caja en dólares).
            var retiro = await admin.PostAsJsonAsync("/api/caja/movimientos", new { tipo = "Retiro", monto = 10m, concepto = "x", cuentaCajaId = c.CajaChica });
            Assert.Equal(HttpStatusCode.Conflict, retiro.StatusCode);
            Assert.Contains("El retiro supera el saldo disponible en Caja chica (0,00)", await retiro.Content.ReadAsStringAsync());

            // Permisos: el usuario no administrador sin caja.moverBanco mueve efectivo pero no bancos.
            using var usuario = await LoginUser(factory, "cajero", "Test123!");
            var prohibido = await usuario.PostAsJsonAsync("/api/caja/movimientos", new { tipo = "Ingreso", monto = 1m, concepto = "x", cuentaCajaId = c.BancoUsd });
            Assert.Equal(HttpStatusCode.Forbidden, prohibido.StatusCode);
            Assert.Contains(CuentasCajaService.SinPermisoIngresoBanco, await prohibido.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.Created, (await usuario.PostAsJsonAsync("/api/caja/movimientos", new { tipo = "Ingreso", monto = 100m, concepto = "Aporte", cuentaCajaId = c.CajaChica })).StatusCode);

            var antes = await Get(admin);
            var total = antes.GetProperty("saldo").GetDecimal();
            // USD→USD, USD→ARS, ARS→USD, ARS→ARS.
            var t1 = await Transferir(admin, c.EfectivoUsd, c.CajaChica, 100m, null);
            var t2 = await Transferir(admin, c.EfectivoUsd, c.BancoArs, 50m, 1000m);
            var t3 = await Transferir(admin, c.BancoArs, c.BancoUsd, 20_000m, 1000m);
            var t4 = await Transferir(admin, c.BancoArs, c.EfectivoArs, 10_000m, 1000m);
            Assert.Equal((100m, 100m, 100m), Importes(t1));
            Assert.Equal((50m, 50m, 50_000m), Importes(t2));
            Assert.Equal((20m, 20_000m, 20m), Importes(t3));
            Assert.Equal((10m, 10_000m, 10_000m), Importes(t4));
            var despues = await Get(admin);
            Assert.Equal(total, despues.GetProperty("saldo").GetDecimal());
            var saldos = Saldos(despues);
            Assert.Equal(350m, saldos["Efectivo dólares"]);
            Assert.Equal(200m, saldos["Caja chica"]);
            Assert.Equal(120_000m, saldos["Banco pesos"]);
            Assert.Equal(20m, saldos["Banco dólares"]);
            Assert.Equal(10_000m, saldos["Efectivo pesos"]);
            // Las dos patas: mismo grupo y mismo USD; marcadas como transferencia.
            var patas = despues.GetProperty("movimientos").EnumerateArray().Where(x => x.GetProperty("esTransferencia").GetBoolean()).ToList();
            Assert.Equal(8, patas.Count);
            Assert.All(patas.GroupBy(x => x.GetProperty("transferenciaCajaId").GetGuid()), g =>
            {
                Assert.Equal(2, g.Count());
                Assert.Single(g.Select(x => x.GetProperty("monto").GetDecimal()).Distinct());
            });
            Assert.Contains(patas, x => x.GetProperty("concepto").GetString() == "Transferencia a Caja chica: Depósito");
            Assert.Contains(patas, x => x.GetProperty("concepto").GetString() == "Transferencia desde Efectivo dólares: Depósito");
            // El dashboard ve el mismo saldo total (las transferencias netean cero).
            var dashboard = await admin.GetFromJsonAsync<JsonElement>("/api/dashboard");
            Assert.Equal(total, dashboard.GetProperty("saldo").GetDecimal());

            // Filtro por caja: el límite se aplica después del filtro.
            var soloChica = await admin.GetFromJsonAsync<JsonElement>($"/api/caja?cuentaId={c.CajaChica}");
            Assert.Equal(2, soloChica.GetProperty("movimientos").GetArrayLength());
            Assert.All(soloChica.GetProperty("movimientos").EnumerateArray(), x => Assert.Equal(c.CajaChica, x.GetProperty("cuentaCajaId").GetGuid()));

            // Errores: sin saldo, sin cotización, misma caja, sin observación.
            Assert.Equal(HttpStatusCode.Conflict, (await TransferirRaw(admin, c.BancoUsd, c.EfectivoUsd, 500m, null)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await TransferirRaw(admin, c.EfectivoUsd, c.EfectivoArs, 1m, null)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await TransferirRaw(admin, c.BancoArs, c.EfectivoArs, 1m, null)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await TransferirRaw(admin, c.CajaChica, c.CajaChica, 1m, null)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/caja/transferencias", new { origenId = c.CajaChica, destinoId = c.EfectivoUsd, importe = 1m, observacion = " " })).StatusCode);
            Assert.Equal(HttpStatusCode.Created, (await TransferirRaw(usuario, c.CajaChica, c.EfectivoUsd, 1m, null)).StatusCode);

            // 8 retiros concurrentes de 30 sobre 199 en Caja chica: 6 pasan y nunca queda saldo negativo.
            var retiros = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => admin.PostAsJsonAsync("/api/caja/movimientos",
                new { tipo = "Retiro", monto = 30m, concepto = "Concurrente", cuentaCajaId = c.CajaChica })));
            Assert.Equal(6, retiros.Count(x => x.StatusCode == HttpStatusCode.Created));
            Assert.All(retiros, x => Assert.Contains(x.StatusCode, new[] { HttpStatusCode.Created, HttpStatusCode.Conflict }));
            var final = Saldos(await Get(admin));
            Assert.Equal(19m, final["Caja chica"]);
            Assert.All(final.Values, v => Assert.True(v >= 0));
        });
    }

    // ── Cobros: entrega inicial, saldo, cancelación ─────────────────────────────
    [Fact]
    public async Task Cobros_DeVentasVanALaCajaElegida()
    {
        await WithDatabase("SportlinkCajasCobros", async factory =>
        {
            await SeedUser(factory);
            using var admin = await LoginAdmin(factory, Sf);
            var c = await SetupCajas(admin);
            var s = await SeedVenta(factory, Sf, SeedData.SanFranciscoDepositoId);

            // Entrega inicial en Banco pesos.
            var alta = await admin.PostAsJsonAsync("/api/ventas", Venta(s, entrega: 100m, moneda: "ARS", cotizacion: 1000m, caja: c.BancoArs));
            Assert.Equal(HttpStatusCode.Created, alta.StatusCode);
            var venta = await alta.Content.ReadFromJsonAsync<JsonElement>();
            var ventaId = venta.GetProperty("id").GetGuid();
            Assert.Equal(c.BancoArs, venta.GetProperty("cuentaCajaEntregaId").GetGuid());
            Assert.Equal(100_000m, Saldos(await Get(admin))["Banco pesos"]);
            // Caja en pesos con moneda en dólares: rechazo.
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/ventas", Venta(s, entrega: 10m, moneda: "USD", cotizacion: null, caja: c.BancoArs))).StatusCode);
            // Solo la caja (sin moneda): la moneda la define la caja.
            var soloCaja = await admin.PostAsJsonAsync("/api/ventas", Venta(s, entrega: 10m, moneda: null, cotizacion: 1000m, caja: c.BancoArs));
            Assert.Equal(HttpStatusCode.Created, soloCaja.StatusCode);
            var soloCajaVenta = await soloCaja.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("ARS", soloCajaVenta.GetProperty("monedaEntrega").GetString());
            Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/ventas/{soloCajaVenta.GetProperty("id").GetGuid()}")).StatusCode);

            // Editar sin mandar la caja (cliente anterior) la conserva; mandar otra la cambia.
            var edit = await admin.PutAsJsonAsync($"/api/ventas/{ventaId}", Venta(s, entrega: 100m, moneda: "ARS", cotizacion: 1000m, caja: null, obs: "Editada"));
            Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
            Assert.Equal(c.BancoArs, (await edit.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("cuentaCajaEntregaId").GetGuid());
            Assert.Equal(100_000m, Saldos(await Get(admin))["Banco pesos"]);
            var cambio = await admin.PutAsJsonAsync($"/api/ventas/{ventaId}", Venta(s, entrega: 100m, moneda: "USD", cotizacion: null, caja: c.BancoUsd));
            Assert.Equal(HttpStatusCode.OK, cambio.StatusCode);
            var saldos = Saldos(await Get(admin));
            Assert.Equal(0m, saldos["Banco pesos"]);
            Assert.Equal(100m, saldos["Banco dólares"]);

            // Cobro de saldo a Banco dólares y su anulación en la misma caja.
            var cobro = await Cobrar(admin, ventaId, 50m, c.BancoUsd);
            Assert.Equal(150m, Saldos(await Get(admin))["Banco dólares"]);
            var detalle = await admin.GetFromJsonAsync<JsonElement>($"/api/ventas/{ventaId}/cobros");
            Assert.Equal("Banco dólares", detalle.GetProperty("cobros")[0].GetProperty("cuentaNombre").GetString());
            Assert.Equal("Banco dólares", detalle.GetProperty("entrega").GetProperty("cuentaNombre").GetString());
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/api/ventas/{ventaId}/cobros/{cobro}/anular", new { motivo = "Error" })).StatusCode);
            Assert.Equal(100m, Saldos(await Get(admin))["Banco dólares"]);

            // Un usuario no administrador cobra en una caja de banco (permisos de ventas/cuotas).
            using var usuario = await LoginUser(factory, "cajero", "Test123!");
            await Cobrar(usuario, ventaId, 20m, c.BancoArs, 1000m);
            await Cobrar(usuario, ventaId, 30m, c.EfectivoUsd);
            saldos = Saldos(await Get(admin));
            Assert.Equal(20_000m, saldos["Banco pesos"]);
            Assert.Equal(30m, saldos["Efectivo dólares"]);
            // Cancelar la venta deja cada caja como antes de los cobros.
            Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/api/ventas/{ventaId}/cancelar", null)).StatusCode);
            saldos = Saldos(await Get(admin));
            Assert.Equal(0m, saldos["Banco pesos"]);
            Assert.Equal(0m, saldos["Efectivo dólares"]);
            Assert.Equal(100m, saldos["Banco dólares"]);
        });
    }

    // ── Cuotas: cobros parciales en cajas distintas y anulación ────────────────
    [Fact]
    public async Task Cuotas_CobranYAnulanPorCaja_EnAmbasSucursales()
    {
        await WithDatabase("SportlinkCajasCuotas", async factory =>
        {
            await SeedUser(factory);
            using var admin = await LoginAdmin(factory, Sf);
            var c = await SetupCajas(admin);
            var (ventaSf, cuotaSf) = await SeedCuotas(factory, Sf, SeedData.SanFranciscoDepositoId);

            // San Francisco (con recálculo): el cobro va a Banco pesos y la anulación revierte en la misma caja.
            Assert.Equal(HttpStatusCode.OK, (await Pagar(admin, cuotaSf, 40m, c.BancoArs, 1000m)).StatusCode);
            Assert.Equal(40_000m, Saldos(await Get(admin))["Banco pesos"]);
            var comprobante = await admin.GetFromJsonAsync<JsonElement>($"/api/cuotas/{cuotaSf}/comprobante");
            Assert.Equal("Banco pesos", comprobante.GetProperty("pago").GetProperty("caja").GetString());
            // Moneda que contradice la caja: rechazo.
            var (_, otraSf) = await SeedCuotas(factory, Sf, SeedData.SanFranciscoDepositoId);
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"/api/cuotas/{otraSf}/pagos",
                new { importe = 1m, medioPago = "Efectivo", fechaPago = Hoy, cuentaCajaId = c.BancoArs, monedaCobro = "USD" })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/cuotas/{cuotaSf}/anular-pago", null)).StatusCode);
            Assert.Equal(0m, Saldos(await Get(admin))["Banco pesos"]);
            Assert.NotEqual(HttpStatusCode.OK, (await admin.PostAsync($"/api/cuotas/{cuotaSf}/anular-pago", null)).StatusCode);
            await AssertCajasEnCero(factory, ventaSf);

            // Buenos Aires sin varias cajas: cobra como siempre en la predeterminada, sin línea de caja en el recibo,
            // y rechaza cajas de otra sucursal o no predeterminadas.
            using var adminBa = await LoginAdmin(factory, Ba);
            var (ventaBa, cuotaBa) = await SeedCuotas(factory, Ba, SeedData.BuenosAiresDepositoId);
            Assert.Equal(HttpStatusCode.BadRequest, (await Pagar(adminBa, cuotaBa, 10m, c.BancoArs, 1000m)).StatusCode);
            Guid bancoBa;
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var banco = new CuentaCaja { SucursalId = Ba, Nombre = "Banco BA", Moneda = MonedaCaja.USD, Tipo = TipoCuentaCaja.Banco };
                db.CuentasCaja.Add(banco); await db.SaveChangesAsync(); bancoBa = banco.Id;
            }
            var sinCuentas = await Pagar(adminBa, cuotaBa, 10m, bancoBa, null);
            Assert.Equal(HttpStatusCode.BadRequest, sinCuentas.StatusCode);
            Assert.Contains(CuentasCajaService.SucursalSinCuentas, await sinCuentas.Content.ReadAsStringAsync());
            var ba = await adminBa.PostAsJsonAsync($"/api/cuotas/{cuotaBa}/pagos",
                new { importe = 40m, medioPago = "Efectivo", fechaPago = Hoy, monedaCobro = "ARS", cotizacion = 1000m });
            Assert.Equal(HttpStatusCode.OK, ba.StatusCode);
            var cajaBa = await Get(adminBa);
            Assert.Equal(40_000m, cajaBa.GetProperty("saldoArs").GetDecimal());
            Assert.Equal(40_000m, Saldos(cajaBa)["Efectivo pesos"]);
            var comprobanteBa = await adminBa.GetFromJsonAsync<JsonElement>($"/api/cuotas/{cuotaBa}/comprobante");
            Assert.Equal(JsonValueKind.Null, comprobanteBa.GetProperty("pago").GetProperty("caja").ValueKind);

            // Cobros parciales de la misma cuota en cajas distintas (sin recálculo): la anulación revierte cada caja una sola vez.
            await ActivarCuentas(adminBa, Ba, true);
            Assert.Equal(HttpStatusCode.OK, (await Pagar(adminBa, cuotaBa, 60m, bancoBa, null)).StatusCode);
            Assert.Equal(60m, Saldos(await Get(adminBa))["Banco BA"]);
            Assert.Equal(HttpStatusCode.OK, (await adminBa.PostAsync($"/api/cuotas/{cuotaBa}/anular-pago", null)).StatusCode);
            var revertida = Saldos(await Get(adminBa));
            Assert.Equal(0m, revertida["Banco BA"]);
            Assert.Equal(0m, revertida["Efectivo pesos"]);
            Assert.NotEqual(HttpStatusCode.OK, (await adminBa.PostAsync($"/api/cuotas/{cuotaBa}/anular-pago", null)).StatusCode);
            // Volver a cobrar y anular solo revierte lo nuevo.
            Assert.Equal(HttpStatusCode.OK, (await Pagar(adminBa, cuotaBa, 100m, bancoBa, null)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await adminBa.PostAsync($"/api/cuotas/{cuotaBa}/anular-pago", null)).StatusCode);
            await AssertCajasEnCero(factory, ventaBa);
        });
    }

    [Fact]
    public async Task Transferencias_ConBanco_LasHaceCualquieraConPermisoDeCaja()
    {
        await WithDatabase("SportlinkCajasTransferBanco", async factory =>
        {
            await SeedUser(factory);
            await SeedUser(factory, "consulta", cajaCrear: false, cajaTransferir: false);
            using var admin = await LoginAdmin(factory, Sf);
            var c = await SetupCajas(admin);
            await Ingreso(admin, c.EfectivoUsd, 1000m);
            await Ingreso(admin, c.EfectivoArs, 1_000_000m, 1000m);
            var total = (await Get(admin)).GetProperty("saldo").GetDecimal();

            // Usuario no administrador con caja/crear: Efectivo → Banco (USD y ARS), Banco → Efectivo y Banco → Banco.
            using var cajero = await LoginUser(factory, "cajero", "Test123!");
            Assert.Equal((300m, 300m, 300m), Importes(await Transferir(cajero, c.EfectivoUsd, c.BancoUsd, 300m, null)));
            Assert.Equal((500m, 500_000m, 500_000m), Importes(await Transferir(cajero, c.EfectivoArs, c.BancoArs, 500_000m, 1000m)));
            Assert.Equal((100m, 100m, 100_000m), Importes(await Transferir(cajero, c.EfectivoUsd, c.BancoArs, 100m, 1000m)));
            Assert.Equal((200m, 200_000m, 200_000m), Importes(await Transferir(cajero, c.BancoArs, c.EfectivoArs, 200_000m, 1000m)));
            Assert.Equal((50m, 50m, 50_000m), Importes(await Transferir(cajero, c.BancoUsd, c.BancoArs, 50m, 1000m)));
            var despues = await Get(admin);
            Assert.Equal(total, despues.GetProperty("saldo").GetDecimal());
            var saldos = Saldos(despues);
            Assert.Equal(600m, saldos["Efectivo dólares"]);
            Assert.Equal(250m, saldos["Banco dólares"]);
            Assert.Equal(700_000m, saldos["Efectivo pesos"]);
            Assert.Equal(450_000m, saldos["Banco pesos"]);
            // Trazables: dos patas por transferencia, mismo grupo y mismo equivalente USD.
            var patas = despues.GetProperty("movimientos").EnumerateArray().Where(x => x.GetProperty("esTransferencia").GetBoolean()).ToList();
            Assert.Equal(10, patas.Count);
            Assert.All(patas.GroupBy(x => x.GetProperty("transferenciaCajaId").GetGuid()), g =>
            {
                Assert.Equal(2, g.Count());
                Assert.Single(g.Select(x => x.GetProperty("monto").GetDecimal()).Distinct());
            });

            // Saldo insuficiente en el origen → 409; caja de otra sucursal → rechazada.
            Assert.Equal(HttpStatusCode.Conflict, (await TransferirRaw(cajero, c.BancoUsd, c.EfectivoUsd, 10_000m, null)).StatusCode);
            Guid cajaBa;
            await using (var scope = factory.Services.CreateAsyncScope())
                cajaBa = await scope.ServiceProvider.GetRequiredService<AppDbContext>().CuentasCaja.IgnoreQueryFilters()
                    .Where(x => x.SucursalId == Ba && x.Moneda == MonedaCaja.USD).Select(x => x.Id).SingleAsync();
            Assert.Equal(HttpStatusCode.BadRequest, (await TransferirRaw(cajero, cajaBa, c.BancoUsd, 1m, null)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await TransferirRaw(cajero, c.BancoUsd, cajaBa, 1m, null)).StatusCode);

            // Sin caja/crear: 403 como siempre.
            using var consulta = await LoginUser(factory, "consulta", "Test123!");
            Assert.Equal(HttpStatusCode.Forbidden, (await TransferirRaw(consulta, c.EfectivoUsd, c.BancoUsd, 1m, null)).StatusCode);

            // Sin caja.moverBanco: en Banco no ingresa ni retira; en efectivo, cualquiera con caja/crear.
            foreach (var tipo in new[] { "Ingreso", "Retiro" })
            {
                var banco = await cajero.PostAsJsonAsync("/api/caja/movimientos", new { tipo, monto = 1m, concepto = "Ajuste", cuentaCajaId = c.BancoUsd });
                Assert.Equal(HttpStatusCode.Forbidden, banco.StatusCode);
                Assert.Contains(tipo == "Retiro" ? CuentasCajaService.SinPermisoRetiroBanco : CuentasCajaService.SinPermisoIngresoBanco,
                    await banco.Content.ReadAsStringAsync());
                Assert.Equal(HttpStatusCode.Created, (await cajero.PostAsJsonAsync("/api/caja/movimientos",
                    new { tipo, monto = 1m, concepto = "Ajuste", cuentaCajaId = c.EfectivoUsd })).StatusCode);
            }
            Assert.Equal(250m, Saldos(await Get(admin))["Banco dólares"]);
        });
    }

    [Fact]
    public async Task MovimientosManuales_EnBanco_IngresoYRetiroConPermiso()
    {
        await WithDatabase("SportlinkCajasIngresoBanco", async factory =>
        {
            await SeedUser(factory, "bancario", cajaMoverBanco: true);
            await SeedUser(factory, "cajero");
            using var admin = await LoginAdmin(factory, Sf);
            var c = await SetupCajas(admin);
            await Ingreso(admin, c.EfectivoUsd, 100m);
            await Ingreso(admin, c.BancoUsd, 100m);

            Task<HttpResponseMessage> Mover(HttpClient cliente, string tipo, Guid caja) =>
                cliente.PostAsJsonAsync("/api/caja/movimientos", new { tipo, monto = 10m, concepto = "Depósito", cuentaCajaId = caja });

            // Con caja.crear y caja.moverBanco: ingresa y retira en Banco y en efectivo.
            using var bancario = await LoginUser(factory, "bancario", "Test123!");
            var ingreso = await Mover(bancario, "Ingreso", c.BancoUsd);
            Assert.Equal(HttpStatusCode.Created, ingreso.StatusCode);
            var creado = await ingreso.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("bancario", creado.GetProperty("usuario").GetString());
            Assert.Equal("Depósito", creado.GetProperty("concepto").GetString());
            var retiro = await Mover(bancario, "Retiro", c.BancoUsd);
            Assert.Equal(HttpStatusCode.Created, retiro.StatusCode);
            Assert.Equal("bancario", (await retiro.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("usuario").GetString());
            // El retiro se sigue validando contra el saldo de la caja.
            Assert.Equal(HttpStatusCode.Conflict, (await bancario.PostAsJsonAsync("/api/caja/movimientos",
                new { tipo = "Retiro", monto = 10_000m, concepto = "x", cuentaCajaId = c.BancoUsd })).StatusCode);
            Assert.Equal(HttpStatusCode.Created, (await Mover(bancario, "Ingreso", c.EfectivoUsd)).StatusCode);
            Assert.Equal(HttpStatusCode.Created, (await Mover(bancario, "Retiro", c.EfectivoUsd)).StatusCode);

            // Con caja.crear sin caja.moverBanco: ingreso y retiro en Banco 403, cada uno con su mensaje; en efectivo 201.
            using var cajero = await LoginUser(factory, "cajero", "Test123!");
            var sinPermiso = await Mover(cajero, "Ingreso", c.BancoUsd);
            Assert.Equal(HttpStatusCode.Forbidden, sinPermiso.StatusCode);
            Assert.Contains(CuentasCajaService.SinPermisoIngresoBanco, await sinPermiso.Content.ReadAsStringAsync());
            var retiroSinPermiso = await Mover(cajero, "Retiro", c.BancoUsd);
            Assert.Equal(HttpStatusCode.Forbidden, retiroSinPermiso.StatusCode);
            Assert.Contains(CuentasCajaService.SinPermisoRetiroBanco, await retiroSinPermiso.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.Created, (await Mover(cajero, "Ingreso", c.EfectivoUsd)).StatusCode);
            Assert.Equal(HttpStatusCode.Created, (await Mover(cajero, "Retiro", c.EfectivoUsd)).StatusCode);

            // Administrador: ingresa y retira en Banco como siempre.
            Assert.Equal(HttpStatusCode.Created, (await Mover(admin, "Ingreso", c.BancoUsd)).StatusCode);
            Assert.Equal(HttpStatusCode.Created, (await Mover(admin, "Retiro", c.BancoUsd)).StatusCode);

            // Banco dólares: 100 inicial + 10 − 10 (bancario) + 10 − 10 (administrador).
            Assert.Equal(100m, Saldos(await Get(admin))["Banco dólares"]);
        });
    }

    private static async Task AssertCajasEnCero(BranchApiFactory factory, Guid venta)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var porCaja = await db.MovimientosCaja.IgnoreQueryFilters().Where(x => x.VentaId == venta)
            .GroupBy(x => x.CuentaCajaId)
            .Select(g => g.Sum(x => x.Tipo == TipoMovimiento.Ingreso ? x.ImporteMonedaCobro : -x.ImporteMonedaCobro))
            .ToListAsync();
        Assert.NotEmpty(porCaja);
        Assert.All(porCaja, x => Assert.Equal(0m, x));
    }

    // ── Infraestructura ─────────────────────────────────────────────────────────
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
            await test(factory);
        }
        finally { NpgsqlConnection.ClearAllPools(); await DropDatabase(master, name); }
    }

    private static async Task SeedUser(BranchApiFactory factory, string nombreUsuario = "cajero", bool cajaCrear = true, bool cajaTransferir = true,
        bool cajaMoverBanco = false)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<Usuario>>();
        (await db.Usuarios.SingleAsync(x => x.NombreUsuario == "admin")).DebeCambiarPassword = false;
        var permisos = PermisosMatriz.Todos();
        permisos.Modulos["caja"]["crear"] = cajaCrear;
        permisos.Modulos["caja"]["transferir"] = cajaTransferir;
        permisos.Modulos["caja"]["moverBanco"] = cajaMoverBanco;
        var usuario = new Usuario
        {
            Nombre = nombreUsuario, NombreUsuario = nombreUsuario, Rol = "Usuario", Activo = true, DebeCambiarPassword = false,
            SucursalId = Sf, PermisosJson = JsonSerializer.Serialize(permisos)
        };
        usuario.PasswordHash = hasher.HashPassword(usuario, "Test123!");
        db.Usuarios.Add(usuario);
        await db.SaveChangesAsync();
    }

    private static async Task<object> SucursalBody(HttpClient admin, Guid id, bool usaCuentasCaja)
    {
        var sucursal = (await admin.GetFromJsonAsync<JsonElement>("/api/sucursales")).EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == id);
        return new
        {
            nombre = sucursal.GetProperty("nombre").GetString(), depositoPropioId = sucursal.GetProperty("depositoPropioId").GetGuid(),
            puntoVentaAfip = (int?)null, activo = true, usaImportaciones = true, usaCuentasCaja
        };
    }

    private static async Task ActivarCuentas(HttpClient admin, Guid id, bool usa)
    {
        var response = await admin.PutAsJsonAsync($"/api/sucursales/{id}", await SucursalBody(admin, id, usa));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(usa, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("usaCuentasCaja").GetBoolean());
    }

    private static async Task<Guid> CrearCaja(HttpClient admin, string nombre, string moneda, string tipo)
    {
        var response = await admin.PostAsJsonAsync("/api/caja/cuentas", new { nombre, moneda, tipo });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static async Task<Cajas> SetupCajas(HttpClient admin)
    {
        await ActivarCuentas(admin, Sf, true);
        var bancoArs = await CrearCaja(admin, "Banco pesos", "ARS", "Banco");
        var bancoUsd = await CrearCaja(admin, "Banco dólares", "USD", "Banco");
        var chica = await CrearCaja(admin, "Caja chica", "USD", "Efectivo");
        var cuentas = (await Get(admin)).GetProperty("cuentas").EnumerateArray()
            .ToDictionary(x => x.GetProperty("nombre").GetString()!, x => x.GetProperty("id").GetGuid());
        return new(cuentas["Efectivo dólares"], cuentas["Efectivo pesos"], bancoArs, bancoUsd, chica);
    }

    private static async Task<JsonElement> Get(HttpClient client) => await client.GetFromJsonAsync<JsonElement>("/api/caja");

    private static Dictionary<string, decimal> Saldos(JsonElement caja) => caja.GetProperty("cuentas").EnumerateArray()
        .ToDictionary(x => x.GetProperty("nombre").GetString()!, x => x.GetProperty("saldo").GetDecimal());

    private static async Task<JsonElement> Ingreso(HttpClient client, Guid caja, decimal monto, decimal? cotizacion = null)
    {
        var response = await client.PostAsJsonAsync("/api/caja/movimientos", new { tipo = "Ingreso", monto, concepto = "Saldo inicial", cuentaCajaId = caja, cotizacion });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static Task<HttpResponseMessage> TransferirRaw(HttpClient client, Guid origen, Guid destino, decimal importe, decimal? cotizacion) =>
        client.PostAsJsonAsync("/api/caja/transferencias", new { origenId = origen, destinoId = destino, importe, cotizacion, observacion = "Depósito" });

    private static async Task<JsonElement> Transferir(HttpClient client, Guid origen, Guid destino, decimal importe, decimal? cotizacion)
    {
        var response = await TransferirRaw(client, origen, destino, importe, cotizacion);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static (decimal, decimal, decimal) Importes(JsonElement t) => (t.GetProperty("montoUsd").GetDecimal(),
        t.GetProperty("origen").GetProperty("importe").GetDecimal(), t.GetProperty("destino").GetProperty("importe").GetDecimal());

    private sealed record VentaSeed(Guid Cliente, Guid Producto, Guid Iva, Guid Deposito);

    private static async Task<VentaSeed> SeedVenta(BranchApiFactory factory, Guid sucursal, Guid deposito)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var cliente = NewClient(sucursal, "Cajas"); var producto = NewProduct(deposito, "Cajas"); producto.ControlPorLotes = false;
        db.AddRange(cliente, producto);
        await db.SaveChangesAsync();
        db.MovimientosStock.Add(new MovimientoStock { DepositoId = deposito, TipoCespedId = producto.Id, Tipo = TipoMovimientoStock.Ingreso, CantidadM2 = 1000m, Fecha = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return new(cliente.Id, producto.Id, (await db.AlicuotasIva.FirstAsync()).Id, deposito);
    }

    private static object Venta(VentaSeed s, decimal entrega, string? moneda, decimal? cotizacion, Guid? caja, string obs = "") => new
    {
        clienteId = s.Cliente, fechaVenta = Hoy, tipoCespedId = s.Producto, color = (string?)null,
        cantidadM2 = 10m, precioUnitario = 20m, precioTotal = 200m, montoEntrega = entrega, formaPago = "Contado",
        cantidadCuotas = (int?)null, estado = "Confirmada", fechaEntregaEstimada = (DateOnly?)null, observaciones = obs,
        costoCompraUnitario = 10m, costoEnvio = 0m, otrosCostos = 0m, alicuotaIvaId = s.Iva, depositoId = s.Deposito,
        monedaEntrega = moneda, cotizacionEntrega = cotizacion, cuentaCajaEntregaId = caja,
        lineas = new[] { new { tipoCespedId = s.Producto, color = (string?)null, cantidadM2 = 10m, precioCompraM2 = 10m, precioVentaM2 = 20m, total = 200m } }
    };

    private static async Task<Guid> Cobrar(HttpClient client, Guid venta, decimal importe, Guid caja, decimal? cotizacion = null)
    {
        var response = await client.PostAsJsonAsync($"/api/ventas/{venta}/cobros",
            new { importeUsd = importe, fechaCobro = Hoy, medioPago = "Transferencia", cuentaCajaId = caja, cotizacion });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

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

    private static Task<HttpResponseMessage> Pagar(HttpClient client, Guid cuota, decimal importe, Guid caja, decimal? cotizacion) =>
        client.PostAsJsonAsync($"/api/cuotas/{cuota}/pagos",
            new { importe, medioPago = "Transferencia", fechaPago = Hoy, cuentaCajaId = caja, cotizacion });
}
