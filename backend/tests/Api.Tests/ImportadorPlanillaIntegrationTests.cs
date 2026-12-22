using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Api.Features.Contabilidad;
using Api.Features.Contabilidad.Importador;
using Api.Shared.Common;
using Api.Shared.Database;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Api.Tests.BranchTestHost;

namespace Api.Tests;

/// <summary>
/// Importador de la planilla (Fase 2) contra la base: interruptor, flag y permiso; analizar no escribe; importar
/// todo o nada sin tocar Caja, ventas, cuotas ni gastos; idempotencia; conciliación; cobros y cuotas; deshacer.
/// </summary>
public sealed partial class ImportadorPlanillaIntegrationTests
{
    private static readonly Guid Sf = SeedData.SanFranciscoSucursalId;
    private static readonly Guid Ba = SeedData.BuenosAiresSucursalId;
    private static DateOnly Hoy => FechaArgentina.Hoy();
    private static readonly Dictionary<string, string?> Encendido = new() { [ImportadorPlanillaEndpoints.ClaveConfiguracion] = "true" };

    // ── Interruptor, flag, permiso y límites ───────────────────────────────────

    [Fact]
    public async Task InterruptorApagado_TodoResponde404_InclusoSinSesion_YMeLoInforma()
    {
        await WithDatabase("ImpApagado", null, async factory =>
        {
            await SetFlag(factory, Sf, true);
            using var admin = await LoginAdmin(factory, Sf);
            Assert.False((await admin.GetFromJsonAsync<JsonElement>("/api/auth/me")).GetProperty("importadorPlanillaHabilitado").GetBoolean());
            var bytes = new PlanillaSintetica().Movimiento("Gastos operativos", Hoy, "X", "USD", usd: 1m).Bytes();
            using var anonimo = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            foreach (var client in new[] { admin, anonimo })
            {
                Assert.Equal(HttpStatusCode.NotFound, (await Subir(client, "analizar", bytes)).StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, (await Subir(client, "importar", bytes, confirmo: true)).StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/contabilidad/importador/deshacer", new { confirmo = true })).StatusCode);
            }
            Assert.Equal(0, await Contar(factory, db => db.Partidas));
        });
    }

    [Fact]
    public async Task FlagApagado404_SinPermiso403_SinSesion401_YLimitesDeTipoYTamanio()
    {
        await WithDatabase("ImpSeguridad", Encendido, async factory =>
        {
            var bytes = new PlanillaSintetica().Movimiento("Gastos operativos", Hoy.AddDays(3), "X", "USD", usd: 1m).Bytes();
            using var admin = await LoginAdmin(factory, Sf);
            Assert.True((await admin.GetFromJsonAsync<JsonElement>("/api/auth/me")).GetProperty("importadorPlanillaHabilitado").GetBoolean());
            Assert.Equal(HttpStatusCode.NotFound, (await Subir(admin, "analizar", bytes)).StatusCode); // flag apagado

            await SetFlag(factory, Sf, true);
            await SeedUsuario(factory, "contador", Sf, """{"contabilidad":{"ver":true,"crear":true,"editar":true,"eliminar":true,"conciliar":true,"exportar":true,"configurar":true}}""");
            await SeedUsuario(factory, "importador", Sf, """{"contabilidad":{"ver":true,"importar":true}}""");
            using var contador = await LoginUser(factory, "contador", "Test123!");
            using var importador = await LoginUser(factory, "importador", "Test123!");
            using var anonimo = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            Assert.Equal(HttpStatusCode.Forbidden, (await Subir(contador, "analizar", bytes)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await Subir(contador, "importar", bytes, confirmo: true)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await contador.PostAsJsonAsync("/api/contabilidad/importador/deshacer", new { confirmo = true })).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await Subir(anonimo, "analizar", bytes)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Subir(importador, "analizar", bytes)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Subir(admin, "analizar", bytes)).StatusCode);

            // Tipo, contenido, tamaño, encabezado anti-CSRF y confirmación.
            Assert.Equal(HttpStatusCode.BadRequest, (await Subir(admin, "analizar", bytes, nombre: "planilla.csv")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Subir(admin, "analizar", "no es un excel"u8.ToArray())).StatusCode);
            var grande = await Subir(admin, "analizar", new byte[PlanillaLector.MaxBytes + 1024]);
            Assert.True(grande.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge, grande.StatusCode.ToString());
            Assert.Equal(HttpStatusCode.BadRequest, (await Subir(admin, "analizar", bytes, sinEncabezado: true)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Subir(admin, "importar", bytes)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/contabilidad/importador/deshacer", new { confirmo = false })).StatusCode);
            Assert.Equal(0, await Contar(factory, db => db.Partidas));
        });
    }

    // ── Analizar e importar ───────────────────────────────────────────────────

    [Fact]
    public async Task Analizar_NoEscribeNada_EImportar_CreaYConcilia_SinTocarCajaVentasCuotasNiGastos()
    {
        await WithDatabase("ImpImportar", Encendido, async factory =>
        {
            await SetFlag(factory, Sf, true);
            var movConciliable = await SeedMovimiento(factory, Sf, Hoy.AddDays(-3), TipoMovimiento.Retiro, MonedaCaja.USD, 1_087.40m);
            await SeedMovimiento(factory, Sf, Hoy.AddDays(-2), TipoMovimiento.Retiro, MonedaCaja.ARS, 340_000m);
            await SeedMovimiento(factory, Sf, Hoy.AddDays(-1), TipoMovimiento.Retiro, MonedaCaja.ARS, 340_000m);
            await SeedVenta(factory, Sf, "Otro", "Cliente", 3_000m, Hoy.AddDays(-30), [(1, 1_000m, Hoy.AddDays(20))]);
            var bytes = new PlanillaSintetica()
                .Movimiento("Gastos operativos", Hoy.AddDays(-3), "Gastos bancarios", "USD", usd: 1_087.40m, estado: "Pagado")
                .Movimiento("Gastos operativos", Hoy.AddDays(-2), "Pago cta cte", "ARS", arsManual: 340_000m, estado: "Pagado")
                .Movimiento("Gastos importación", Hoy.AddDays(-3), "Flete", "USD", usd: 5_000m, estado: "Pagado")
                .Movimiento("Gastos importación", Hoy.AddDays(5), "Nacionalización", "ARS", usd: 100m, tc: 1_450m)
                .Movimiento("Otros egresos", Hoy.AddDays(6), "Se anuló", "USD", usd: 10m, estado: "Anulado")
                .Movimiento("Ventas proyectadas", Hoy.AddDays(10), "Proyectada", "USD", usd: 11_132m)
                .Movimiento("Ventas proyectadas", Hoy.AddDays(11), "Cerrada", "USD", usd: 4_477m, estado: "Cerrada")
                .Movimiento("Financiamiento", Hoy.AddDays(4), "Préstamo", "USD", usd: 1_000m, arsDirecto: 50_000m)
                .Bytes();
            using var admin = await LoginAdmin(factory, Sf);
            var antes = await Conteos(factory);

            var analisis = await Json(await Subir(admin, "analizar", bytes));
            Assert.Equal(antes, await Conteos(factory)); // ni partidas ni auditoría
            Assert.False(analisis.GetProperty("aplicado").GetBoolean());
            var r = Resumen(analisis);
            Assert.Equal(1, r["Conciliada"]); Assert.Equal(1, r["Ambigua"]); Assert.Equal(1, r["SinMovimiento"]);
            Assert.Equal(4, r["NuevaPendiente"]); Assert.Equal(1, r["Anulada"]); Assert.Equal(1, r["NoSeImporta"]);
            Assert.Contains(analisis.GetProperty("hojas").EnumerateArray(), h => h.GetProperty("nombre").GetString() == "Feriados" && !h.GetProperty("importable").GetBoolean());
            var financiamiento = Filas(analisis).Where(f => f.GetProperty("hoja").GetString() == "Financiamiento").Select(f => f.GetProperty("clave").GetString()).ToList();
            Assert.Equal(["planilla:Financiamiento:4:USD", "planilla:Financiamiento:4:ARS"], financiamiento);
            // Efecto en el flujo: −145.000 (nacionalización) + 50.000 (préstamo en pesos) en el saldo mínimo de pesos.
            var efecto = analisis.GetProperty("efecto");
            Assert.Equal(efecto.GetProperty("arsAntes").GetProperty("saldoMinimo").GetDecimal() - 95_000m, efecto.GetProperty("arsDespues").GetProperty("saldoMinimo").GetDecimal());
            // CSV del análisis.
            var csv = await Subir(admin, "analizar", bytes, formato: "csv");
            Assert.Equal("text/csv", csv.Content.Headers.ContentType!.MediaType);
            Assert.Contains("Control de totales", await csv.Content.ReadAsStringAsync());
            Assert.Equal(antes, await Conteos(factory));

            var importado = await Json(await Subir(admin, "importar", bytes, confirmo: true));
            Assert.True(importado.GetProperty("aplicado").GetBoolean());
            Assert.Equal(6, importado.GetProperty("creadas").GetArrayLength());
            var despues = await Conteos(factory);
            Assert.Equal(antes with { Partidas = 6, Auditoria = despues.Auditoria }, despues);
            Assert.True(despues.Auditoria > antes.Auditoria);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var conciliada = await db.Partidas.IgnoreQueryFilters().SingleAsync(p => p.MovimientoCajaId == movConciliable);
            Assert.Equal(EstadoPartida.Realizada, conciliada.Estado);
            Assert.Equal("planilla:Gastos operativos:4", conciliada.ExternalKey);
            Assert.Equal(Hoy.AddDays(-3), conciliada.FechaReal);
            var nacionalizacion = await db.Partidas.IgnoreQueryFilters().SingleAsync(p => p.Concepto == "Nacionalización");
            Assert.Equal((MonedaCaja.ARS, 145_000m, 1_450m, EstadoPartida.Pendiente, RubroPartida.GastoImportacion),
                (nacionalizacion.Moneda, nacionalizacion.Importe, nacionalizacion.Cotizacion!.Value, nacionalizacion.Estado, nacionalizacion.Rubro));
            Assert.Equal(EstadoPartida.Anulada, (await db.Partidas.IgnoreQueryFilters().SingleAsync(p => p.Concepto == "Se anuló")).Estado);
            var auditoria = await db.RegistrosAuditoria.SingleAsync(a => a.Entidad == ImportadorPlanillaService.EntidadAuditoria);
            Assert.Equal((Sf, "admin", ImportadorPlanillaService.AccionImportar, "planilla.xlsx"), (auditoria.SucursalId!.Value, auditoria.Usuario, auditoria.Accion, auditoria.EntidadId));
            Assert.Contains("huellas", auditoria.DetalleJson);
        });
    }

    [Fact]
    public async Task Reimportar_NoDuplica_ActualizaPendienteSinTocar_YProtegeConciliadaYEditadaAMano()
    {
        await WithDatabase("ImpIdempotente", Encendido, async factory =>
        {
            await SetFlag(factory, Sf, true);
            await SeedMovimiento(factory, Sf, Hoy.AddDays(-3), TipoMovimiento.Retiro, MonedaCaja.USD, 300m);
            byte[] Planilla(decimal a, decimal b, decimal c) => new PlanillaSintetica()
                .Movimiento("Gastos operativos", Hoy.AddDays(5), "A", "USD", usd: a)
                .Movimiento("Gastos operativos", Hoy.AddDays(6), "B", "USD", usd: b)
                .Movimiento("Gastos operativos", Hoy.AddDays(-3), "C", "USD", usd: c, estado: "Pagado").Bytes();
            using var admin = await LoginAdmin(factory, Sf);
            var v1 = await Json(await Subir(admin, "importar", Planilla(100, 200, 300), confirmo: true));
            Assert.Equal(2, Resumen(v1)["NuevaPendiente"]); Assert.Equal(1, Resumen(v1)["Conciliada"]);

            var otraVez = await Json(await Subir(admin, "importar", Planilla(100, 200, 300), confirmo: true));
            Assert.Equal(3, Resumen(otraVez)["YaImportada"]);
            Assert.Equal(0, otraVez.GetProperty("creadas").GetArrayLength());
            Assert.Equal(3, await Contar(factory, db => db.Partidas));

            // B se edita a mano desde la pantalla de partidas.
            var idB = Filas(v1).Single(f => f.GetProperty("fila").GetInt32() == 5).GetProperty("partidaId").GetGuid();
            Assert.True((await admin.PutAsJsonAsync($"/api/contabilidad/partidas/{idB}", new
            {
                rubro = "GastoOperativo", fecha = Hoy.AddDays(6), concepto = "B", moneda = "USD", importe = 250m
            })).IsSuccessStatusCode);

            var v2 = await Json(await Subir(admin, "importar", Planilla(150, 210, 333), confirmo: true));
            Destino(v2, 4, "Actualizada"); Destino(v2, 5, "Protegida"); Destino(v2, 6, "Protegida");
            Assert.Contains("Se editó a mano", Fila(v2, 5).GetProperty("motivo").GetString());
            Assert.Contains("conciliada", Fila(v2, 6).GetProperty("motivo").GetString());
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var importes = await db.Partidas.IgnoreQueryFilters().OrderBy(p => p.Concepto).Select(p => p.Importe).ToListAsync();
                Assert.Equal([150m, 250m, 300m], importes);
            }
            // La huella de la editada se conserva: sigue protegida aunque otra importación no la haya tocado.
            var v3 = await Json(await Subir(admin, "importar", Planilla(150, 210, 333), confirmo: true));
            Destino(v3, 4, "YaImportada"); Destino(v3, 5, "Protegida"); Destino(v3, 6, "Protegida");
            Assert.Equal(3, await Contar(factory, db => db.Partidas));
        });
    }

    [Fact]
    public async Task Cobros_CuotaCubierta_PendienteConYSinVenta_YCobradoConElMovimientoDeLaVenta()
    {
        await WithDatabase("ImpCobros", Encendido, async factory =>
        {
            await SetFlag(factory, Sf, true);
            var (venta, cuotas) = await SeedVenta(factory, Sf, "Andrés", "Santarrosa", 3_000m, Hoy.AddDays(-30),
                [(1, 1_000m, Hoy.AddDays(-2)), (2, 1_000m, Hoy.AddDays(10))], pagadas: 1);
            var mov = await SeedMovimiento(factory, Sf, Hoy.AddDays(-2), TipoMovimiento.Ingreso, MonedaCaja.USD, 1_000m,
                m => { m.VentaId = venta; m.CuotaId = cuotas[0]; });
            var codigo = venta.ToString("N")[..8].ToUpperInvariant();
            (RolColumna, object?)[] Deudor(string cuota, DateOnly vence, DateOnly? cobro, string estado) =>
            [
                (RolColumna.Cliente, "ANDRES SANTARROSA"), (RolColumna.Cuota, cuota), (RolColumna.FechaAlternativa, vence), (RolColumna.Fecha, cobro),
                (RolColumna.Moneda, "USD"), (RolColumna.ImporteUsd, 1_000m), (RolColumna.Estado, estado), (RolColumna.Nota, $"Padelgrass · Venta {codigo}")
            ];
            var bytes = new PlanillaSintetica()
                .Movimiento("Ventas confirmadas", Hoy.AddDays(3), "PEREZ DESCONOCIDO", "USD", usd: 700m)
                .Movimiento("Ventas confirmadas", Hoy.AddDays(-30), "santarrosa andrés", "USD", usd: 3_000m)
                .Fila("Deudores", Deudor("#1", Hoy.AddDays(-2), Hoy.AddDays(-2), "Cobrado"))
                .Fila("Deudores", Deudor("#2", Hoy.AddDays(11), null, "Pendiente"))
                .Fila("Deudores", Deudor("#3", Hoy.AddDays(40), null, "Pendiente"))
                .Bytes();
            using var admin = await LoginAdmin(factory, Sf);
            var antes = await Conteos(factory);
            var r = await Json(await Subir(admin, "importar", bytes, confirmo: true));

            var sinVenta = Fila(r, 4, "Ventas confirmadas");
            Assert.Equal("NuevaPendiente", sinVenta.GetProperty("destino").GetString());
            Assert.True(sinVenta.GetProperty("revisar").GetBoolean());
            Assert.Equal(JsonValueKind.Null, sinVenta.GetProperty("ventaId").ValueKind);
            var porCliente = Fila(r, 5, "Ventas confirmadas");
            Assert.Equal("NuevaPendiente", porCliente.GetProperty("destino").GetString());
            Assert.Equal(venta, porCliente.GetProperty("ventaId").GetGuid());
            Assert.False(porCliente.GetProperty("revisar").GetBoolean());

            var cobrada = Fila(r, 4, "Deudores");
            Assert.Equal("Conciliada", cobrada.GetProperty("destino").GetString());
            Assert.Equal(mov, cobrada.GetProperty("movimientoCajaId").GetGuid());
            var cubierta = Fila(r, 5, "Deudores");
            Assert.Equal("CubiertaPorCuota", cubierta.GetProperty("destino").GetString());
            Assert.Equal(cuotas[1], cubierta.GetProperty("cuotaId").GetGuid());
            Assert.Contains("cuota N° 2", cubierta.GetProperty("motivo").GetString());
            var sinCuota = Fila(r, 6, "Deudores");
            Assert.Equal("NuevaPendiente", sinCuota.GetProperty("destino").GetString());
            Assert.Equal(venta, sinCuota.GetProperty("ventaId").GetGuid());

            var despues = await Conteos(factory);
            Assert.Equal(antes with { Partidas = 4, Auditoria = despues.Auditoria }, despues);
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var cuota2 = await db.Cuotas.IgnoreQueryFilters().SingleAsync(c => c.Id == cuotas[1]);
            Assert.Equal((0m, EstadoCuota.Pendiente), (cuota2.ImportePagado, cuota2.Estado));
            var partidaConVenta = await db.Partidas.IgnoreQueryFilters().SingleAsync(p => p.ExternalKey == "planilla:Deudores:6");
            Assert.Equal((venta, RubroPartida.CobroVenta, "ANDRES SANTARROSA"), (partidaConVenta.VentaId!.Value, partidaConVenta.Rubro, partidaConVenta.Concepto));
            Assert.NotNull(partidaConVenta.ClienteId);
        });
    }

    [Fact]
    public async Task TodoONada_SiFallaUnaFila_NoQuedaNingunaPartidaNiAuditoria()
    {
        await WithDatabase("ImpTodoONada", Encendido, async factory =>
        {
            await SetFlag(factory, Sf, true);
            await Ejecutar(factory, """
                CREATE FUNCTION falla_planilla() RETURNS trigger AS $$
                BEGIN IF NEW."Concepto" = 'FALLA' THEN RAISE EXCEPTION 'falla de prueba'; END IF; RETURN NEW; END $$ LANGUAGE plpgsql;
                CREATE TRIGGER falla_planilla BEFORE INSERT ON "Partidas" FOR EACH ROW EXECUTE FUNCTION falla_planilla();
                """);
            var bytes = new PlanillaSintetica()
                .Movimiento("Gastos operativos", Hoy.AddDays(2), "Bien", "USD", usd: 10m)
                .Movimiento("Gastos operativos", Hoy.AddDays(3), "FALLA", "USD", usd: 20m)
                .Movimiento("Impuestos", Hoy.AddDays(4), "También bien", "ARS", arsDirecto: 30m).Bytes();
            using var admin = await LoginAdmin(factory, Sf);
            Assert.Equal(HttpStatusCode.InternalServerError, (await Subir(admin, "importar", bytes, confirmo: true)).StatusCode);
            Assert.Equal(0, await Contar(factory, db => db.Partidas));
            Assert.Equal(0, await Contar(factory, db => db.RegistrosAuditoria.Where(a => a.Modulo == "Contabilidad")));
        });
    }

    [Fact]
    public async Task Deshacer_BorraSoloLasPartidasDeLaPlanillaDeLaSucursal_YLaSucursalNoVeLaCajaDeOtra()
    {
        await WithDatabase("ImpDeshacer", Encendido, async factory =>
        {
            await SetFlag(factory, Sf, true);
            await SetFlag(factory, Ba, true);
            var movSf = await SeedMovimiento(factory, Sf, Hoy.AddDays(-3), TipoMovimiento.Retiro, MonedaCaja.USD, 300m);
            await SeedMovimiento(factory, Ba, Hoy.AddDays(-4), TipoMovimiento.Retiro, MonedaCaja.USD, 999m);
            var planillaSf = new PlanillaSintetica()
                .Movimiento("Gastos operativos", Hoy.AddDays(5), "Pendiente", "USD", usd: 100m)
                .Movimiento("Gastos operativos", Hoy.AddDays(-3), "Conciliada", "USD", usd: 300m, estado: "Pagado")
                .Movimiento("Gastos operativos", Hoy.AddDays(-4), "Solo en la caja de BA", "USD", usd: 999m, estado: "Pagado").Bytes();
            using var sf = await LoginAdmin(factory, Sf);
            using var ba = await LoginAdmin(factory, Ba);
            var r = await Json(await Subir(sf, "importar", planillaSf, confirmo: true));
            Destino(r, 6, "SinMovimiento");
            Assert.True((await sf.PostAsJsonAsync("/api/contabilidad/partidas", new
            {
                rubro = "GastoOperativo", fecha = Hoy.AddDays(9), concepto = "Manual", moneda = "ARS", importe = 1_000m
            })).IsSuccessStatusCode);
            await Subir(ba, "importar", new PlanillaSintetica().Movimiento("Impuestos", Hoy.AddDays(2), "De BA", "ARS", arsDirecto: 5m).Bytes(), confirmo: true);
            var movimientos = await Contar(factory, db => db.MovimientosCaja);
            Assert.Equal(4, await Contar(factory, db => db.Partidas));

            var deshacer = await sf.PostAsJsonAsync("/api/contabilidad/importador/deshacer", new { confirmo = true });
            var resultado = await Json(deshacer);
            Assert.Equal(2, resultado.GetProperty("eliminadas").GetInt32());
            Assert.Equal(1, resultado.GetProperty("desconciliadas").GetInt32());
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var quedan = await db.Partidas.IgnoreQueryFilters().OrderBy(p => p.Concepto).Select(p => new { p.Concepto, p.SucursalId }).ToListAsync();
            Assert.Equal([new { Concepto = "De BA", SucursalId = Ba }, new { Concepto = "Manual", SucursalId = Sf }], quedan);
            Assert.Equal(movimientos, await Contar(factory, x => x.MovimientosCaja));
            Assert.True(await db.MovimientosCaja.IgnoreQueryFilters().AnyAsync(m => m.Id == movSf));
            Assert.True(await db.RegistrosAuditoria.AnyAsync(a => a.Accion == ImportadorPlanillaService.AccionDeshacer && a.SucursalId == Sf));

            // Después de deshacer, importar de nuevo vuelve a crear todo (no quedan huellas viejas).
            var otraVez = await Json(await Subir(sf, "importar", planillaSf, confirmo: true));
            Assert.Equal(1, Resumen(otraVez)["NuevaPendiente"]); Assert.Equal(1, Resumen(otraVez)["Conciliada"]);
        });
    }

    // ── Fase 3a: comisión de cobro ────────────────────────────────────────────
    [Fact]
    public async Task Comision_SeGuardaEnLaPartida_EsIdempotente_YSeActualizaSiCambiaLoPagado()
    {
        await WithDatabase("ImpComision", Encendido, async factory =>
        {
            await SetFlag(factory, Sf, true);
            byte[] Planilla(decimal pagado) => new PlanillaSintetica()
                .Fila("Ventas confirmadas", (RolColumna.Cliente, "CON COMISION"), (RolColumna.Fecha, Hoy.AddDays(5)), (RolColumna.ImporteVentaOriginal, 6_100m),
                    (RolColumna.ImportePagado, pagado), (RolColumna.ImporteUsd, 850m), (RolColumna.Moneda, "USD"), (RolColumna.Estado, "Pendiente"))
                .Fila("Ventas confirmadas", (RolColumna.Cliente, "SIN COMISION"), (RolColumna.Fecha, Hoy.AddDays(6)), (RolColumna.ImporteUsd, 400m),
                    (RolColumna.Moneda, "USD"), (RolColumna.Estado, "Pendiente"))
                .Bytes();
            using var admin = await LoginAdmin(factory, Sf);
            var antes = await Conteos(factory);

            var analisis = await Json(await Subir(admin, "analizar", Planilla(5_250m)));
            var reportada = Assert.Single(analisis.GetProperty("comisiones").EnumerateArray());
            Assert.Equal((850m, 6_100m, false), (reportada.GetProperty("importe").GetDecimal(), reportada.GetProperty("importeVenta").GetDecimal(), reportada.GetProperty("guardada").GetBoolean()));
            Assert.Equal(0, await Contar(factory, db => db.Partidas));

            var v1 = await Json(await Subir(admin, "importar", Planilla(5_250m), confirmo: true));
            Assert.Equal(2, Resumen(v1)["NuevaPendiente"]);
            Assert.True(Assert.Single(v1.GetProperty("comisiones").EnumerateArray()).GetProperty("guardada").GetBoolean());
            async Task<(decimal? Venta, decimal? Comision, decimal Importe)> Guardado(string concepto)
            {
                await using var scope = factory.Services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var p = await db.Partidas.IgnoreQueryFilters().SingleAsync(x => x.Concepto == concepto);
                return (p.ImporteVenta, p.Comision, p.Importe);
            }
            Assert.Equal((6_100m, 850m, 850m), await Guardado("CON COMISION"));
            Assert.Equal((null, null, 400m), await Guardado("SIN COMISION"));

            // La misma planilla otra vez: nada cambia.
            var v2 = await Json(await Subir(admin, "importar", Planilla(5_250m), confirmo: true));
            Assert.Equal(2, Resumen(v2)["YaImportada"]);
            var analisisGuardada = await Json(await Subir(admin, "analizar", Planilla(5_250m)));
            Assert.True(Assert.Single(analisisGuardada.GetProperty("comisiones").EnumerateArray()).GetProperty("guardada").GetBoolean());

            // Cambia lo pagado al proveedor: la pendiente sin tocar se actualiza (el importe del cobro no cambia).
            var v3 = await Json(await Subir(admin, "importar", Planilla(5_300m), confirmo: true));
            Assert.Equal("Actualizada", Fila(v3, 4, "Ventas confirmadas").GetProperty("destino").GetString());
            Assert.Equal("YaImportada", Fila(v3, 5, "Ventas confirmadas").GetProperty("destino").GetString());
            Assert.Contains("comisión", Fila(v3, 4, "Ventas confirmadas").GetProperty("motivo").GetString());
            Assert.Equal((6_100m, 800m, 850m), await Guardado("CON COMISION"));

            var despues = await Conteos(factory);
            Assert.Equal(antes with { Partidas = 2, Auditoria = despues.Auditoria }, despues);
        });
    }

    // ── Ayudas ────────────────────────────────────────────────────────────────

    private sealed record ConteosBase(int Partidas, int Auditoria, int Ventas, int Cuotas, int Movimientos, int Gastos, int Cobros);

    private static async Task<ConteosBase> Conteos(BranchApiFactory factory) => new(
        await Contar(factory, db => db.Partidas), await Contar(factory, db => db.RegistrosAuditoria), await Contar(factory, db => db.Ventas),
        await Contar(factory, db => db.Cuotas), await Contar(factory, db => db.MovimientosCaja), await Contar(factory, db => db.Gastos),
        await Contar(factory, db => db.CobrosVenta));

    private static async Task<int> Contar<T>(BranchApiFactory factory, Func<AppDbContext, IQueryable<T>> q) where T : class
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await q(db).IgnoreQueryFilters().CountAsync();
    }

