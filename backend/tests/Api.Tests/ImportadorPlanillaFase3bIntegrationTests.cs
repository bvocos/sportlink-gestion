using System.Net.Http.Json;
using System.Text.Json;
using Api.Features.Contabilidad.Importador;
using Api.Shared.Common;
using Api.Shared.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Api.Tests.BranchTestHost;

namespace Api.Tests;

/// <summary>Fase 3b: opción "Guardar los hechos sin movimiento de Caja como registros fuera de Caja".</summary>
public sealed partial class ImportadorPlanillaIntegrationTests
{
    [Fact]
    public async Task FueraDeCaja_Apagada_ComoAntes_Encendida_GuardaRegistros_SinTocarCaja_EsIdempotente_YDespuesConcilia()
    {
        await WithDatabase("ImpFueraDeCaja", Encendido, async factory =>
        {
            await SetFlag(factory, Sf, true);
            await SeedMovimiento(factory, Sf, Hoy.AddDays(-2), TipoMovimiento.Retiro, MonedaCaja.USD, 300m);
            await SeedMovimiento(factory, Sf, Hoy.AddDays(-1), TipoMovimiento.Retiro, MonedaCaja.USD, 300m);
            var bytes = new PlanillaSintetica()
                .Movimiento("Gastos operativos", Hoy.AddDays(-3), "Sin movimiento", "USD", usd: 200m, estado: "Pagado")
                .Movimiento("Gastos operativos", Hoy.AddDays(-2), "Ambigua", "USD", usd: 300m, estado: "Pagado")
                .Movimiento("Gastos operativos", Hoy.AddDays(5), "Pendiente", "USD", usd: 50m)
                .Movimiento("Gastos operativos", Hoy.AddDays(6), "Anulada", "USD", usd: 10m, estado: "Anulado")
                .Movimiento("Gastos importación", Hoy.AddDays(-4), "Flete", "ARS", arsManual: 125_000m, estado: "Pagado")
                .Bytes();
            using var admin = await LoginAdmin(factory, Sf);
            var antes = await Conteos(factory);

            // Apagada (por defecto): igual que antes.
            var apagada = await Json(await Subir(admin, "analizar", bytes));
            Destino(apagada, 4, "SinMovimiento"); Destino(apagada, 5, "Ambigua"); Destino(apagada, 7, "Anulada");
            Assert.False(apagada.GetProperty("guardarFueraDeCaja").GetBoolean());
            Assert.Empty(apagada.GetProperty("fueraDeCaja").EnumerateArray());

            // Encendida: los hechos sin movimiento quedan como registros; ambiguas y anuladas igual. Analizar no escribe.
            var analisis = await Json(await Subir(admin, "analizar", bytes, fueraDeCaja: true));
            Destino(analisis, 4, "FueraDeCaja"); Destino(analisis, 5, "Ambigua"); Destino(analisis, 6, "NuevaPendiente"); Destino(analisis, 7, "Anulada");
            Assert.Equal("FueraDeCaja", Fila(analisis, 4, "Gastos importación").GetProperty("destino").GetString());
            Assert.True(analisis.GetProperty("guardarFueraDeCaja").GetBoolean());
            var totales = analisis.GetProperty("fueraDeCaja").EnumerateArray()
                .Select(t => (t.GetProperty("rubro").GetString(), t.GetProperty("moneda").GetString(), t.GetProperty("cantidad").GetInt32(), t.GetProperty("total").GetDecimal()))
                .OrderBy(t => t.Item1).ToList();
            Assert.Equal([("GastoImportacion", "ARS", 1, 125_000m), ("GastoOperativo", "USD", 1, 200m)], totales);
            Assert.Equal(antes, await Conteos(factory));
            var csv = await (await Subir(admin, "analizar", bytes, formato: "csv", fueraDeCaja: true)).Content.ReadAsStringAsync();
            Assert.Contains("Registros fuera de Caja", csv);

            var importado = await Json(await Subir(admin, "importar", bytes, confirmo: true, fueraDeCaja: true));
            Assert.Equal(4, importado.GetProperty("creadas").GetArrayLength()); // 2 registros, la pendiente y la anulada
            var despues = await Conteos(factory);
            Assert.Equal(antes with { Partidas = 4, Auditoria = despues.Auditoria }, despues); // Caja, Ventas, Cuotas, Gastos y cobros, iguales
            Guid registro;
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var p = await db.Partidas.IgnoreQueryFilters().SingleAsync(x => x.Concepto == "Sin movimiento");
                Assert.Equal((EstadoPartida.Realizada, true, (Guid?)null, "planilla:Gastos operativos:4"), (p.Estado, p.FueraDeCaja, p.MovimientoCajaId, p.ExternalKey));
                registro = p.Id;
                Assert.True((await db.Partidas.IgnoreQueryFilters().SingleAsync(x => x.Concepto == "Flete")).FueraDeCaja);
                Assert.False((await db.Partidas.IgnoreQueryFilters().SingleAsync(x => x.Concepto == "Pendiente")).FueraDeCaja);
                Assert.Contains("\"guardarFueraDeCaja\":true", (await db.RegistrosAuditoria.SingleAsync(a => a.Entidad == ImportadorPlanillaService.EntidadAuditoria)).DetalleJson);
            }

            // Reimportar, con o sin la opción: no duplica y el registro queda como está.
            foreach (var opcion in new[] { true, false })
            {
                var otraVez = await Json(await Subir(admin, "importar", bytes, confirmo: true, fueraDeCaja: opcion));
                Destino(otraVez, 4, "YaImportada"); Destino(otraVez, 5, "Ambigua");
                Assert.Equal(0, otraVez.GetProperty("creadas").GetArrayLength());
                Assert.Equal(4, await Contar(factory, db => db.Partidas));
            }

            // Aparece el movimiento en Caja: la próxima importación lo concilia (deja de ser un registro), sin duplicar.
            var mov = await SeedMovimiento(factory, Sf, Hoy.AddDays(-3), TipoMovimiento.Retiro, MonedaCaja.USD, 200m);
            var conciliada = await Json(await Subir(admin, "importar", bytes, confirmo: true, fueraDeCaja: true));
            Destino(conciliada, 4, "Conciliada");
            Assert.Equal(4, await Contar(factory, db => db.Partidas));
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var p = await db.Partidas.IgnoreQueryFilters().SingleAsync(x => x.Id == registro);
                Assert.Equal((EstadoPartida.Realizada, false, (Guid?)mov), (p.Estado, p.FueraDeCaja, p.MovimientoCajaId));
            }
            Assert.Equal(antes.Movimientos + 1, (await Conteos(factory)).Movimientos); // solo el que sembró el test
        });
    }

    [Fact]
    public async Task FueraDeCaja_PendienteQuePasaAHecho_SeVuelveRegistro_YUnRegistroEditadoAManoQuedaProtegido()
    {
        await WithDatabase("ImpFueraDeCajaEditado", Encendido, async factory =>
        {
            await SetFlag(factory, Sf, true);
            byte[] Planilla(string estadoA) => new PlanillaSintetica()
                .Movimiento("Gastos operativos", Hoy.AddDays(-2), "A", "USD", usd: 100m, estado: estadoA)
                .Movimiento("Gastos operativos", Hoy.AddDays(-3), "B", "USD", usd: 70m, estado: "Pagado")
                .Bytes();
            using var admin = await LoginAdmin(factory, Sf);
            var v1 = await Json(await Subir(admin, "importar", Planilla("Pendiente"), confirmo: true, fueraDeCaja: true));
            Destino(v1, 4, "NuevaPendiente"); Destino(v1, 5, "FueraDeCaja");

            var idB = Fila(v1, 5).GetProperty("partidaId").GetGuid();
            var editado = await admin.PutAsJsonAsync($"/api/contabilidad/partidas/{idB}", new
            {
                rubro = "GastoOperativo", fecha = Hoy.AddDays(-3), concepto = "B", moneda = "USD", importe = 75m
            });
            Assert.True(editado.IsSuccessStatusCode, await editado.Content.ReadAsStringAsync());

            var v2 = await Json(await Subir(admin, "importar", Planilla("Pagado"), confirmo: true, fueraDeCaja: true));
            Destino(v2, 4, "FueraDeCaja"); Destino(v2, 5, "Protegida");
            Assert.Equal(2, await Contar(factory, db => db.Partidas));
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var a = await db.Partidas.IgnoreQueryFilters().SingleAsync(x => x.Concepto == "A");
            Assert.Equal((EstadoPartida.Realizada, true), (a.Estado, a.FueraDeCaja));
            var b = await db.Partidas.IgnoreQueryFilters().SingleAsync(x => x.Id == idB);
            Assert.Equal((75m, true), (b.Importe, b.FueraDeCaja));
            Assert.Equal(0, await db.MovimientosCaja.IgnoreQueryFilters().CountAsync());

            // Y con la opción apagada el registro sigue protegido / igual.
            var v3 = await Json(await Subir(admin, "importar", Planilla("Pagado"), confirmo: true));
            Destino(v3, 4, "YaImportada"); Destino(v3, 5, "Protegida");
        });
    }
}
