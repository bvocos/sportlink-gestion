using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Api.Shared.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Api.Tests.BranchTestHost;

namespace Api.Tests;

/// <summary>
/// Contabilidad, Fase 3a: comisión de cobro, cambio de moneda (dos patas, conciliación solo con transferencias, unir),
/// conciliar con diferencia, saldo inicial de un rango futuro, CSV neutralizado y migración.
/// </summary>
public sealed partial class ContabilidadIntegrationTests
{
    // ── Comisión de cobro (F-21) ──────────────────────────────────────────────
    [Fact]
    public async Task Comision_SeGuardaEnElCobro_SeValida_SeSumaYSeVeEnElDetalle_SinCambiarElFlujo()
    {
        await WithDatabase("ContabComision", async factory =>
        {
            await SetFlag(factory, Sf, true);
            using var admin = await LoginAdmin(factory, Sf);
            var dia = Hoy.AddDays(3);
            var sinComision = await Flujo(admin, Hoy, Hoy.AddDays(10));

            var creada = await admin.PostAsJsonAsync("/api/contabilidad/partidas", Cuerpo(RubroPartida.CobroVenta, dia, MonedaCaja.USD, 850, importeVenta: 6_100, comision: 850));
            Assert.True(creada.StatusCode == HttpStatusCode.Created, await creada.Content.ReadAsStringAsync());
            var partida = await creada.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal((6_100m, 850m), (partida.GetProperty("importeVenta").GetDecimal(), partida.GetProperty("comision").GetDecimal()));

            // Validaciones: solo cobros, no negativa, no sin venta, no mayor que la venta.
            foreach (var (body, campo) in new[]
            {
                (Cuerpo(RubroPartida.GastoOperativo, dia, MonedaCaja.USD, 10, importeVenta: 100, comision: 10), "importeVenta"),
                (Cuerpo(RubroPartida.CobroVenta, dia, MonedaCaja.USD, 10, importeVenta: 100, comision: -1), "comision"),
                (Cuerpo(RubroPartida.CobroVenta, dia, MonedaCaja.USD, 10, comision: 5), "importeVenta"),
                (Cuerpo(RubroPartida.CobroVenta, dia, MonedaCaja.USD, 10, importeVenta: 100, comision: 101), "comision"),
            })
            {
                var r = await admin.PostAsJsonAsync("/api/contabilidad/partidas", body);
                Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
                Assert.True((await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors").TryGetProperty(campo, out _), await r.Content.ReadAsStringAsync());
            }

            await CrearPartida(admin, RubroPartida.CobroVenta, dia, MonedaCaja.USD, 300);
            var lista = await admin.GetFromJsonAsync<JsonElement>("/api/contabilidad/partidas");
            Assert.Equal(850, lista.GetProperty("totales").GetProperty("comisionesUsd").GetDecimal());
            Assert.Equal(1_150, lista.GetProperty("totales").GetProperty("usd").GetProperty("ingresos").GetDecimal());
            foreach (var desc in new[] { "true", "false" })
            {
                var ordenada = await admin.GetFromJsonAsync<JsonElement>($"/api/contabilidad/partidas?orden=comision&desc={desc}");
                Assert.Equal(850, ordenada.GetProperty("items")[0].GetProperty("comision").GetDecimal()); // las que no tienen, al final
            }

            // El flujo cuenta lo cobrado (850 + 300), nunca la comisión ni la venta.
            var fila = Fila(await Flujo(admin, Hoy, Hoy.AddDays(10)), dia);
            Assert.Equal(1_150, Celda(fila.GetProperty("usd"), "CobroVenta"));
            Assert.Equal(0, Celda(Fila(sinComision, dia).GetProperty("usd"), "CobroVenta"));
            var detalle = await admin.GetFromJsonAsync<JsonElement>($"/api/contabilidad/flujo/detalle?fecha={Iso(dia)}&columna=CobroVenta&moneda=USD");
            Assert.Equal(1_150, detalle.GetProperty("total").GetDecimal());
            var observaciones = detalle.GetProperty("componentes").EnumerateArray()
                .Select(x => x.TryGetProperty("observacion", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() : null).ToList();
            Assert.Contains(observaciones, o => o is not null && o.Contains("venta USD 6.100") && o.Contains("comisión USD 850"));
            Assert.Contains(null, observaciones);
        });
    }

    // ── Cambio de moneda (F-22) ───────────────────────────────────────────────
    [Fact]
    public async Task CambioDeMoneda_DosPatas_PrevistoFirmado_ConciliaSoloConTransferencias_YDesconciliarEsPorPata()
    {
        await WithDatabase("ContabCambio", async factory =>
        {
            await SetFlag(factory, Sf, true);
            using var admin = await LoginAdmin(factory, Sf);
            var dia = Hoy.AddDays(2);
            var creada = await admin.PostAsJsonAsync("/api/contabilidad/partidas/cambio-moneda", new
            {
                fecha = Iso(dia), monedaSale = "USD", importeSale = 14_000m, monedaEntra = "ARS", importeEntra = 22_050_000m
            });
            Assert.True(creada.StatusCode == HttpStatusCode.Created, await creada.Content.ReadAsStringAsync());
            var cambio = await creada.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(1_575m, cambio.GetProperty("cotizacion").GetDecimal());
            var grupo = cambio.GetProperty("grupoCambioId").GetGuid();
            var sale = cambio.GetProperty("sale"); var entra = cambio.GetProperty("entra");
            Assert.Equal(("CambioMoneda", "Egreso", "USD", 14_000m), (sale.GetProperty("rubro").GetString(), sale.GetProperty("tipo").GetString(), sale.GetProperty("moneda").GetString(), sale.GetProperty("importe").GetDecimal()));
            Assert.Equal(("CambioMoneda", "Ingreso", "ARS", 22_050_000m), (entra.GetProperty("rubro").GetString(), entra.GetProperty("tipo").GetString(), entra.GetProperty("moneda").GetString(), entra.GetProperty("importe").GetDecimal()));
            Assert.All(new[] { sale, entra }, p => Assert.Equal(grupo, p.GetProperty("grupoCambioId").GetGuid()));
            var idSale = sale.GetProperty("id").GetGuid(); var idEntra = entra.GetProperty("id").GetGuid();

            // Validaciones: misma moneda, cotización fuera de las reglas de Transferir, pata suelta por el alta normal.
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/contabilidad/partidas/cambio-moneda",
                new { fecha = Iso(dia), monedaSale = "USD", importeSale = 100m, monedaEntra = "USD", importeEntra = 100m })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/contabilidad/partidas/cambio-moneda",
                new { fecha = Iso(dia), monedaSale = "USD", importeSale = 0m, monedaEntra = "ARS", importeEntra = 100m })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/contabilidad/partidas", PartidaBody(RubroPartida.CambioMoneda, dia))).StatusCode);
            Assert.Equal(2, (await admin.GetFromJsonAsync<JsonElement>("/api/contabilidad/partidas")).GetProperty("total").GetInt32());

            // Previsto: cada pata en su moneda, con signo, en la columna de cambio y transferencias.
            var fila = Fila(await Flujo(admin, Hoy, Hoy.AddDays(5)), dia);
            Assert.Equal(22_050_000, Celda(fila.GetProperty("ars"), "CambioMonedaYTransferencias"));
            Assert.Equal(-14_000, Celda(fila.GetProperty("usd"), "CambioMonedaYTransferencias"));
            Assert.Equal(-14_000, fila.GetProperty("usd").GetProperty("netoDia").GetDecimal());
            var detalle = await admin.GetFromJsonAsync<JsonElement>($"/api/contabilidad/flujo/detalle?fecha={Iso(dia)}&columna=CambioMonedaYTransferencias&moneda=USD");
            Assert.Equal(-14_000, detalle.GetProperty("total").GetDecimal());
            Assert.Equal(grupo, detalle.GetProperty("componentes")[0].GetProperty("grupoCambioId").GetGuid());

            // Una pata no cambia importe ni moneda ni sale del rubro; una partida normal no entra al rubro.
            await AssertConflict(admin.PutAsJsonAsync($"/api/contabilidad/partidas/{idSale}", new { rubro = "CambioMoneda", fecha = Iso(dia), concepto = "Cambio", moneda = "USD", importe = 13_000m }));
            await AssertConflict(admin.PutAsJsonAsync($"/api/contabilidad/partidas/{idSale}", PartidaBody(RubroPartida.GastoOperativo, dia, MonedaCaja.USD, 14_000)));
            var normal = await CrearPartida(admin, RubroPartida.GastoOperativo, dia, MonedaCaja.USD, 14_000);
            await AssertConflict(admin.PutAsJsonAsync($"/api/contabilidad/partidas/{normal}", PartidaBody(RubroPartida.CambioMoneda, dia, MonedaCaja.USD, 14_000)));
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/contabilidad/partidas/{idSale}",
                new { rubro = "CambioMoneda", fecha = Iso(dia), concepto = "Cambio en la cueva", moneda = "USD", importe = 14_000m })).StatusCode);

            // Caja: un cambio real (Transferir USD → ARS) y un retiro común del mismo importe.
            var transferencia = Guid.NewGuid();
            var retiroTransf = await SeedMovimiento(factory, Sf, Hoy, TipoMovimiento.Retiro, MonedaCaja.USD, 14_000, m => m.TransferenciaCajaId = transferencia);
            var ingresoTransf = await SeedMovimiento(factory, Sf, Hoy, TipoMovimiento.Ingreso, MonedaCaja.ARS, 22_050_000, m => m.TransferenciaCajaId = transferencia);
            var retiroComun = await SeedMovimiento(factory, Sf, Hoy, TipoMovimiento.Retiro, MonedaCaja.USD, 14_000);
            var realAntes = Fila(await Flujo(admin, Hoy, Hoy), Hoy);

            async Task<List<Guid>> Candidatos(Guid partida) =>
                (await admin.GetFromJsonAsync<JsonElement>($"/api/contabilidad/partidas/{partida}/candidatos-caja")).EnumerateArray().Select(x => x.GetProperty("id").GetGuid()).ToList();
            Assert.Equal([retiroTransf], await Candidatos(idSale));
            Assert.Equal([ingresoTransf], await Candidatos(idEntra));
            Assert.Equal([retiroComun], await Candidatos(normal));

            await AssertConflict(admin.PostAsJsonAsync($"/api/contabilidad/partidas/{normal}/conciliar", new { movimientoCajaId = retiroTransf }));
            await AssertConflict(admin.PostAsJsonAsync($"/api/contabilidad/partidas/{idSale}/conciliar", new { movimientoCajaId = retiroComun }));
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/api/contabilidad/partidas/{idSale}/conciliar", new { movimientoCajaId = retiroTransf })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/api/contabilidad/partidas/{idEntra}/conciliar", new { movimientoCajaId = ingresoTransf })).StatusCode);

            // Conciliadas, el previsto del día del cambio queda en cero y el real de hoy no cambia.
            var conciliadas = await Flujo(admin, Hoy, Hoy.AddDays(5));
            Assert.Equal(0, Celda(Fila(conciliadas, dia).GetProperty("usd"), "CambioMonedaYTransferencias"));
            Assert.Equal(0, Celda(Fila(conciliadas, dia).GetProperty("ars"), "CambioMonedaYTransferencias"));
            var realDespues = Fila(conciliadas, Hoy);
            Assert.Equal(Celda(realAntes.GetProperty("usd"), "CambioMonedaYTransferencias"), Celda(realDespues.GetProperty("usd"), "CambioMonedaYTransferencias"));
            Assert.Equal(Celda(realAntes.GetProperty("ars"), "CambioMonedaYTransferencias"), Celda(realDespues.GetProperty("ars"), "CambioMonedaYTransferencias"));
            Assert.Equal(-14_000, Celda(realDespues.GetProperty("usd"), "CambioMonedaYTransferencias"));

            // Desconciliar una pata no toca la otra.
            var des = await (await admin.PostAsync($"/api/contabilidad/partidas/{idSale}/desconciliar", null)).Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Pendiente", des.GetProperty("estado").GetString());
            var otra = await admin.GetFromJsonAsync<JsonElement>($"/api/contabilidad/partidas/{idEntra}");
            Assert.Equal(("Realizada", ingresoTransf), (otra.GetProperty("estado").GetString(), otra.GetProperty("movimientoCajaId").GetGuid()));
            Assert.Equal(-14_000, Celda(Fila(await Flujo(admin, Hoy, Hoy.AddDays(5)), dia).GetProperty("usd"), "CambioMonedaYTransferencias"));

            // Caja intacta: los tres movimientos siguen ahí, sin cambios.
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(3, await db.MovimientosCaja.IgnoreQueryFilters().CountAsync());
        });
    }

    [Fact]
    public async Task UnirComoCambio_DosPendientesDeMonedaYSentidoOpuestos_ValidaYNoCruzaSucursales()
    {
        await WithDatabase("ContabUnir", async factory =>
        {
            await SetFlag(factory, Sf, true); await SetFlag(factory, Ba, true);
            using var admin = await LoginAdmin(factory, Sf);
            using var ba = await LoginAdmin(factory, Ba);
            var dia = Hoy.AddDays(4);
            var ingresoArs = await CrearPartida(admin, RubroPartida.Financiamiento, dia, MonedaCaja.ARS, 1_250_000);
            var cobro = await admin.PostAsJsonAsync("/api/contabilidad/partidas", Cuerpo(RubroPartida.CobroVenta, dia, MonedaCaja.USD, 900, importeVenta: 1_000, comision: 100));
            var cobroId = (await cobro.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            var egresoUsd = await CrearPartida(admin, RubroPartida.SalidaBancaria, dia, MonedaCaja.USD, 1_000);
            var otroArs = await CrearPartida(admin, RubroPartida.GastoOperativo, dia, MonedaCaja.ARS, 5_000);
            var deBa = await CrearPartida(ba, RubroPartida.SalidaBancaria, dia, MonedaCaja.USD, 1_000);

            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/contabilidad/partidas/unir-cambio", new { partidaIds = new[] { ingresoArs } })).StatusCode);
            await AssertConflict(admin.PostAsJsonAsync("/api/contabilidad/partidas/unir-cambio", new { partidaIds = new[] { ingresoArs, otroArs } }));   // misma moneda
            await AssertConflict(admin.PostAsJsonAsync("/api/contabilidad/partidas/unir-cambio", new { partidaIds = new[] { otroArs, egresoUsd } }));    // mismo sentido
            Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("/api/contabilidad/partidas/unir-cambio", new { partidaIds = new[] { ingresoArs, deBa } })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await ba.PostAsJsonAsync("/api/contabilidad/partidas/unir-cambio", new { partidaIds = new[] { ingresoArs, egresoUsd } })).StatusCode);

            var unida = await admin.PostAsJsonAsync("/api/contabilidad/partidas/unir-cambio", new { partidaIds = new[] { ingresoArs, egresoUsd } });
            Assert.True(unida.StatusCode == HttpStatusCode.OK, await unida.Content.ReadAsStringAsync());
            var r = await unida.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(1_250m, r.GetProperty("cotizacion").GetDecimal());
            var patas = r.GetProperty("partidas").EnumerateArray().ToList();
            Assert.All(patas, p => Assert.Equal(("CambioMoneda", r.GetProperty("grupoCambioId").GetGuid()), (p.GetProperty("rubro").GetString(), p.GetProperty("grupoCambioId").GetGuid())));
            Assert.Equal(["Egreso", "Ingreso"], patas.Select(p => p.GetProperty("tipo").GetString()).Order());

            // Ya unidas no se vuelven a unir; un cobro con comisión pierde la comisión al unirse.
            await AssertConflict(admin.PostAsJsonAsync("/api/contabilidad/partidas/unir-cambio", new { partidaIds = new[] { ingresoArs, cobroId } }));
            var egresoArs = await CrearPartida(admin, RubroPartida.GastoOperativo, dia, MonedaCaja.ARS, 1_125_000);
            var conCobro = await (await admin.PostAsJsonAsync("/api/contabilidad/partidas/unir-cambio", new { partidaIds = new[] { egresoArs, cobroId } })).Content.ReadFromJsonAsync<JsonElement>();
            var cobroUnido = conCobro.GetProperty("partidas").EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == cobroId);
            Assert.Equal(JsonValueKind.Null, cobroUnido.GetProperty("comision").ValueKind);
            Assert.Equal(JsonValueKind.Null, cobroUnido.GetProperty("importeVenta").ValueKind);

            // La de Buenos Aires sigue igual y la auditoría queda en San Francisco.
            Assert.Equal("SalidaBancaria", (await ba.GetFromJsonAsync<JsonElement>($"/api/contabilidad/partidas/{deBa}")).GetProperty("rubro").GetString());
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var auditoria = await db.RegistrosAuditoria.Where(x => x.Accion == "Unir como cambio de moneda").ToListAsync();
            Assert.Equal(2, auditoria.Count);
            Assert.All(auditoria, x => Assert.Equal(Sf, x.SucursalId));
        });
    }

    // ── Conciliar con diferencia (F-15) ───────────────────────────────────────
    [Fact]
    public async Task Conciliar_ExigeImportesIguales_SalvoConDiferenciaExplicita_QueQuedaEnNotaYAuditoria()
    {
        await WithDatabase("ContabDiferencia", async factory =>
        {
            await SetFlag(factory, Sf, true);
            using var admin = await LoginAdmin(factory, Sf);
            var partida = await CrearPartida(admin, RubroPartida.GastoOperativo, Hoy, MonedaCaja.ARS, 1_000);
            var distinto = await SeedMovimiento(factory, Sf, Hoy, TipoMovimiento.Retiro, MonedaCaja.ARS, 950);
            var centavo = await SeedMovimiento(factory, Sf, Hoy, TipoMovimiento.Retiro, MonedaCaja.ARS, 1_000.01m);

            Assert.Equal([centavo], (await admin.GetFromJsonAsync<JsonElement>($"/api/contabilidad/partidas/{partida}/candidatos-caja")).EnumerateArray().Select(x => x.GetProperty("id").GetGuid()));
            var todos = (await admin.GetFromJsonAsync<JsonElement>($"/api/contabilidad/partidas/{partida}/candidatos-caja?conDiferencia=true")).EnumerateArray().ToList();
            Assert.Equal([centavo, distinto], todos.Select(x => x.GetProperty("id").GetGuid()));
            Assert.Equal(-50m, todos[1].GetProperty("diferencia").GetDecimal());

            var rechazo = await admin.PostAsJsonAsync($"/api/contabilidad/partidas/{partida}/conciliar", new { movimientoCajaId = distinto });
            Assert.Equal(HttpStatusCode.Conflict, rechazo.StatusCode);
            Assert.Contains("Conciliar con diferencia", await rechazo.Content.ReadAsStringAsync());

            var ok = await admin.PostAsJsonAsync($"/api/contabilidad/partidas/{partida}/conciliar", new { movimientoCajaId = distinto, permitirDiferencia = true });
            Assert.True(ok.StatusCode == HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
            var conciliada = await ok.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Realizada", conciliada.GetProperty("estado").GetString());
            Assert.Contains("Conciliada con diferencia de ARS -50,00", conciliada.GetProperty("nota").GetString());
            Assert.Equal(1_000, conciliada.GetProperty("importe").GetDecimal());

            // Con un centavo de diferencia concilia sin pedir nada y sin nota.
            var otra = await CrearPartida(admin, RubroPartida.GastoOperativo, Hoy, MonedaCaja.ARS, 1_000);
            var tolerada = await (await admin.PostAsJsonAsync($"/api/contabilidad/partidas/{otra}/conciliar", new { movimientoCajaId = centavo })).Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Realizada", tolerada.GetProperty("estado").GetString());
            Assert.Equal(JsonValueKind.Null, tolerada.GetProperty("nota").ValueKind);

            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var auditoria = Assert.Single(await db.RegistrosAuditoria.Where(x => x.Accion == "Conciliar con diferencia").ToListAsync());
            Assert.Equal(Sf, auditoria.SucursalId);
            Assert.Contains("950", auditoria.DetalleJson);
        });
    }

    // ── Saldo inicial de un rango futuro (F-13) ───────────────────────────────
    [Fact]
    public async Task RangoFuturo_SaldoInicialEsCajaMasPrevistoHastaDesde_ConLaMismaReglaDeVencidos()
    {
        await WithDatabase("ContabRangoFuturo", async factory =>
        {
            await SetFlag(factory, Sf, true);
            using var admin = await LoginAdmin(factory, Sf);
            await SeedMovimiento(factory, Sf, Hoy.AddDays(-1), TipoMovimiento.Ingreso, MonedaCaja.USD, 10_000);
            await CrearPartida(admin, RubroPartida.CobroVenta, Hoy.AddDays(3), MonedaCaja.USD, 500);
            await CrearPartida(admin, RubroPartida.GastoOperativo, Hoy.AddDays(5), MonedaCaja.USD, 200);
            await CrearPartida(admin, RubroPartida.CobroVenta, Hoy.AddDays(-2), MonedaCaja.USD, 300);   // vencida
            await CrearPartida(admin, RubroPartida.GastoOperativo, Hoy.AddDays(12), MonedaCaja.USD, 50); // dentro del rango
            var desde = Hoy.AddDays(10); var hasta = Hoy.AddDays(20);

            var sinVencidos = await Flujo(admin, desde, hasta);
            Assert.Equal(Iso(desde), Filas(sinVencidos).First().GetProperty("fecha").GetString());
            Assert.Equal(11, Filas(sinVencidos).Count());
            Assert.Equal(10_300, sinVencidos.GetProperty("resumen").GetProperty("usd").GetProperty("saldoInicial").GetDecimal());
            Assert.Equal(10_250, Fila(sinVencidos, Hoy.AddDays(12)).GetProperty("usd").GetProperty("saldoFinal").GetDecimal());

            var conVencidos = await Flujo(admin, desde, hasta, incluirVencidos: true);
            Assert.Equal(10_600, conVencidos.GetProperty("resumen").GetProperty("usd").GetProperty("saldoInicial").GetDecimal());

            // El mismo día visto desde hoy da el mismo saldo: el rango futuro solo recorta la vista.
            var desdeHoy = await Flujo(admin, Hoy, hasta);
            Assert.Equal(Fila(desdeHoy, Hoy.AddDays(12)).GetProperty("usd").GetProperty("saldoFinal").GetDecimal(),
                Fila(sinVencidos, Hoy.AddDays(12)).GetProperty("usd").GetProperty("saldoFinal").GetDecimal());
        });
    }

    // ── CSV de partidas neutralizado ──────────────────────────────────────────
    [Fact]
    public async Task ExportCsv_NeutralizaFormulas_EIncluyeVentaYComision()
    {
        await WithDatabase("ContabCsvSeguro", async factory =>
        {
            await SetFlag(factory, Sf, true);
            using var admin = await LoginAdmin(factory, Sf);
            await CrearPartida(admin, RubroPartida.GastoOperativo, Hoy, MonedaCaja.ARS, 100, concepto: "=HYPERLINK(\"http://x\")");
            await CrearPartida(admin, RubroPartida.GastoOperativo, Hoy, MonedaCaja.ARS, 200, concepto: "@SUM(A1)");
            Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/contabilidad/partidas",
                Cuerpo(RubroPartida.CobroVenta, Hoy.AddDays(2), MonedaCaja.USD, 850, importeVenta: 6_100, comision: 850, concepto: "-cobro"))).StatusCode);

            var texto = Encoding.UTF8.GetString(await (await admin.GetAsync("/api/contabilidad/partidas/export")).Content.ReadAsByteArrayAsync());
            Assert.Contains("Importe de venta (USD);Comisión (USD)", texto);
            Assert.Contains("\"'=HYPERLINK(\"\"http://x\"\")\"", texto);
            Assert.Contains("\"'@SUM(A1)\"", texto);
            Assert.Contains("\"'-cobro\"", texto);
            Assert.DoesNotContain(";\"=", texto); Assert.DoesNotContain(";\"@", texto);
            Assert.Contains(";6.100,00;850,00\r\n", texto);
        });
    }

    // ── Migración Fase 3a ─────────────────────────────────────────────────────
    private const string MigracionContabilidad = "20261221193553_AddContabilidad";

    [Fact]
    public async Task MigracionFase3a_AgregaColumnasNulas_SobreUnaBaseConPartidas_YSeRevierte()
    {
        var master = SqlIntegrationEnvironment.ConnectionOrSkip(); if (master is null) return;
        var name = $"ContabMigracion3a_{Guid.NewGuid():N}";
        var connection = new NpgsqlConnectionStringBuilder(master) { Database = name }.ConnectionString;
        await CreateDatabase(master, name);
        try
        {
            await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(MigracionContabilidad);
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO "Depositos" ("Id","Nombre","Activo","ControlaStock","CreatedAt") VALUES ('a0000000-0000-0000-0000-00000000000a','Depósito A',TRUE,TRUE,now());
                INSERT INTO "Sucursales" ("Id","Nombre","DepositoPropioId","Activo","UsaImportaciones","UsaCuentasCaja","UsaPedidos","UsaSeguimientoPresupuestos","UsaContabilidad","CreatedAt") VALUES
                  ('b0000000-0000-0000-0000-00000000000a','Sucursal A','a0000000-0000-0000-0000-00000000000a',TRUE,TRUE,FALSE,FALSE,TRUE,TRUE,now());
                INSERT INTO "Partidas" ("Id","SucursalId","Rubro","Tipo","Fecha","Concepto","Moneda","Importe","Estado","CreatedAt") VALUES
                  (gen_random_uuid(),'b0000000-0000-0000-0000-00000000000a','CobroVenta','Ingreso','2026-12-30','Cobro','USD',850,'Pendiente',now());
                """);

            await migrator.MigrateAsync();
            Assert.Equal(["true|true|true|850.00"], await Rows(connection,
                "SELECT (\"ImporteVenta\" IS NULL)::text || '|' || (\"Comision\" IS NULL)::text || '|' || (\"GrupoCambioId\" IS NULL)::text || '|' || \"Importe\"::text FROM \"Partidas\""));
            Assert.Equal(["IX_Partidas_GrupoCambioId"], await Rows(connection, "SELECT indexname::text FROM pg_indexes WHERE tablename = 'Partidas' AND indexname = 'IX_Partidas_GrupoCambioId'"));
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());

            await migrator.MigrateAsync(MigracionContabilidad);
            Assert.Equal(["0"], await Rows(connection,
                "SELECT count(*)::text FROM information_schema.columns WHERE table_name = 'Partidas' AND column_name IN ('ImporteVenta','Comision','GrupoCambioId')"));
            Assert.Equal(["1"], await Rows(connection, "SELECT count(*)::text FROM \"Partidas\""));
            await migrator.MigrateAsync();
            Assert.Equal(["3"], await Rows(connection,
                "SELECT count(*)::text FROM information_schema.columns WHERE table_name = 'Partidas' AND column_name IN ('ImporteVenta','Comision','GrupoCambioId')"));
        }
        finally { NpgsqlConnection.ClearAllPools(); await DropDatabase(master, name); }
    }

    private static Dictionary<string, object?> Cuerpo(RubroPartida rubro, DateOnly fecha, MonedaCaja moneda, decimal importe,
        decimal? importeVenta = null, decimal? comision = null, string concepto = "Concepto") => new()
    {
        ["rubro"] = rubro.ToString(), ["fecha"] = Iso(fecha), ["concepto"] = concepto, ["moneda"] = moneda.ToString(), ["importe"] = importe,
        ["importeVenta"] = importeVenta, ["comision"] = comision
    };
}