    private static async Task<HttpResponseMessage> Subir(HttpClient client, string accion, byte[] bytes, bool confirmo = false,
        string nombre = "planilla.xlsx", bool sinEncabezado = false, string? formato = null, bool fueraDeCaja = false)
    {
        var form = new MultipartFormDataContent();
        var archivo = new ByteArrayContent(bytes);
        archivo.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        form.Add(archivo, "archivo", nombre);
        if (confirmo) form.Add(new StringContent("true"), "confirmo");
        if (fueraDeCaja) form.Add(new StringContent("true"), "fueraDeCaja");
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/contabilidad/importador/{accion}{(formato is null ? "" : $"?formato={formato}")}") { Content = form };
        if (!sinEncabezado) request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        var texto = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {texto}");
        return JsonDocument.Parse(texto).RootElement.Clone();
    }

    private static Dictionary<string, int> Resumen(JsonElement r) =>
        r.GetProperty("resumen").EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetInt32());

    private static IEnumerable<JsonElement> Filas(JsonElement r) => r.GetProperty("filas").EnumerateArray();

    private static JsonElement Fila(JsonElement r, int fila, string hoja = "Gastos operativos") =>
        Filas(r).Single(f => f.GetProperty("fila").GetInt32() == fila && f.GetProperty("hoja").GetString() == hoja);

    private static void Destino(JsonElement r, int fila, string destino) =>
        Assert.Equal(destino, Fila(r, fila).GetProperty("destino").GetString());

    private static async Task SetFlag(BranchApiFactory factory, Guid sucursal, bool valor)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Sucursales.Where(x => x.Id == sucursal).ExecuteUpdateAsync(s => s.SetProperty(x => x.UsaContabilidad, valor));
    }

    private static async Task Ejecutar(BranchApiFactory factory, string sql)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.ExecuteSqlRawAsync(sql);
    }

    private static async Task<Guid> SeedMovimiento(BranchApiFactory factory, Guid sucursal, DateOnly dia, TipoMovimiento tipo, MonedaCaja moneda,
        decimal importe, Action<MovimientoCaja>? extra = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var m = new MovimientoCaja
        {
            SucursalId = sucursal, Tipo = tipo, Fecha = FlujoDiarioService.InicioDia(dia).AddHours(12), MonedaCobro = moneda, ImporteMonedaCobro = importe,
            Monto = moneda == MonedaCaja.USD ? importe : Math.Round(importe / 1_250m, 2), CotizacionAplicada = moneda == MonedaCaja.ARS ? 1_250m : null,
            Concepto = "Test", Usuario = "test"
        };
        extra?.Invoke(m);
        db.MovimientosCaja.Add(m);
        await db.SaveChangesAsync();
        return m.Id;
    }

    private static async Task<(Guid Venta, List<Guid> Cuotas)> SeedVenta(BranchApiFactory factory, Guid sucursal, string nombre, string apellido,
        decimal total, DateOnly fecha, (int Numero, decimal Importe, DateOnly Vence)[] cuotas, int pagadas = 0)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var deposito = sucursal == Sf ? SeedData.SanFranciscoDepositoId : SeedData.BuenosAiresDepositoId;
        var cliente = NewClient(sucursal, apellido); cliente.Nombre = nombre; db.Clientes.Add(cliente);
        var producto = NewProduct(deposito, "imp"); db.TiposCesped.Add(producto);
        var tax = await db.AlicuotasIva.FirstAsync();
        var venta = NewSale(sucursal, deposito, cliente.Id, producto.Id, tax.Id);
        venta.FormaPago = FormaPago.Cuotas; venta.PrecioTotal = total; venta.FechaVenta = fecha;
        db.Ventas.Add(venta);
        var ids = new List<Guid>();
        foreach (var (numero, importe, vence) in cuotas)
        {
            var c = NewInstallment(sucursal, deposito, venta.Id, cliente.Id, numero);
            c.ImportePactado = importe; c.FechaVencimiento = vence;
            if (numero <= pagadas) { c.ImportePagado = importe; c.Estado = EstadoCuota.Pagada; c.FechaPago = vence; }
            db.Cuotas.Add(c); ids.Add(c.Id);
        }
        await db.SaveChangesAsync();
        return (venta.Id, ids);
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

    private static async Task WithDatabase(string prefix, IReadOnlyDictionary<string, string?>? settings, Func<BranchApiFactory, Task> test)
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
