using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Api.Features.Contabilidad;
using Api.Features.Gastos;
using Api.Shared.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Api.Tests.BranchTestHost;

namespace Api.Tests;

/// <summary>
/// Contabilidad, Fase 3b: registros fuera de Caja (F-19), "Registrar en Caja", Gastos → Partidas, bloqueo de Gastos con
/// Contabilidad activa y migración de la columna FueraDeCaja.
/// </summary>
public sealed partial class ContabilidadIntegrationTests
{
    private static readonly Dictionary<string, string?> MigracionEncendida = new() { [MigracionGastos.ClaveConfiguracion] = "true" };

    // ── Registros fuera de Caja (F-19) ────────────────────────────────────────
    [Fact]
    public async Task RegistrosFueraDeCaja_NoEntranAlFlujo_NiAVencidos_SeFiltranYSumanAparte()
    {
        await WithDatabase("ContabRegistros", async factory =>
        {
            await SetFlag(factory, Sf, true);
            using var admin = await LoginAdmin(factory, Sf);
            await SeedMovimiento(factory, Sf, Hoy.AddDays(-1), TipoMovimiento.Ingreso, MonedaCaja.USD, 5_000);
            var pendiente = await CrearPartida(admin, RubroPartida.GastoOperativo, Hoy.AddDays(-3), MonedaCaja.USD, 100); // vencida
            await CrearPartida(admin, RubroPartida.GastoOperativo, Hoy.AddDays(2), MonedaCaja.USD, 40);
            var desde = Hoy.AddDays(-5); var hasta = Hoy.AddDays(5);
            var antes = await Flujo(admin, desde, hasta, incluirVencidos: true);
            var antesSinVencidos = await Flujo(admin, desde, hasta);
            Assert.Equal(0, antes.GetProperty("registrosFueraDeCaja").GetProperty("cantidad").GetInt32());

            var vencido = await SeedRegistro(factory, Sf, Hoy.AddDays(-3), MonedaCaja.USD, 300);
            var futuro = await SeedRegistro(factory, Sf, Hoy.AddDays(2), MonedaCaja.USD, 50);
            await SeedRegistro(factory, Sf, Hoy, MonedaCaja.ARS, 70_000);
            await SeedRegistro(factory, Sf, Hoy.AddDays(-40), MonedaCaja.USD, 999); // fuera del rango del flujo

            // El flujo (real, previsto, vencidos y saldos) queda idéntico; solo aparece el contador aparte.
            var despues = await Flujo(admin, desde, hasta, incluirVencidos: true);
            Assert.Equal(antes.GetProperty("filas").GetRawText(), despues.GetProperty("filas").GetRawText());
            Assert.Equal(antes.GetProperty("resumen").GetRawText(), despues.GetProperty("resumen").GetRawText());
            Assert.Equal(antesSinVencidos.GetProperty("filas").GetRawText(), (await Flujo(admin, desde, hasta)).GetProperty("filas").GetRawText());
            var contador = despues.GetProperty("registrosFueraDeCaja");
            Assert.Equal((3, 350m, 70_000m, "F-19"), (contador.GetProperty("cantidad").GetInt32(), contador.GetProperty("usd").GetDecimal(),
                contador.GetProperty("ars").GetDecimal(), contador.GetProperty("formulaId").GetString()));
            Assert.False(despues.TryGetProperty("gastosRegistrados", out _));

            // El detalle de la celda no los incluye.
            var detalle = await admin.GetFromJsonAsync<JsonElement>($"/api/contabilidad/flujo/detalle?fecha={Iso(Hoy.AddDays(2))}&columna=GastoOperativo&moneda=USD");
            Assert.Equal(40, detalle.GetProperty("total").GetDecimal());
            Assert.DoesNotContain(detalle.GetProperty("componentes").EnumerateArray(), c => c.TryGetProperty("id", out var id) && id.GetGuid() == futuro);

            // Lista: marca, filtro, vencidas sin registros y totales aparte.
            var registro = await admin.GetFromJsonAsync<JsonElement>($"/api/contabilidad/partidas/{vencido}");
            Assert.Equal(("Realizada", true, false), (registro.GetProperty("estado").GetString(), registro.GetProperty("fueraDeCaja").GetBoolean(), registro.GetProperty("vencida").GetBoolean()));
            var solo = await admin.GetFromJsonAsync<JsonElement>("/api/contabilidad/partidas?fueraDeCaja=true");
            Assert.Equal(4, solo.GetProperty("total").GetInt32());
            var sin = await admin.GetFromJsonAsync<JsonElement>("/api/contabilidad/partidas?fueraDeCaja=false");
            Assert.Equal(2, sin.GetProperty("total").GetInt32());
            var vencidas = await admin.GetFromJsonAsync<JsonElement>("/api/contabilidad/partidas?estado=Vencida");
            Assert.Equal([pendiente], vencidas.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetGuid()));
            var todas = await admin.GetFromJsonAsync<JsonElement>("/api/contabilidad/partidas");
            var totales = todas.GetProperty("totales");
            Assert.Equal(140, totales.GetProperty("usd").GetProperty("egresos").GetDecimal());
            Assert.Equal(0, totales.GetProperty("ars").GetProperty("egresos").GetDecimal());
            Assert.Equal((1_349m, 3), (totales.GetProperty("fueraDeCaja").GetProperty("usd").GetProperty("egresos").GetDecimal(),
                totales.GetProperty("fueraDeCaja").GetProperty("usd").GetProperty("cantidad").GetInt32()));
            Assert.Equal(70_000, totales.GetProperty("fueraDeCaja").GetProperty("ars").GetProperty("egresos").GetDecimal());

            // CSV: el estado lo dice, sin columnas nuevas.
            var csv = Encoding.UTF8.GetString(await (await admin.GetAsync("/api/contabilidad/partidas/export?fueraDeCaja=true")).Content.ReadAsByteArrayAsync());
            Assert.Equal(4, csv.Split("Realizada (fuera de Caja)").Length - 1);

            // Editar: concepto, nota, fecha e importe, con auditoría del cambio de importe; sigue siendo un registro.
            var editado = await admin.PutAsJsonAsync($"/api/contabilidad/partidas/{vencido}", new
            {
                rubro = "GastoOperativo", fecha = Iso(Hoy.AddDays(-4)), concepto = "Combustible", moneda = "USD", importe = 310m, nota = "Ticket"
            });
            Assert.True(editado.StatusCode == HttpStatusCode.OK, await editado.Content.ReadAsStringAsync());
            var e = await editado.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(("Realizada", true, 310m, "Ticket"), (e.GetProperty("estado").GetString(), e.GetProperty("fueraDeCaja").GetBoolean(),
                e.GetProperty("importe").GetDecimal(), e.GetProperty("nota").GetString()));

            // Conciliar con un movimiento que existe: deja de ser un registro y pasa al real.
            var retiro = await SeedMovimiento(factory, Sf, Hoy.AddDays(-4), TipoMovimiento.Retiro, MonedaCaja.USD, 310);
            var conciliada = await admin.PostAsJsonAsync($"/api/contabilidad/partidas/{vencido}/conciliar", new { movimientoCajaId = retiro });
            Assert.True(conciliada.StatusCode == HttpStatusCode.OK, await conciliada.Content.ReadAsStringAsync());
            var c = await conciliada.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(("Realizada", false), (c.GetProperty("estado").GetString(), c.GetProperty("fueraDeCaja").GetBoolean()));
            Assert.Equal(2, (await Flujo(admin, desde, hasta)).GetProperty("registrosFueraDeCaja").GetProperty("cantidad").GetInt32());

            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False((await db.Partidas.IgnoreQueryFilters().SingleAsync(p => p.Id == vencido)).FueraDeCaja);
            var auditoria = Assert.Single(await db.RegistrosAuditoria.Where(x => x.Accion == "Corregir importe de un registro fuera de Caja").ToListAsync());
            Assert.Contains("300", auditoria.DetalleJson); Assert.Contains("310", auditoria.DetalleJson);
        });
    }

    // ── Registrar en Caja ─────────────────────────────────────────────────────
    [Fact]
    public async Task RegistrarEnCaja_IngresoYEgreso_CreaElMovimientoYConcilia_ElSaldoCambiaExactoYNadaMasCambia()
    {
        await WithDatabase("ContabRegistrarCaja", async factory =>
        {
            await SetFlag(factory, Sf, true);
            using var admin = await LoginAdmin(factory, Sf);
            var cobro = await CrearPartida(admin, RubroPartida.CobroVenta, Hoy.AddDays(5), MonedaCaja.USD, 1_200, concepto: "Seña obra");
            var gasto = await CrearPartida(admin, RubroPartida.GastoOperativo, Hoy.AddDays(-2), MonedaCaja.USD, 450, concepto: "Alquiler");
            var registro = await SeedRegistro(factory, Sf, Hoy.AddDays(-10), MonedaCaja.USD, 80);
            var antes = await CajaResumen(factory, admin);
            var otros = await ConteosOtros(factory);

            // Ingreso hoy en la caja predeterminada de dólares.
            var r1 = await RegistrarCaja(admin, cobro, new { confirmo = true });
            Assert.True(r1.StatusCode == HttpStatusCode.OK, await r1.Content.ReadAsStringAsync());
            var j1 = await r1.Content.ReadFromJsonAsync<JsonElement>();
            var p1 = j1.GetProperty("partida"); var m1 = j1.GetProperty("movimiento");
            Assert.Equal(("Realizada", Iso(Hoy), false), (p1.GetProperty("estado").GetString(), p1.GetProperty("fechaReal").GetString(), p1.GetProperty("fueraDeCaja").GetBoolean()));
            Assert.Equal(m1.GetProperty("id").GetGuid(), p1.GetProperty("movimientoCajaId").GetGuid());
            Assert.Equal(("Ingreso", "USD", 1_200m, 1_200m), (m1.GetProperty("tipo").GetString(), m1.GetProperty("moneda").GetString(),
                m1.GetProperty("importe").GetDecimal(), m1.GetProperty("monto").GetDecimal()));
            Assert.StartsWith(RegistrarEnCaja.PrefijoConcepto, m1.GetProperty("concepto").GetString());
            Assert.Contains("Seña obra", m1.GetProperty("concepto").GetString());

            // Egreso con fecha pasada: el movimiento queda en ese día.
            var r2 = await RegistrarCaja(admin, gasto, new { confirmo = true, fecha = Iso(Hoy.AddDays(-2)) });
            Assert.True(r2.StatusCode == HttpStatusCode.OK, await r2.Content.ReadAsStringAsync());
            var j2 = await r2.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Retiro", j2.GetProperty("movimiento").GetProperty("tipo").GetString());
            Assert.Equal(Iso(Hoy.AddDays(-2)), j2.GetProperty("partida").GetProperty("fechaReal").GetString());
            Assert.Equal(Hoy.AddDays(-2), FlujoDiarioService.DiaArgentino(j2.GetProperty("movimiento").GetProperty("fecha").GetDateTimeOffset()));

            // Un registro fuera de Caja también, y deja de serlo.
            var r3 = await RegistrarCaja(admin, registro, new { confirmo = true });
            Assert.True(r3.StatusCode == HttpStatusCode.OK, await r3.Content.ReadAsStringAsync());
            Assert.False((await r3.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("partida").GetProperty("fueraDeCaja").GetBoolean());

            // Caja: el saldo cambia exactamente por los importes (1.200 − 450 − 80) y Ventas/Cuotas/Gastos no cambian.
            var despues = await CajaResumen(factory, admin);
            Assert.Equal(antes.Usd + 1_200 - 450 - 80, despues.Usd);
            Assert.Equal(antes.Ars, despues.Ars);
            Assert.Equal(antes.Movimientos + 3, despues.Movimientos);
            Assert.Equal(otros, await ConteosOtros(factory));

            // Ya conciliada: no se registra dos veces.
            await AssertConflict(RegistrarCaja(admin, cobro, new { confirmo = true }));
            Assert.Equal(despues.Movimientos, (await CajaResumen(factory, admin)).Movimientos);

            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var auditoria = await db.RegistrosAuditoria.Where(x => x.Accion == "Registrar en Caja").ToListAsync();
            Assert.Equal(3, auditoria.Count);
            Assert.All(auditoria, a => Assert.Equal(Sf, a.SucursalId));
            Assert.Contains(auditoria, a => a.DetalleJson!.Contains("\"eraRegistroFueraDeCaja\":true"));
            Assert.Equal(3, await db.MovimientosCaja.IgnoreQueryFilters().CountAsync(m => m.Concepto.StartsWith(RegistrarEnCaja.PrefijoConcepto)));
        });
    }

    [Fact]
    public async Task RegistrarEnCaja_Valida_CajaDeOtraMonedaOSucursal_FechaFutura_Confirmacion_YLoQueNoAplica()
    {
        await WithDatabase("ContabRegistrarValida", async factory =>
        {
            await SetFlag(factory, Sf, true); await SetFlag(factory, Ba, true);
            using var admin = await LoginAdmin(factory, Sf);
            using var ba = await LoginAdmin(factory, Ba);
            await UsaCuentas(factory, Sf); await UsaCuentas(factory, Ba);
            var bancoUsd = await SeedCuenta(factory, Sf, "Banco dólares", MonedaCaja.USD);
            var bancoBa = await SeedCuenta(factory, Ba, "Banco BA", MonedaCaja.ARS);
            var ars = await CrearPartida(admin, RubroPartida.CobroVenta, Hoy, MonedaCaja.ARS, 100_000, cotizacion: 1_250);
            var movimientosAntes = (await CajaResumen(factory, admin)).Movimientos;

            await AssertBadRequest(RegistrarCaja(admin, ars, new { confirmo = true, cuentaCajaId = bancoUsd }), "cuentaCajaId");    // otra moneda
            await AssertBadRequest(RegistrarCaja(admin, ars, new { confirmo = true, cuentaCajaId = bancoBa }), "cuentaCajaId");     // otra sucursal
            await AssertBadRequest(RegistrarCaja(admin, ars, new { confirmo = true, fecha = Iso(Hoy.AddDays(1)) }), "fecha");
            await AssertBadRequest(RegistrarCaja(admin, ars, new { confirmo = false }), "confirmo");
            await AssertBadRequest(RegistrarCaja(admin, ars, new { confirmo = true, cotizacion = 0m }), "cotizacion");

            // Pesos sin cotización en la partida ni en el pedido: Caja la pide.
            var sinTc = await CrearPartida(admin, RubroPartida.CobroVenta, Hoy, MonedaCaja.ARS, 50_000);
            await AssertBadRequest(RegistrarCaja(admin, sinTc, new { confirmo = true }), "cotizacion");

            // Lo que no aplica: cambio de moneda, anulada, realizada sin la marca y de otra sucursal.
            var cambio = await (await admin.PostAsJsonAsync("/api/contabilidad/partidas/cambio-moneda", new
            {
                fecha = Iso(Hoy), monedaSale = "USD", importeSale = 100m, monedaEntra = "ARS", importeEntra = 125_000m
            })).Content.ReadFromJsonAsync<JsonElement>();
            await AssertConflict(RegistrarCaja(admin, cambio.GetProperty("sale").GetProperty("id").GetGuid(), new { confirmo = true }));
            var anulada = await CrearPartida(admin, RubroPartida.GastoOperativo, Hoy, MonedaCaja.USD, 10);
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/contabilidad/partidas/{anulada}/anular", null)).StatusCode);
            await AssertConflict(RegistrarCaja(admin, anulada, new { confirmo = true }));
            var realizadaSinMarca = await SeedRegistro(factory, Sf, Hoy, MonedaCaja.USD, 10, fueraDeCaja: false);
            await AssertConflict(RegistrarCaja(admin, realizadaSinMarca, new { confirmo = true }));
            var deBa = await CrearPartida(ba, RubroPartida.CobroVenta, Hoy, MonedaCaja.USD, 10);
            Assert.Equal(HttpStatusCode.NotFound, (await RegistrarCaja(admin, deBa, new { confirmo = true })).StatusCode);

            Assert.Equal(movimientosAntes, (await CajaResumen(factory, admin)).Movimientos);
            Assert.Equal("Pendiente", (await admin.GetFromJsonAsync<JsonElement>($"/api/contabilidad/partidas/{ars}")).GetProperty("estado").GetString());

            // Con una caja en pesos válida y la cotización de la partida, sí.
            var ok = await RegistrarCaja(admin, ars, new { confirmo = true });
            Assert.True(ok.StatusCode == HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
            var m = (await ok.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("movimiento");
            Assert.Equal(("ARS", 100_000m, 80m, 1_250m), (m.GetProperty("moneda").GetString(), m.GetProperty("importe").GetDecimal(),
                m.GetProperty("monto").GetDecimal(), m.GetProperty("cotizacionAplicada").GetDecimal()));
        });
    }

    [Fact]
    public async Task RegistrarEnCaja_TodoONada_SiElRetiroSuperaElSaldo_NoSeGuardaNiElMovimientoNiLaConciliacion()
    {
        await WithDatabase("ContabRegistrarTodoONada", async factory =>
        {
            await SetFlag(factory, Sf, true);
            using var admin = await LoginAdmin(factory, Sf);
            Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/caja/movimientos", new { tipo = "Ingreso", monto = 100m, concepto = "Inicial", moneda = "USD" })).StatusCode);
            var gasto = await CrearPartida(admin, RubroPartida.GastoOperativo, Hoy, MonedaCaja.USD, 500);
            var antes = await CajaResumen(factory, admin);

            var r = await RegistrarCaja(admin, gasto, new { confirmo = true });
            Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
            Assert.Contains("supera", await r.Content.ReadAsStringAsync());
            Assert.Equal(antes, await CajaResumen(factory, admin));
            var p = await admin.GetFromJsonAsync<JsonElement>($"/api/contabilidad/partidas/{gasto}");
            Assert.Equal(("Pendiente", JsonValueKind.Null), (p.GetProperty("estado").GetString(), p.GetProperty("movimientoCajaId").ValueKind));
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(0, await db.RegistrosAuditoria.CountAsync(x => x.Accion == "Registrar en Caja"));
        });
    }

    [Fact]
    public async Task RegistrarEnCaja_Permisos_PideCajaCrear_YEnBancoMoverBanco()
    {
        await WithDatabase("ContabRegistrarPermisos", async factory =>
        {
            await SetFlag(factory, Sf, true);
            await UsaCuentas(factory, Sf);
            var banco = await SeedCuenta(factory, Sf, "Banco dólares", MonedaCaja.USD);
            using var admin = await LoginAdmin(factory, Sf);
            var ids = new List<Guid>();
            for (var i = 0; i < 4; i++) ids.Add(await CrearPartida(admin, RubroPartida.CobroVenta, Hoy, MonedaCaja.USD, 100 + i));
            await SeedUsuario(factory, "soloconta", Sf, """{"contabilidad":{"ver":true,"conciliar":true}}""");
            await SeedUsuario(factory, "cajero", Sf, """{"contabilidad":{"ver":true,"conciliar":true},"caja":{"ver":true,"crear":true}}""");
            await SeedUsuario(factory, "banquero", Sf, """{"contabilidad":{"ver":true,"conciliar":true},"caja":{"ver":true,"crear":true,"moverBanco":true}}""");
            await SeedUsuario(factory, "sinconciliar", Sf, """{"contabilidad":{"ver":true},"caja":{"ver":true,"crear":true}}""");
            using var soloConta = await LoginUser(factory, "soloconta", "Test123!");
            using var cajero = await LoginUser(factory, "cajero", "Test123!");
            using var banquero = await LoginUser(factory, "banquero", "Test123!");
            using var sinConciliar = await LoginUser(factory, "sinconciliar", "Test123!");

            var sinCaja = await RegistrarCaja(soloConta, ids[0], new { confirmo = true });
            Assert.Equal(HttpStatusCode.Forbidden, sinCaja.StatusCode);
            Assert.Contains("Crear", await sinCaja.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.Forbidden, (await RegistrarCaja(sinConciliar, ids[0], new { confirmo = true })).StatusCode);
            var sinBanco = await RegistrarCaja(cajero, ids[0], new { confirmo = true, cuentaCajaId = banco });
            Assert.Equal(HttpStatusCode.Forbidden, sinBanco.StatusCode);
            Assert.Contains("message", await sinBanco.Content.ReadAsStringAsync());

            Assert.Equal(HttpStatusCode.OK, (await RegistrarCaja(cajero, ids[0], new { confirmo = true })).StatusCode);          // efectivo
            Assert.Equal(HttpStatusCode.OK, (await RegistrarCaja(banquero, ids[1], new { confirmo = true, cuentaCajaId = banco })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await RegistrarCaja(admin, ids[2], new { confirmo = true, cuentaCajaId = banco })).StatusCode);

            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(2, await db.MovimientosCaja.IgnoreQueryFilters().CountAsync(m => m.CuentaCajaId == banco));
            Assert.Equal(3, await db.MovimientosCaja.IgnoreQueryFilters().CountAsync());
            Assert.Null((await db.Partidas.IgnoreQueryFilters().SingleAsync(p => p.Id == ids[3])).MovimientoCajaId);
        });
    }

    [Fact]
    public async Task RegistrarEnCaja_EnPesos_DejaLaCajaIgualQueElRegistroManualDeCaja_ConCostoPromedio()
    {
        await WithDatabase("ContabRegistrarCostoPromedio", async factory =>
        {
            await SetFlag(factory, Sf, true);
            await UsaCuentas(factory, Sf); await UsaCuentas(factory, Ba);
            using var sf = await LoginAdmin(factory, Sf);
            using var ba = await LoginAdmin(factory, Ba);
            // La misma historia en las dos sucursales: dos ingresos en pesos a cotizaciones distintas.
            foreach (var client in new[] { sf, ba })
            {
                Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/caja/movimientos", new { tipo = "Ingreso", monto = 1_000_000m, concepto = "A", moneda = "ARS", cotizacion = 1_000m })).StatusCode);
                Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/caja/movimientos", new { tipo = "Ingreso", monto = 1_000_000m, concepto = "B", moneda = "ARS", cotizacion = 1_250m })).StatusCode);
            }
            // San Francisco paga desde Contabilidad; Buenos Aires hace el mismo retiro en Caja.
            var gasto = await CrearPartida(sf, RubroPartida.GastoOperativo, Hoy, MonedaCaja.ARS, 500_000, cotizacion: 1_400);
            var r = await RegistrarCaja(sf, gasto, new { confirmo = true, cotizacion = 1_500m });
            Assert.True(r.StatusCode == HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.Created, (await ba.PostAsJsonAsync("/api/caja/movimientos", new { tipo = "Retiro", monto = 500_000m, concepto = "Igual", moneda = "ARS", cotizacion = 1_500m })).StatusCode);

            var cajaSf = await sf.GetFromJsonAsync<JsonElement>("/api/caja");
            var cajaBa = await ba.GetFromJsonAsync<JsonElement>("/api/caja");
            Assert.Equal(1_500_000m, cajaSf.GetProperty("saldoArs").GetDecimal());
            foreach (var campo in new[] { "saldo", "saldoArs", "saldoUsd" })
                Assert.Equal(cajaBa.GetProperty(campo).GetDecimal(), cajaSf.GetProperty(campo).GetDecimal());
            static (decimal, decimal) Pesos(JsonElement caja) => caja.GetProperty("cuentas").EnumerateArray()
                .Where(c => c.GetProperty("moneda").GetString() == "ARS").Select(c => (c.GetProperty("saldo").GetDecimal(), c.GetProperty("saldoUsdEquivalente").GetDecimal())).Single();
            Assert.Equal(Pesos(cajaBa), Pesos(cajaSf));
        });
    }

    // ── Gastos → Partidas ─────────────────────────────────────────────────────
    [Fact]
    public async Task MigracionGastos_ApagadaPorDefecto_Responde404()
    {
        await WithDatabase("ContabMigGastosApagada", async factory =>
        {
            await SetFlag(factory, Sf, true);
            using var admin = await LoginAdmin(factory, Sf);
            Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("/api/contabilidad/gastos/migrar", new { modo = "analizar" })).StatusCode);
            Assert.False((await admin.GetFromJsonAsync<JsonElement>("/api/auth/me")).GetProperty("migracionGastosHabilitada").GetBoolean());
        });
    }

    [Fact]
    public async Task MigracionGastos_AnalizarNoEscribe_AplicarEsIdempotente_DeshacerBorraSoloLasSuyas_YLosGastosNoCambian()
    {
        await WithDatabase("ContabMigGastos", async factory =>
        {
            await SetFlag(factory, Sf, true);
            using var admin = await LoginAdmin(factory, Sf);
            var g1 = await SeedGasto(factory, Sf, Hoy.AddDays(-10), "Combustible", 120m, "Nafta", "Ticket 1");
            await SeedGasto(factory, Sf, Hoy.AddDays(-5), "Combustible", 80m);
            await SeedGasto(factory, Sf, Hoy.AddDays(-1), "Librería", 15.5m);
            await SeedGasto(factory, Sf, Hoy.AddDays(-2), "Error", 0m);              // raro
            await SeedGasto(factory, Sf, Hoy.AddDays(30), "Futuro", 10m);            // raro
            await SeedGasto(factory, Ba, Hoy.AddDays(-3), "Otra sucursal", 99m);
            await SeedMovimiento(factory, Sf, Hoy.AddDays(-8), TipoMovimiento.Retiro, MonedaCaja.USD, 120m);   // coincide con g1 (±3 días)
            await SeedMovimiento(factory, Sf, Hoy.AddDays(-20), TipoMovimiento.Retiro, MonedaCaja.USD, 80m);   // lejos: no
            var manual = await CrearPartida(admin, RubroPartida.GastoOperativo, Hoy.AddDays(3), MonedaCaja.USD, 5);
            var gastosAntes = await GastosFoto(factory);
            var flujoAntes = await Flujo(admin, Hoy.AddDays(-15), Hoy.AddDays(5), incluirVencidos: true);
            var cajaAntes = await CajaResumen(factory, admin);

            var analisis = await Migrar(admin, "analizar");
            Assert.False(analisis.GetProperty("aplicado").GetBoolean());
            Assert.Equal((3, 215.5m), (analisis.GetProperty("aMigrar").GetProperty("cantidad").GetInt32(), analisis.GetProperty("aMigrar").GetProperty("total").GetDecimal()));
            Assert.Equal(0, analisis.GetProperty("yaMigrados").GetProperty("cantidad").GetInt32());
            Assert.Equal(2, analisis.GetProperty("raros").GetArrayLength());
            Assert.Equal(1, analisis.GetProperty("posiblesCoincidencias").GetInt32());
            Assert.Equal(1, (await admin.GetFromJsonAsync<JsonElement>("/api/contabilidad/partidas")).GetProperty("total").GetInt32());

            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/contabilidad/gastos/migrar", new { modo = "aplicar" })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/contabilidad/gastos/migrar", new { modo = "borrar", confirmo = true })).StatusCode);

            var aplicado = await Migrar(admin, "aplicar");
            Assert.True(aplicado.GetProperty("aplicado").GetBoolean());
            Assert.Equal(3, aplicado.GetProperty("creadas").GetInt32());
            var migradas = await admin.GetFromJsonAsync<JsonElement>("/api/contabilidad/partidas?fueraDeCaja=true");
            Assert.Equal(3, migradas.GetProperty("total").GetInt32());
            Assert.Equal(215.5m, migradas.GetProperty("totales").GetProperty("fueraDeCaja").GetProperty("usd").GetProperty("egresos").GetDecimal());
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var p1 = await db.Partidas.IgnoreQueryFilters().SingleAsync(p => p.ExternalKey == $"gasto:{g1}");
                Assert.Equal((RubroPartida.GastoOperativo, MonedaCaja.USD, 120m, EstadoPartida.Realizada, true, "Combustible", "Nafta", "Ticket 1", Hoy.AddDays(-10)),
                    (p1.Rubro, p1.Moneda, p1.Importe, p1.Estado, p1.FueraDeCaja, p1.Concepto, p1.Detalle, p1.Nota, p1.Fecha));
                Assert.Equal(0, await db.Partidas.IgnoreQueryFilters().CountAsync(p => p.SucursalId == Ba));
                Assert.Single(await db.RegistrosAuditoria.Where(a => a.Accion == MigracionGastos.AccionAplicar).ToListAsync());
            }

            // El flujo y Caja no cambian; los gastos originales tampoco.
            var flujoDespues = await Flujo(admin, Hoy.AddDays(-15), Hoy.AddDays(5), incluirVencidos: true);
            Assert.Equal(flujoAntes.GetProperty("filas").GetRawText(), flujoDespues.GetProperty("filas").GetRawText());
            Assert.Equal(flujoAntes.GetProperty("resumen").GetRawText(), flujoDespues.GetProperty("resumen").GetRawText());
            Assert.Equal(3, flujoDespues.GetProperty("registrosFueraDeCaja").GetProperty("cantidad").GetInt32());
            Assert.Equal(cajaAntes, await CajaResumen(factory, admin));
            Assert.Equal(gastosAntes, await GastosFoto(factory));

            // Otra vez: no duplica.
            var otraVez = await Migrar(admin, "aplicar");
            Assert.Equal((0, 3), (otraVez.GetProperty("creadas").GetInt32(), otraVez.GetProperty("yaMigrados").GetProperty("cantidad").GetInt32()));
            Assert.Equal(4, (await admin.GetFromJsonAsync<JsonElement>("/api/contabilidad/partidas")).GetProperty("total").GetInt32());

            // Una migrada se concilia; deshacer la borra igual y lo informa. La manual queda.
            var idG1 = migradas.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("importe").GetDecimal() == 120m).GetProperty("id").GetGuid();
            var retiro = (await admin.GetFromJsonAsync<JsonElement>($"/api/contabilidad/partidas/{idG1}/candidatos-caja"))[0].GetProperty("id").GetGuid();
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/api/contabilidad/partidas/{idG1}/conciliar", new { movimientoCajaId = retiro })).StatusCode);
            var deshecho = await Migrar(admin, "deshacer");
            Assert.Equal((3, 1), (deshecho.GetProperty("eliminadas").GetInt32(), deshecho.GetProperty("desconciliadas").GetInt32()));
            var quedan = await admin.GetFromJsonAsync<JsonElement>("/api/contabilidad/partidas");
            Assert.Equal([manual], quedan.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetGuid()));
            Assert.Equal(gastosAntes, await GastosFoto(factory));
            Assert.Equal(cajaAntes, await CajaResumen(factory, admin));
        }, MigracionEncendida);
    }

    [Fact]
    public async Task MigracionGastos_PideConfigurar_YLaSucursalConContabilidad()
    {
        await WithDatabase("ContabMigGastosPermisos", async factory =>
        {
            await SetFlag(factory, Sf, true);
            await SeedGasto(factory, Ba, Hoy.AddDays(-1), "BA", 10m);
            using (var admin = await LoginAdmin(factory, Sf))
                Assert.True((await admin.GetFromJsonAsync<JsonElement>("/api/auth/me")).GetProperty("migracionGastosHabilitada").GetBoolean());
            await SeedUsuario(factory, "contador", Sf, """{"contabilidad":{"ver":true,"crear":true,"editar":true,"conciliar":true}}""");
            using var contador = await LoginUser(factory, "contador", "Test123!");
            Assert.Equal(HttpStatusCode.Forbidden, (await contador.PostAsJsonAsync("/api/contabilidad/gastos/migrar", new { modo = "analizar" })).StatusCode);
            using var ba = await LoginAdmin(factory, Ba);   // Buenos Aires no usa Contabilidad
            Assert.Equal(HttpStatusCode.NotFound, (await ba.PostAsJsonAsync("/api/contabilidad/gastos/migrar", new { modo = "aplicar", confirmo = true })).StatusCode);
            await using var scope = factory.Services.CreateAsyncScope();
            Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<AppDbContext>().Partidas.IgnoreQueryFilters().CountAsync());
        }, MigracionEncendida);
    }

    // ── Gastos con Contabilidad activa ────────────────────────────────────────
    [Fact]
    public async Task Gastos_ConContabilidadActiva_SoloLectura_YSinElFlagComoSiempre()
    {
        await WithDatabase("ContabGastosBloqueo", async factory =>
        {
            using var admin = await LoginAdmin(factory, Sf);
            object Body(decimal importe) => new { fecha = Iso(Hoy), categoria = "Combustible", descripcion = "Nafta", importe, observaciones = (string?)null };

            // Sin el flag: alta, edición y baja como siempre.
            var alta = await admin.PostAsJsonAsync("/api/gastos", Body(10));
            Assert.True(alta.IsSuccessStatusCode, await alta.Content.ReadAsStringAsync());
            var id = (await alta.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            Assert.True((await admin.PutAsJsonAsync($"/api/gastos/{id}", Body(12))).IsSuccessStatusCode);
            var otro = (await (await admin.PostAsJsonAsync("/api/gastos", Body(5))).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            Assert.True((await admin.DeleteAsync($"/api/gastos/{otro}")).IsSuccessStatusCode);

            // Con el flag: 409 con el mensaje; la lista sigue.
            await SetFlag(factory, Sf, true);
            foreach (var r in new[] { await admin.PostAsJsonAsync("/api/gastos", Body(10)), await admin.PutAsJsonAsync($"/api/gastos/{id}", Body(99)), await admin.DeleteAsync($"/api/gastos/{id}") })
            {
                Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
                Assert.Contains(GastoEndpoints.GastosEnContabilidad, await r.Content.ReadAsStringAsync());
            }
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/gastos")).StatusCode);
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                Assert.Equal(12m, (await db.Gastos.IgnoreQueryFilters().SingleAsync()).Importe);
            }
            // Buenos Aires (sin Contabilidad) sigue cargando gastos.
            using var ba = await LoginAdmin(factory, Ba);
            Assert.True((await ba.PostAsJsonAsync("/api/gastos", Body(7))).IsSuccessStatusCode);
        });
    }

    // ── Migración de la columna ───────────────────────────────────────────────
    private const string MigracionFase3a = "20261222150224_AddComisionYCambioMoneda";

    [Fact]
    public async Task MigracionFase3b_AgregaFueraDeCajaEnFalse_SobreUnaBaseConPartidas_YSeRevierte()
    {
        var master = SqlIntegrationEnvironment.ConnectionOrSkip(); if (master is null) return;
        var name = $"ContabMigracion3b_{Guid.NewGuid():N}";
        var connection = new NpgsqlConnectionStringBuilder(master) { Database = name }.ConnectionString;
        await CreateDatabase(master, name);
        try
        {
            await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(MigracionFase3a);
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO "Depositos" ("Id","Nombre","Activo","ControlaStock","CreatedAt") VALUES ('a0000000-0000-0000-0000-00000000000a','Depósito A',TRUE,TRUE,now());
                INSERT INTO "Sucursales" ("Id","Nombre","DepositoPropioId","Activo","UsaImportaciones","UsaCuentasCaja","UsaPedidos","UsaSeguimientoPresupuestos","UsaContabilidad","CreatedAt") VALUES
                  ('b0000000-0000-0000-0000-00000000000a','Sucursal A','a0000000-0000-0000-0000-00000000000a',TRUE,TRUE,FALSE,FALSE,TRUE,TRUE,now());
                INSERT INTO "Partidas" ("Id","SucursalId","Rubro","Tipo","Fecha","Concepto","Moneda","Importe","Estado","CreatedAt") VALUES
                  (gen_random_uuid(),'b0000000-0000-0000-0000-00000000000a','GastoOperativo','Egreso','2026-12-01','Gasto','USD',300,'Realizada',now());
                """);

            await migrator.MigrateAsync();
            Assert.Equal(["false|Realizada|300.00"], await Rows(connection, "SELECT \"FueraDeCaja\"::text || '|' || \"Estado\" || '|' || \"Importe\"::text FROM \"Partidas\""));
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());

            await migrator.MigrateAsync(MigracionFase3a);
            Assert.Equal(["0"], await Rows(connection, "SELECT count(*)::text FROM information_schema.columns WHERE table_name = 'Partidas' AND column_name = 'FueraDeCaja'"));
            Assert.Equal(["1"], await Rows(connection, "SELECT count(*)::text FROM \"Partidas\""));
            await migrator.MigrateAsync();
        }
        finally { NpgsqlConnection.ClearAllPools(); await DropDatabase(master, name); }
    }

    // ── Helpers 3b ─────────────────────────────────────────────────────────────
    private sealed record CajaFoto(decimal Usd, decimal Ars, int Movimientos);
    private sealed record OtrosConteos(int Ventas, int Cuotas, int Gastos, int Cobros);

    private static Task<HttpResponseMessage> RegistrarCaja(HttpClient client, Guid partida, object body) =>
        client.PostAsJsonAsync($"/api/contabilidad/partidas/{partida}/registrar-caja", body);

    private static async Task AssertBadRequest(Task<HttpResponseMessage> request, string campo)
    {
        var response = await request;
        var texto = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{response.StatusCode}: {texto}");
        Assert.True(JsonDocument.Parse(texto).RootElement.GetProperty("errors").TryGetProperty(campo, out _), texto);
    }

    private static async Task<JsonElement> Migrar(HttpClient client, string modo)
    {
        var response = await client.PostAsJsonAsync("/api/contabilidad/gastos/migrar", new { modo, confirmo = modo != "analizar" });
        var texto = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {texto}");
        return JsonDocument.Parse(texto).RootElement.Clone();
    }

    private static async Task<CajaFoto> CajaResumen(BranchApiFactory factory, HttpClient client)
    {
        var caja = await client.GetFromJsonAsync<JsonElement>("/api/caja");
        await using var scope = factory.Services.CreateAsyncScope();
        var movimientos = await scope.ServiceProvider.GetRequiredService<AppDbContext>().MovimientosCaja.IgnoreQueryFilters().CountAsync();
        return new(caja.GetProperty("saldoUsd").GetDecimal(), caja.GetProperty("saldoArs").GetDecimal(), movimientos);
    }

    private static async Task<OtrosConteos> ConteosOtros(BranchApiFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return new(await db.Ventas.IgnoreQueryFilters().CountAsync(), await db.Cuotas.IgnoreQueryFilters().CountAsync(),
            await db.Gastos.IgnoreQueryFilters().CountAsync(), await db.CobrosVenta.IgnoreQueryFilters().CountAsync());
    }

    private static async Task<string> GastosFoto(BranchApiFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var filas = await db.Gastos.IgnoreQueryFilters().OrderBy(g => g.Id)
            .Select(g => new { g.Id, g.SucursalId, g.Fecha, g.Categoria, g.Descripcion, g.Importe, g.Observaciones, g.UpdatedAt }).ToListAsync();
        return JsonSerializer.Serialize(filas);
    }

    private static async Task UsaCuentas(BranchApiFactory factory, Guid sucursal)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Sucursales.Where(x => x.Id == sucursal).ExecuteUpdateAsync(s => s.SetProperty(x => x.UsaCuentasCaja, true));
    }

    /// <summary>Una partida Realizada sin movimiento; con la marca es un registro fuera de Caja (como los crean la migración y el importador).</summary>
    private static async Task<Guid> SeedRegistro(BranchApiFactory factory, Guid sucursal, DateOnly fecha, MonedaCaja moneda, decimal importe,
        bool fueraDeCaja = true)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var p = new Partida
        {
            SucursalId = sucursal, Rubro = RubroPartida.GastoOperativo, Tipo = TipoPartida.Egreso, Fecha = fecha, Concepto = "Registro",
            Moneda = moneda, Importe = importe, Cotizacion = moneda == MonedaCaja.ARS ? 1_250m : null,
            ImporteUsd = moneda == MonedaCaja.USD ? importe : Math.Round(importe / 1_250m, 2), Estado = EstadoPartida.Realizada, FueraDeCaja = fueraDeCaja
        };
        db.Partidas.Add(p);
        await db.SaveChangesAsync();
        return p.Id;
    }

    private static async Task<Guid> SeedGasto(BranchApiFactory factory, Guid sucursal, DateOnly fecha, string categoria, decimal importe,
        string descripcion = "", string? observaciones = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var g = new Gasto { SucursalId = sucursal, Fecha = fecha, Categoria = categoria, Descripcion = descripcion, Importe = importe, Observaciones = observaciones };
        db.Gastos.Add(g);
        await db.SaveChangesAsync();
        return g.Id;
    }
}
