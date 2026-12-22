using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Api.Features.Auth;
using Api.Features.Contabilidad;
using Api.Shared.Common;
using Api.Shared.Database;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Api.Tests.BranchTestHost;

namespace Api.Tests;

/// <summary>
/// Contabilidad, Fase 1: flag por sucursal, permisos, aislamiento, corte real/previsto en hoy, dos monedas,
/// saldos y estados, cuotas, transferencias, vencidas, conciliación, detalle de celdas y migración.
/// </summary>
public sealed partial class ContabilidadIntegrationTests
{
    private static readonly Guid Sf = SeedData.SanFranciscoSucursalId;
    private static readonly Guid Ba = SeedData.BuenosAiresSucursalId;
    private static DateOnly Hoy => FechaArgentina.Hoy();
    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd");

    // ── Flag y permisos ────────────────────────────────────────────────────────
    [Fact]
    public async Task FlagApagado_TodosLosEndpointsResponden404_YPorDefectoEstaApagado()
    {
        await WithDatabase("ContabApagado", async factory =>
        {
            using var admin = await LoginAdmin(factory, Sf);
            var sucursales = (await admin.GetFromJsonAsync<JsonElement>("/api/sucursales")).EnumerateArray().ToList();
            Assert.All(sucursales, s => Assert.False(s.GetProperty("usaContabilidad").GetBoolean()));
            Assert.False((await admin.GetFromJsonAsync<JsonElement>("/api/auth/me")).GetProperty("usaContabilidad").GetBoolean());
            var id = Guid.NewGuid();
            var requests = new Func<Task<HttpResponseMessage>>[]
            {
                () => admin.GetAsync("/api/contabilidad/flujo"),
                () => admin.GetAsync($"/api/contabilidad/flujo/detalle?fecha={Iso(Hoy)}&columna=CobroVenta&moneda=USD"),
                () => admin.GetAsync("/api/contabilidad/formulas"),
                () => admin.GetAsync("/api/contabilidad/conceptos"),
                () => admin.GetAsync("/api/contabilidad/partidas"),
                () => admin.GetAsync("/api/contabilidad/partidas/export"),
                () => admin.GetAsync($"/api/contabilidad/partidas/{id}"),
                () => admin.PostAsJsonAsync("/api/contabilidad/partidas", PartidaBody()),
                () => admin.PutAsJsonAsync($"/api/contabilidad/partidas/{id}", PartidaBody()),
                () => admin.PostAsync($"/api/contabilidad/partidas/{id}/anular", null),
                () => admin.DeleteAsync($"/api/contabilidad/partidas/{id}"),
                () => admin.GetAsync($"/api/contabilidad/partidas/{id}/candidatos-caja"),
                () => admin.PostAsJsonAsync($"/api/contabilidad/partidas/{id}/conciliar", new { movimientoCajaId = id }),
                () => admin.PostAsync($"/api/contabilidad/partidas/{id}/desconciliar", null),
                () => admin.GetAsync("/api/contabilidad/config"),
                () => admin.PutAsJsonAsync("/api/contabilidad/config", new { minimoCajaArs = 1 })
            };
            foreach (var request in requests)
            {
                var response = await request();
                Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri}: {response.StatusCode}");
            }

            // Activado en San Francisco, Buenos Aires sigue apagada.
            await Activar(admin, Sf, true);
            Assert.True((await admin.GetFromJsonAsync<JsonElement>("/api/auth/me")).GetProperty("usaContabilidad").GetBoolean());
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/contabilidad/flujo")).StatusCode);
            using var adminBa = await LoginAdmin(factory, Ba);
            Assert.Equal(HttpStatusCode.NotFound, (await adminBa.GetAsync("/api/contabilidad/flujo")).StatusCode);
            // Guardar la sucursal sin mandar el flag no lo apaga.
            var body = await SucursalBody(admin, Sf, new());
            Assert.True((await admin.PutAsJsonAsync($"/api/sucursales/{Sf}", body)).IsSuccessStatusCode);
            Assert.True((await Sucursal(admin, Sf)).GetProperty("usaContabilidad").GetBoolean());
        });
    }

    [Fact]
    public async Task SinPermiso_403_YCadaAccionPideSuPermiso()
    {
        await WithDatabase("ContabPermisos", async factory =>
        {
            await SetFlag(factory, Sf, true);
            await SeedUsuario(factory, "sinmodulo", Sf, """{"caja":{"ver":true}}""");
            await SeedUsuario(factory, "lector", Sf, """{"contabilidad":{"ver":true}}""");
            await SeedUsuario(factory, "cargador", Sf, """{"contabilidad":{"ver":true,"crear":true,"editar":true}}""");
            using var sinModulo = await LoginUser(factory, "sinmodulo", "Test123!");
            using var lector = await LoginUser(factory, "lector", "Test123!");
            using var cargador = await LoginUser(factory, "cargador", "Test123!");

            Assert.Equal(HttpStatusCode.Forbidden, (await sinModulo.GetAsync("/api/contabilidad/flujo")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await lector.GetAsync("/api/contabilidad/flujo")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await lector.GetAsync("/api/contabilidad/formulas")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await lector.PostAsJsonAsync("/api/contabilidad/partidas", PartidaBody())).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await lector.GetAsync("/api/contabilidad/partidas/export")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await lector.PutAsJsonAsync("/api/contabilidad/config", new { minimoCajaArs = 1 })).StatusCode);

            var creada = await cargador.PostAsJsonAsync("/api/contabilidad/partidas", PartidaBody());
            Assert.Equal(HttpStatusCode.Created, creada.StatusCode);
            var id = (await creada.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            Assert.Equal(HttpStatusCode.Forbidden, (await cargador.DeleteAsync($"/api/contabilidad/partidas/{id}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cargador.GetAsync($"/api/contabilidad/partidas/{id}/candidatos-caja")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cargador.PostAsJsonAsync($"/api/contabilidad/partidas/{id}/conciliar", new { movimientoCajaId = id })).StatusCode);
        });
    }

    // ── Aislamiento ────────────────────────────────────────────────────────────
    [Fact]
    public async Task Aislamiento_UnaSucursalNoVeNiSumaLoDeOtra()
    {
        await WithDatabase("ContabAislamiento", async factory =>
        {
            await SetFlag(factory, Sf, true); await SetFlag(factory, Ba, true);
            using var sf = await LoginAdmin(factory, Sf);
            using var ba = await LoginAdmin(factory, Ba);
            var partidaBa = await CrearPartida(ba, RubroPartida.Impuesto, Hoy.AddDays(2), MonedaCaja.ARS, 5_000);
            await SeedMovimiento(factory, Ba, Hoy.AddDays(-2), TipoMovimiento.Ingreso, MonedaCaja.USD, 700);
            await SeedCuota(factory, Ba, Hoy.AddDays(3), 400);

            var flujo = await Flujo(sf, Hoy.AddDays(-5), Hoy.AddDays(10));
            Assert.All(Filas(flujo), f =>
            {
                Assert.Equal(0, f.GetProperty("ars").GetProperty("saldoFinal").GetDecimal());
                Assert.Equal(0, f.GetProperty("usd").GetProperty("saldoFinal").GetDecimal());
            });
            Assert.Equal(0, (await sf.GetFromJsonAsync<JsonElement>("/api/contabilidad/partidas")).GetProperty("total").GetInt32());
            Assert.Equal(HttpStatusCode.NotFound, (await sf.GetAsync($"/api/contabilidad/partidas/{partidaBa}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await sf.PutAsJsonAsync($"/api/contabilidad/partidas/{partidaBa}", PartidaBody())).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await sf.DeleteAsync($"/api/contabilidad/partidas/{partidaBa}")).StatusCode);
            Assert.Empty((await sf.GetFromJsonAsync<JsonElement>("/api/contabilidad/conceptos")).EnumerateArray());

            // Un usuario de San Francisco que intenta forzar Buenos Aires por encabezado sigue viendo lo suyo.
            await SeedUsuario(factory, "sfuser", Sf, """{"contabilidad":{"ver":true}}""");
            using var intruso = await LoginUser(factory, "sfuser", "Test123!", attemptedBranchOverride: Ba);
            Assert.Equal(0, (await intruso.GetFromJsonAsync<JsonElement>("/api/contabilidad/partidas")).GetProperty("total").GetInt32());

            // Vincular una venta o un movimiento de otra sucursal no se puede.
            var movBa = await SeedMovimiento(factory, Ba, Hoy, TipoMovimiento.Retiro, MonedaCaja.ARS, 5_000);
            var propia = await CrearPartida(sf, RubroPartida.Impuesto, Hoy, MonedaCaja.ARS, 5_000);
            Assert.Equal(HttpStatusCode.BadRequest, (await sf.PostAsJsonAsync($"/api/contabilidad/partidas/{propia}/conciliar", new { movimientoCajaId = movBa })).StatusCode);
            var cuotaBa = await SeedCuota(factory, Ba, Hoy, 100);
            Assert.Equal(HttpStatusCode.BadRequest, (await sf.PostAsJsonAsync("/api/contabilidad/partidas", PartidaBody(cuotaId: cuotaBa))).StatusCode);
        });
    }

    // ── Corte real / previsto ─────────────────────────────────────────────────
    [Fact]
    public async Task CorteEnHoy_PasadoReal_FuturoPrevisto_HoyAmbos_SinDuplicarNiContarAnuladas()
    {
        await WithDatabase("ContabCorte", async factory =>
        {
            await SetFlag(factory, Sf, true);
            using var admin = await LoginAdmin(factory, Sf);
            // Pasado: movimiento real y una partida pendiente del mismo día (vencida: no entra).
            await SeedMovimiento(factory, Sf, Hoy.AddDays(-2), TipoMovimiento.Retiro, MonedaCaja.USD, 100);
            await CrearPartida(admin, RubroPartida.OtroEgreso, Hoy.AddDays(-2), MonedaCaja.USD, 999);
            // Hoy: real hasta ahora + previsto pendiente.
            await SeedMovimiento(factory, Sf, Hoy, TipoMovimiento.Ingreso, MonedaCaja.USD, 1_000);
            await CrearPartida(admin, RubroPartida.Financiamiento, Hoy, MonedaCaja.USD, 300);
            // Hoy, conciliada con su movimiento: suma una sola vez (por Caja).
            var mov = await SeedMovimiento(factory, Sf, Hoy, TipoMovimiento.Retiro, MonedaCaja.USD, 250);
            var conciliada = await CrearPartida(admin, RubroPartida.Impuesto, Hoy, MonedaCaja.USD, 250);
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/api/contabilidad/partidas/{conciliada}/conciliar", new { movimientoCajaId = mov })).StatusCode);
            // Futuro: previsto, y una anulada que nunca suma.
            await CrearPartida(admin, RubroPartida.GastoImportacion, Hoy.AddDays(2), MonedaCaja.USD, 400);
            var anulada = await CrearPartida(admin, RubroPartida.GastoImportacion, Hoy.AddDays(2), MonedaCaja.USD, 5_000);
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/contabilidad/partidas/{anulada}/anular", null)).StatusCode);

            var flujo = await Flujo(admin, Hoy.AddDays(-3), Hoy.AddDays(3));
            var pasado = Fila(flujo, Hoy.AddDays(-2)).GetProperty("usd");
            Assert.Equal(-100, Celda(pasado, "OtrosMovimientosCaja")); Assert.Equal(0, Celda(pasado, "OtroEgreso")); // retiro manual: neto negativo
            Assert.True(Fila(flujo, Hoy.AddDays(-2)).GetProperty("esReal").GetBoolean());
            var hoy = Fila(flujo, Hoy);
            Assert.Equal("Hoy", hoy.GetProperty("tramo").GetString());
            Assert.Equal(1_000, Celda(hoy.GetProperty("usd"), "OtrosMovimientosCaja"));
            Assert.Equal(300, Celda(hoy.GetProperty("usd"), "Financiamiento"));
            Assert.Equal(250, Celda(hoy.GetProperty("usd"), "Impuesto")); // no 500
            Assert.Equal(-100 + 1_000 + 300 - 250, hoy.GetProperty("usd").GetProperty("saldoFinal").GetDecimal());
            var futuro = Fila(flujo, Hoy.AddDays(2)).GetProperty("usd");
            Assert.Equal(400, Celda(futuro, "GastoImportacion"));
            Assert.Equal(950 - 400, futuro.GetProperty("saldoFinal").GetDecimal());
            var vencido = flujo.GetProperty("resumen").GetProperty("usd").GetProperty("vencido");
            Assert.Equal(1, vencido.GetProperty("cantidad").GetInt32()); Assert.Equal(999, vencido.GetProperty("egresos").GetDecimal());

            // Con "incluir vencidos en hoy" la vencida suma en hoy.
            var con = await Flujo(admin, Hoy.AddDays(-3), Hoy.AddDays(3), incluirVencidos: true);
            Assert.Equal(999, Celda(Fila(con, Hoy).GetProperty("usd"), "OtroEgreso"));

            // El detalle de cada celda suma exactamente lo mismo que la celda.
            var detalle = await admin.GetFromJsonAsync<JsonElement>($"/api/contabilidad/flujo/detalle?fecha={Iso(Hoy)}&columna=Impuesto&moneda=USD");
            Assert.Equal(250, detalle.GetProperty("total").GetDecimal());
            var componente = Assert.Single(detalle.GetProperty("componentes").EnumerateArray());
            Assert.Equal("MovimientoCaja", componente.GetProperty("origen").GetString());
            Assert.Equal(conciliada, componente.GetProperty("partidaId").GetGuid());
            Assert.Equal("F-05", detalle.GetProperty("formula").GetProperty("id").GetString());
            var detalleVencido = await admin.GetFromJsonAsync<JsonElement>($"/api/contabilidad/flujo/detalle?fecha={Iso(Hoy)}&columna=OtroEgreso&moneda=USD&incluirVencidosEnHoy=true");
            Assert.Equal(999, detalleVencido.GetProperty("total").GetDecimal());
            Assert.True(detalleVencido.GetProperty("componentes")[0].GetProperty("vencido").GetBoolean());
        });
    }

    // ── Dos monedas ────────────────────────────────────────────────────────────
    [Fact]
    public async Task DosMonedas_NuncaSeMezclan_RegresionH1()
    {
        await WithDatabase("ContabMonedas", async factory =>
        {
            await SetFlag(factory, Sf, true);
            using var admin = await LoginAdmin(factory, Sf);
            var dia = Hoy.AddDays(5);
            await SeedMovimiento(factory, Sf, Hoy.AddDays(-10), TipoMovimiento.Ingreso, MonedaCaja.ARS, 1_000_000);
            await SeedMovimiento(factory, Sf, Hoy.AddDays(-10), TipoMovimiento.Ingreso, MonedaCaja.USD, 5_000);
            await CrearPartida(admin, RubroPartida.GastoOperativo, dia, MonedaCaja.ARS, 340_000, cotizacion: 1_250);
            await CrearPartida(admin, RubroPartida.GastoOperativo, dia, MonedaCaja.USD, 1_087.40m);

            var flujo = await Flujo(admin, Hoy, dia.AddDays(1));
            var fila = Fila(flujo, dia);
            Assert.Equal(340_000, Celda(fila.GetProperty("ars"), "GastoOperativo"));
            Assert.Equal(1_087.40m, Celda(fila.GetProperty("usd"), "GastoOperativo"));
            Assert.Equal(660_000, fila.GetProperty("ars").GetProperty("saldoFinal").GetDecimal());
            Assert.Equal(3_912.60m, fila.GetProperty("usd").GetProperty("saldoFinal").GetDecimal());
            Assert.Equal(1_000_000, flujo.GetProperty("resumen").GetProperty("ars").GetProperty("saldoInicial").GetDecimal());

            // Listado: totales por moneda y equivalente USD solo informativo.
            var lista = await admin.GetFromJsonAsync<JsonElement>("/api/contabilidad/partidas");
            Assert.Equal(340_000, lista.GetProperty("totales").GetProperty("ars").GetProperty("egresos").GetDecimal());
            Assert.Equal(1_087.40m, lista.GetProperty("totales").GetProperty("usd").GetProperty("egresos").GetDecimal());
            var ars = lista.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("moneda").GetString() == "ARS");
            Assert.Equal(272, ars.GetProperty("importeUsd").GetDecimal());
            Assert.Equal("Egreso", ars.GetProperty("tipo").GetString());
        });
    }

    // ── Saldos y estados ───────────────────────────────────────────────────────
    [Fact]
    public async Task Saldos_DesdeCaja_Acumulan_ConProyectadas_YEstadosPorMoneda()
    {
        await WithDatabase("ContabSaldos", async factory =>
        {
            await SetFlag(factory, Sf, true);
            using var admin = await LoginAdmin(factory, Sf);
            // Saldo inicial: movimientos anteriores a "desde".
            await SeedMovimiento(factory, Sf, Hoy.AddDays(-30), TipoMovimiento.Ingreso, MonedaCaja.ARS, 150_000);
            await SeedMovimiento(factory, Sf, Hoy.AddDays(-20), TipoMovimiento.Retiro, MonedaCaja.ARS, 50_000);
            await SeedMovimiento(factory, Sf, Hoy.AddDays(-20), TipoMovimiento.Ingreso, MonedaCaja.USD, 100);
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/contabilidad/config", new { minimoCajaArs = 90_000, minimoCajaUsd = (decimal?)null })).StatusCode);
            await CrearPartida(admin, RubroPartida.GastoOperativo, Hoy.AddDays(1), MonedaCaja.ARS, 20_000);
            await CrearPartida(admin, RubroPartida.VentaProyectada, Hoy.AddDays(1), MonedaCaja.ARS, 50_000);
            await CrearPartida(admin, RubroPartida.Impuesto, Hoy.AddDays(2), MonedaCaja.USD, 150);

            var flujo = await Flujo(admin, Hoy, Hoy.AddDays(3));
            var resumen = flujo.GetProperty("resumen");
            Assert.Equal(100_000, resumen.GetProperty("ars").GetProperty("saldoInicial").GetDecimal());
            Assert.Equal(100, resumen.GetProperty("usd").GetProperty("saldoInicial").GetDecimal());
            var d1 = Fila(flujo, Hoy.AddDays(1)).GetProperty("ars");
            Assert.Equal(80_000, d1.GetProperty("saldoFinal").GetDecimal());
            Assert.Equal("Minimo", d1.GetProperty("estado").GetString());
            Assert.Equal(130_000, d1.GetProperty("saldoConProyectadas").GetDecimal());
            Assert.Equal("Ok", d1.GetProperty("estadoConProyectadas").GetString());
            var d2 = Fila(flujo, Hoy.AddDays(2)).GetProperty("usd");
            Assert.Equal(-50, d2.GetProperty("saldoFinal").GetDecimal());
            Assert.Equal("SinCaja", d2.GetProperty("estado").GetString());
            Assert.Equal("Ok", Fila(flujo, Hoy).GetProperty("usd").GetProperty("estado").GetString()); // sin mínimo USD
            Assert.Equal(2, resumen.GetProperty("usd").GetProperty("diasSinCaja").GetInt32());
            Assert.Equal(-50, resumen.GetProperty("usd").GetProperty("saldoMinimo").GetDecimal());
            Assert.Equal(100_000, resumen.GetProperty("ars").GetProperty("saldoHoy").GetDecimal());
            Assert.Equal(20_000, resumen.GetProperty("ars").GetProperty("proximos7Dias").GetProperty("egresos").GetDecimal());
            Assert.Equal(50_000, resumen.GetProperty("ars").GetProperty("proximos7Dias").GetProperty("proyectadas").GetDecimal());
            // Todas las columnas de la respuesta traen una fórmula existente.
            Assert.All(flujo.GetProperty("columnas").EnumerateArray(),
                c => Assert.NotNull(FormulasContables.Buscar(c.GetProperty("formulaId").GetString()!)));
            // Validación del mínimo.
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/contabilidad/config", new { minimoCajaArs = -1 })).StatusCode);
        });
    }

    // ── Cuotas ─────────────────────────────────────────────────────────────────
    [Fact]
    public async Task Cuotas_PendienteEntra_PagadaOCanceladaNo_YLaPartidaReemplazaALaCuota()
    {
        await WithDatabase("ContabCuotas", async factory =>
        {
            await SetFlag(factory, Sf, true);
            using var admin = await LoginAdmin(factory, Sf);
            var dia = Hoy.AddDays(4);
            await SeedCuota(factory, Sf, dia, 800, pagado: 300, estado: EstadoCuota.PagadaParcial); // suma 500
            await SeedCuota(factory, Sf, dia, 700, pagado: 700, estado: EstadoCuota.Pagada);
            await SeedCuota(factory, Sf, dia, 900, ventaCancelada: true);
            var reemplazada = await SeedCuota(factory, Sf, dia, 1_000);
            Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/contabilidad/partidas",
                PartidaBody(RubroPartida.CobroVenta, dia, MonedaCaja.USD, 950, cuotaId: reemplazada))).StatusCode);
            await SeedCuota(factory, Sf, Hoy.AddDays(-3), 200); // vencida

            var flujo = await Flujo(admin, Hoy, dia);
            Assert.Equal(500 + 950, Celda(Fila(flujo, dia).GetProperty("usd"), "CobroVenta"));
            Assert.Equal(0, Celda(Fila(flujo, dia).GetProperty("ars"), "CobroVenta"));
            Assert.Equal(200, flujo.GetProperty("resumen").GetProperty("usd").GetProperty("vencido").GetProperty("ingresos").GetDecimal());
            var detalle = await admin.GetFromJsonAsync<JsonElement>($"/api/contabilidad/flujo/detalle?fecha={Iso(dia)}&columna=CobroVenta&moneda=USD");
            Assert.Equal(1_450, detalle.GetProperty("total").GetDecimal());
            Assert.Equal(["Cuota", "Partida"], detalle.GetProperty("componentes").EnumerateArray().Select(x => x.GetProperty("origen").GetString()).Order());
        });
    }

    // ── Transferencias ─────────────────────────────────────────────────────────
    [Fact]
    public async Task Transferencias_MismaMonedaSeNetea_DistintaMonedaMueveCadaPata()
    {
        await WithDatabase("ContabTransferencias", async factory =>
        {
            await SetFlag(factory, Sf, true);
            using var admin = await LoginAdmin(factory, Sf);
            var ayer = Hoy.AddDays(-1);
            var banco = await SeedCuenta(factory, Sf, "Banco pesos", MonedaCaja.ARS);
            var misma = Guid.NewGuid();
            await SeedMovimiento(factory, Sf, ayer, TipoMovimiento.Retiro, MonedaCaja.ARS, 30_000, m => m.TransferenciaCajaId = misma);
            await SeedMovimiento(factory, Sf, ayer, TipoMovimiento.Ingreso, MonedaCaja.ARS, 30_000, m => { m.TransferenciaCajaId = misma; m.CuentaCajaId = banco; });
            var cambio = Guid.NewGuid();
            await SeedMovimiento(factory, Sf, ayer, TipoMovimiento.Retiro, MonedaCaja.USD, 1_000, m => m.TransferenciaCajaId = cambio);
            await SeedMovimiento(factory, Sf, ayer, TipoMovimiento.Ingreso, MonedaCaja.ARS, 1_250_000, m => m.TransferenciaCajaId = cambio);

            var fila = Fila(await Flujo(admin, ayer, Hoy), ayer);
            Assert.Equal(1_250_000, Celda(fila.GetProperty("ars"), "CambioMonedaYTransferencias"));
            Assert.Equal(-1_000, Celda(fila.GetProperty("usd"), "CambioMonedaYTransferencias"));
            Assert.Equal(1_250_000, fila.GetProperty("ars").GetProperty("netoDia").GetDecimal());
            Assert.Equal(-1_000, fila.GetProperty("usd").GetProperty("netoDia").GetDecimal());
            Assert.Equal(1_000, fila.GetProperty("usd").GetProperty("totalEgresos").GetDecimal());
        });
    }

    // ── Conciliación ───────────────────────────────────────────────────────────
    [Fact]
    public async Task Conciliacion_MonedaYTipoCoherentes_UnMovimientoUnaPartida_YDesconciliar()
    {
        await WithDatabase("ContabConciliacion", async factory =>
        {
            await SetFlag(factory, Sf, true);
            using var admin = await LoginAdmin(factory, Sf);
            var partida = await CrearPartida(admin, RubroPartida.GastoOperativo, Hoy.AddDays(-1), MonedaCaja.ARS, 340_000);
            var retiroArs = await SeedMovimiento(factory, Sf, Hoy, TipoMovimiento.Retiro, MonedaCaja.ARS, 340_000);
            var retiroUsd = await SeedMovimiento(factory, Sf, Hoy, TipoMovimiento.Retiro, MonedaCaja.USD, 340_000);
            var ingresoArs = await SeedMovimiento(factory, Sf, Hoy, TipoMovimiento.Ingreso, MonedaCaja.ARS, 340_000);
            await SeedMovimiento(factory, Sf, Hoy.AddDays(-20), TipoMovimiento.Retiro, MonedaCaja.ARS, 340_000); // fuera de ±7 días

            var candidatos = (await admin.GetFromJsonAsync<JsonElement>($"/api/contabilidad/partidas/{partida}/candidatos-caja")).EnumerateArray().ToList();
            Assert.Equal([retiroArs], candidatos.Select(x => x.GetProperty("id").GetGuid()));

            await AssertConflict(admin.PostAsJsonAsync($"/api/contabilidad/partidas/{partida}/conciliar", new { movimientoCajaId = retiroUsd }));
            await AssertConflict(admin.PostAsJsonAsync($"/api/contabilidad/partidas/{partida}/conciliar", new { movimientoCajaId = ingresoArs }));
            var ok = await admin.PostAsJsonAsync($"/api/contabilidad/partidas/{partida}/conciliar", new { movimientoCajaId = retiroArs });
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            var conciliada = await ok.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Realizada", conciliada.GetProperty("estado").GetString());
            Assert.Equal(Iso(Hoy), conciliada.GetProperty("fechaReal").GetString());

            // Un movimiento no se vincula a dos partidas.
            var otra = await CrearPartida(admin, RubroPartida.GastoOperativo, Hoy, MonedaCaja.ARS, 340_000);
            await AssertConflict(admin.PostAsJsonAsync($"/api/contabilidad/partidas/{otra}/conciliar", new { movimientoCajaId = retiroArs }));
            Assert.Empty((await admin.GetFromJsonAsync<JsonElement>($"/api/contabilidad/partidas/{otra}/candidatos-caja")).EnumerateArray());

            // Realizada: no se cambia importe ni moneda, no se elimina; sí se editan los textos.
            await AssertConflict(admin.PutAsJsonAsync($"/api/contabilidad/partidas/{partida}", PartidaBody(RubroPartida.GastoOperativo, Hoy.AddDays(-1), MonedaCaja.ARS, 1)));
            await AssertConflict(admin.PutAsJsonAsync($"/api/contabilidad/partidas/{partida}", PartidaBody(RubroPartida.Financiamiento, Hoy.AddDays(-1), MonedaCaja.ARS, 340_000)));
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/contabilidad/partidas/{partida}", PartidaBody(RubroPartida.GastoOperativo, Hoy.AddDays(-1), MonedaCaja.ARS, 340_000, concepto: "Alquiler"))).StatusCode);
            await AssertConflict(admin.DeleteAsync($"/api/contabilidad/partidas/{partida}"));

            // Desconciliar vuelve a Pendiente y libera el movimiento.
            var des = await (await admin.PostAsync($"/api/contabilidad/partidas/{partida}/desconciliar", null)).Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Pendiente", des.GetProperty("estado").GetString());
            Assert.Equal(JsonValueKind.Null, des.GetProperty("movimientoCajaId").ValueKind);
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/api/contabilidad/partidas/{otra}/conciliar", new { movimientoCajaId = retiroArs })).StatusCode);

            // Anular una realizada la desvincula; una anulada no se edita ni se concilia; una pendiente se elimina.
            var anulada = await (await admin.PostAsync($"/api/contabilidad/partidas/{otra}/anular", null)).Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Anulada", anulada.GetProperty("estado").GetString());
            Assert.Equal(JsonValueKind.Null, anulada.GetProperty("movimientoCajaId").ValueKind);
            await AssertConflict(admin.PostAsJsonAsync($"/api/contabilidad/partidas/{otra}/conciliar", new { movimientoCajaId = retiroArs }));
            await AssertConflict(admin.PutAsJsonAsync($"/api/contabilidad/partidas/{otra}", PartidaBody()));
            Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/contabilidad/partidas/{partida}")).StatusCode);

            // Auditoría: altas, cambios y conciliaciones quedan en el módulo Contabilidad.
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var auditoria = await db.RegistrosAuditoria.Where(x => x.Modulo == "Contabilidad").ToListAsync();
            Assert.Contains(auditoria, x => x.Accion == "Creación" && x.Entidad == "Partida");
            Assert.Contains(auditoria, x => x.Accion == "Modificación" && x.DetalleJson.Contains("MovimientoCajaId"));
            Assert.Contains(auditoria, x => x.Accion == "Eliminación");
            Assert.All(auditoria, x => Assert.Equal(Sf, x.SucursalId));
        });
    }

    [Fact]
    public async Task Partidas_Validaciones_Filtros_Conceptos_YExport()
    {
        await WithDatabase("ContabPartidas", async factory =>
        {
            await SetFlag(factory, Sf, true);
            using var admin = await LoginAdmin(factory, Sf);
            var invalida = await admin.PostAsJsonAsync("/api/contabilidad/partidas", new { rubro = (string?)null, fecha = (string?)null, concepto = " ", moneda = (string?)null, importe = 0, cotizacion = -1 });
            Assert.Equal(HttpStatusCode.BadRequest, invalida.StatusCode);
            var errores = (await invalida.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
            foreach (var campo in new[] { "rubro", "fecha", "concepto", "moneda", "importe", "cotizacion" }) Assert.True(errores.TryGetProperty(campo, out _), campo);
            var inventado = await admin.PostAsJsonAsync("/api/contabilidad/partidas", new { rubro = "Inventado", fecha = Iso(Hoy), concepto = "x", moneda = "EUR", importe = 1 });
            Assert.Equal(HttpStatusCode.BadRequest, inventado.StatusCode);
            var erroresInventado = (await inventado.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
            Assert.True(erroresInventado.TryGetProperty("rubro", out _)); Assert.True(erroresInventado.TryGetProperty("moneda", out _));

            await CrearPartida(admin, RubroPartida.GastoImportacion, Hoy.AddDays(-2), MonedaCaja.USD, 100, concepto: "Flete");
            await CrearPartida(admin, RubroPartida.GastoImportacion, Hoy.AddDays(3), MonedaCaja.USD, 200, concepto: "Flete");
            await CrearPartida(admin, RubroPartida.GastoImportacion, Hoy.AddDays(3), MonedaCaja.ARS, 300, concepto: "Despachante");
            await CrearPartida(admin, RubroPartida.Impuesto, Hoy.AddDays(3), MonedaCaja.ARS, 400, concepto: "IIBB");

            Assert.Equal(["Flete", "Despachante"], (await admin.GetFromJsonAsync<JsonElement>("/api/contabilidad/conceptos?rubro=GastoImportacion")).EnumerateArray().Select(x => x.GetString()));
            var vencidas = await admin.GetFromJsonAsync<JsonElement>("/api/contabilidad/partidas?estado=Vencida");
            Assert.Equal(1, vencidas.GetProperty("total").GetInt32());
            Assert.True(vencidas.GetProperty("items")[0].GetProperty("vencida").GetBoolean());
            var filtrada = await admin.GetFromJsonAsync<JsonElement>("/api/contabilidad/partidas?rubro=GastoImportacion&moneda=USD&buscar=flet&orden=importe&desc=true");
            Assert.Equal([200m, 100m], filtrada.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("importe").GetDecimal()));
            Assert.Equal(300, filtrada.GetProperty("totales").GetProperty("usd").GetProperty("egresos").GetDecimal());
            var paginada = await admin.GetFromJsonAsync<JsonElement>("/api/contabilidad/partidas?page=2&pageSize=3");
            Assert.Single(paginada.GetProperty("items").EnumerateArray()); Assert.Equal(2, paginada.GetProperty("totalPages").GetInt32());
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/contabilidad/partidas?estado=Inventado")).StatusCode);

            var csv = await admin.GetAsync("/api/contabilidad/partidas/export?moneda=ARS");
            Assert.Equal(HttpStatusCode.OK, csv.StatusCode);
            var texto = Encoding.UTF8.GetString(await csv.Content.ReadAsByteArrayAsync());
            Assert.StartsWith("\uFEFFFecha;Rubro;", texto);
            Assert.Contains(";ARS;300,00;", texto); Assert.DoesNotContain(";USD;", texto);
        });
    }

    // ── Migración ──────────────────────────────────────────────────────────────
    private const string MigracionAnterior = "20261207185047_AddSeguimientoPresupuestos";

    [Fact]
    public async Task Migracion_EsAditiva_ArrancaSobreUnaBaseConDatos_YSeRevierte()
    {
        var master = SqlIntegrationEnvironment.ConnectionOrSkip(); if (master is null) return;
        var name = $"ContabMigracion_{Guid.NewGuid():N}";
        var connection = new NpgsqlConnectionStringBuilder(master) { Database = name }.ConnectionString;
        await CreateDatabase(master, name);
        try
        {
            await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(MigracionAnterior);
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO "Depositos" ("Id","Nombre","Activo","ControlaStock","CreatedAt") VALUES ('a0000000-0000-0000-0000-00000000000a','Depósito A',TRUE,TRUE,now());
                INSERT INTO "Sucursales" ("Id","Nombre","DepositoPropioId","Activo","UsaImportaciones","UsaCuentasCaja","UsaPedidos","UsaSeguimientoPresupuestos","CreatedAt") VALUES
                  ('b0000000-0000-0000-0000-00000000000a','Sucursal A','a0000000-0000-0000-0000-00000000000a',TRUE,TRUE,FALSE,FALSE,TRUE,now());
                INSERT INTO "CuentasCaja" ("Id","SucursalId","Nombre","Moneda","Tipo","Activa","EsPredeterminada","Orden","CreatedAt") VALUES
                  ('c0000000-0000-0000-0000-00000000000a','b0000000-0000-0000-0000-00000000000a','Efectivo pesos','ARS','Efectivo',TRUE,TRUE,1,now());
                INSERT INTO "MovimientosCaja" ("Id","SucursalId","Tipo","Fecha","Monto","MonedaCobro","ImporteMonedaCobro","Concepto","Usuario","CuentaCajaId","CreatedAt") VALUES
                  (gen_random_uuid(),'b0000000-0000-0000-0000-00000000000a','Ingreso',now(),10,'ARS',12500,'Inicial','t','c0000000-0000-0000-0000-00000000000a',now());
                """);

            await migrator.MigrateAsync();
            Assert.Equal(["false|true"], await Rows(connection, "SELECT \"UsaContabilidad\"::text || '|' || \"UsaSeguimientoPresupuestos\"::text FROM \"Sucursales\""));
            Assert.Equal(["12500.00"], await Rows(connection, "SELECT \"ImporteMonedaCobro\"::text FROM \"MovimientosCaja\""));
            Assert.Equal(["0|0"], await Rows(connection, "SELECT (SELECT count(*) FROM \"Partidas\")::text || '|' || (SELECT count(*) FROM \"SucursalesContabilidadConfig\")::text"));
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());

            await migrator.MigrateAsync(MigracionAnterior);
            Assert.Equal(["true"], await Rows(connection, "SELECT (to_regclass('\"Partidas\"') IS NULL)::text"));
            Assert.Equal(["1"], await Rows(connection, "SELECT count(*)::text FROM \"MovimientosCaja\""));
            await migrator.MigrateAsync();
        }
        finally { NpgsqlConnection.ClearAllPools(); await DropDatabase(master, name); }
    }

    /// <summary>El modelo de EF y las migraciones coinciden (no falta una migración por agregar).</summary>
    [Fact]
    public async Task Modelo_NoTieneCambiosSinMigrar()
    {
        var master = SqlIntegrationEnvironment.ConnectionOrSkip(); if (master is null) return;
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(master).Options);
        Assert.False(db.Database.HasPendingModelChanges());
    }

    // ── Helpers ────────────────────────────────────────────────────────────────
    private static object PartidaBody(RubroPartida rubro = RubroPartida.GastoOperativo, DateOnly? fecha = null, MonedaCaja moneda = MonedaCaja.ARS,
        decimal importe = 1_000, decimal? cotizacion = null, string concepto = "Concepto", Guid? cuotaId = null) =>
        new { rubro = rubro.ToString(), fecha = Iso(fecha ?? Hoy), concepto, moneda = moneda.ToString(), importe, cotizacion, cuotaId };

    private static async Task<Guid> CrearPartida(HttpClient client, RubroPartida rubro, DateOnly fecha, MonedaCaja moneda, decimal importe,
        decimal? cotizacion = null, string concepto = "Concepto")
    {
        var response = await client.PostAsJsonAsync("/api/contabilidad/partidas", PartidaBody(rubro, fecha, moneda, importe, cotizacion, concepto));
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement> Flujo(HttpClient client, DateOnly desde, DateOnly hasta, bool incluirVencidos = false)
    {
        var response = await client.GetAsync($"/api/contabilidad/flujo?desde={Iso(desde)}&hasta={Iso(hasta)}&incluirVencidosEnHoy={incluirVencidos.ToString().ToLowerInvariant()}");
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static IEnumerable<JsonElement> Filas(JsonElement flujo) => flujo.GetProperty("filas").EnumerateArray();
    private static JsonElement Fila(JsonElement flujo, DateOnly fecha) => Filas(flujo).Single(x => x.GetProperty("fecha").GetString() == Iso(fecha));
    private static decimal Celda(JsonElement moneda, string columna) => moneda.GetProperty("columnas").GetProperty(columna).GetProperty("importe").GetDecimal();

    private static async Task AssertConflict(Task<HttpResponseMessage> request)
    {
        var response = await request;
        Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private static async Task Activar(HttpClient admin, Guid sucursal, bool activo)
    {
        var response = await admin.PutAsJsonAsync($"/api/sucursales/{sucursal}", await SucursalBody(admin, sucursal, new() { ["usaContabilidad"] = activo }));
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private static async Task<JsonElement> Sucursal(HttpClient admin, Guid id) =>
        (await admin.GetFromJsonAsync<JsonElement>("/api/sucursales")).EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == id);

    private static async Task<Dictionary<string, object?>> SucursalBody(HttpClient admin, Guid id, Dictionary<string, object?> extra)
    {
        var s = await Sucursal(admin, id);
        var body = new Dictionary<string, object?>
        {
            ["nombre"] = s.GetProperty("nombre").GetString(), ["depositoPropioId"] = s.GetProperty("depositoPropioId").GetGuid(),
            ["activo"] = true, ["usaImportaciones"] = s.GetProperty("usaImportaciones").GetBoolean()
        };
        foreach (var (k, v) in extra) body[k] = v;
        return body;
    }

    private static async Task SetFlag(BranchApiFactory factory, Guid sucursal, bool valor)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Sucursales.Where(x => x.Id == sucursal).ExecuteUpdateAsync(s => s.SetProperty(x => x.UsaContabilidad, valor));
    }

    private static async Task<Guid> SeedCuenta(BranchApiFactory factory, Guid sucursal, string nombre, MonedaCaja moneda)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var cuenta = new CuentaCaja { SucursalId = sucursal, Nombre = nombre, Moneda = moneda, Tipo = TipoCuentaCaja.Banco, Activa = true, Orden = 10 };
        db.CuentasCaja.Add(cuenta);
        await db.SaveChangesAsync();
        return cuenta.Id;
    }

    /// <summary>Movimiento de Caja al mediodía (hora argentina) del día indicado, en la caja predeterminada de la moneda.</summary>
    private static async Task<Guid> SeedMovimiento(BranchApiFactory factory, Guid sucursal, DateOnly dia, TipoMovimiento tipo, MonedaCaja moneda,
        decimal importe, Action<MovimientoCaja>? extra = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var fecha = FlujoDiarioService.InicioDia(dia).AddHours(12);
        if (dia == Hoy && fecha > DateTimeOffset.UtcNow) fecha = DateTimeOffset.UtcNow.AddMinutes(-1);
        var m = new MovimientoCaja
        {
            SucursalId = sucursal, Tipo = tipo, Fecha = fecha, MonedaCobro = moneda, ImporteMonedaCobro = importe,
            Monto = moneda == MonedaCaja.USD ? importe : Math.Round(importe / 1_250m, 2), CotizacionAplicada = moneda == MonedaCaja.ARS ? 1_250m : null,
            Concepto = "Test", Usuario = "test"
        };
        extra?.Invoke(m);
        db.MovimientosCaja.Add(m);
        await db.SaveChangesAsync();
        return m.Id;
    }

    private static async Task<Guid> SeedCuota(BranchApiFactory factory, Guid sucursal, DateOnly vencimiento, decimal pactado,
        decimal pagado = 0, EstadoCuota estado = EstadoCuota.Pendiente, bool ventaCancelada = false)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var deposito = sucursal == Sf ? SeedData.SanFranciscoDepositoId : SeedData.BuenosAiresDepositoId;
        var cliente = NewClient(sucursal, "Contab"); db.Clientes.Add(cliente);
        var producto = NewProduct(deposito, "contab"); db.TiposCesped.Add(producto);
        var tax = await db.AlicuotasIva.FirstAsync();
        var venta = NewSale(sucursal, deposito, cliente.Id, producto.Id, tax.Id);
        venta.FormaPago = FormaPago.Cuotas; venta.Estado = ventaCancelada ? EstadoVenta.Cancelada : EstadoVenta.Confirmada;
        db.Ventas.Add(venta);
        var cuota = NewInstallment(sucursal, deposito, venta.Id, cliente.Id);
        cuota.FechaVencimiento = vencimiento; cuota.ImportePactado = pactado; cuota.ImportePagado = pagado; cuota.Estado = estado;
        db.Cuotas.Add(cuota);
        await db.SaveChangesAsync();
        return cuota.Id;
    }

    private static async Task SeedUsuario(BranchApiFactory factory, string nombre, Guid sucursal, string permisosJson)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<Usuario>>();
        var usuario = new Usuario
        {
            Nombre = nombre, NombreUsuario = nombre, Rol = "Usuario", Activo = true, DebeCambiarPassword = false,
            SucursalId = sucursal, PermisosJson = permisosJson
        };
        usuario.PasswordHash = hasher.HashPassword(usuario, "Test123!");
        db.Usuarios.Add(usuario);
        await db.SaveChangesAsync();
    }

    private static async Task<List<string>> Rows(string connection, string sql)
    {
        await using var conn = new NpgsqlConnection(connection); await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn); await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
        return rows;
    }

    private static async Task WithDatabase(string prefix, Func<BranchApiFactory, Task> test, IReadOnlyDictionary<string, string?>? settings = null)
    {
        var master = SqlIntegrationEnvironment.ConnectionOrSkip(); if (master is null) return;
        var name = $"{prefix}_{Guid.NewGuid():N}";
        var connection = new NpgsqlConnectionStringBuilder(master) { Database = name }.ConnectionString;
        await CreateDatabase(master, name);
        try
        {
            await using (var schema = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options))
                await schema.Database.EnsureCreatedAsync();
            await using var factory = new BranchApiFactory(connection, settings); _ = factory.CreateClient();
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
