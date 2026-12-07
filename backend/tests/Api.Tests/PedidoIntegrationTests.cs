using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Api.Features.Auth;
using Api.Features.Pedidos;
using Api.Shared.Common;
using Api.Shared.Database;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Api.Tests.BranchTestHost;

namespace Api.Tests;

/// <summary>
/// Módulo de Pedidos: se habilita por sucursal (UsaPedidos) y solo sin importaciones. Buenos Aires arma el pedido
/// por producto + color y al recibirlo ingresa stock por variante, sin código de importación.
/// </summary>
public sealed class PedidoIntegrationTests
{
    private static readonly Guid Sf = SeedData.SanFranciscoSucursalId;
    private static readonly Guid Ba = SeedData.BuenosAiresSucursalId;
    private static readonly Guid DepositoBa = SeedData.BuenosAiresDepositoId;
    private static readonly Guid DepositoSf = SeedData.SanFranciscoDepositoId;
    private const string Hoy = "2026-12-07";

    private sealed record Escenario(Guid ConColores, Guid SinColores, Guid ConLotes, Guid DepositoSinControl, Guid DepositoSecundario, Guid ProductoSf);

    // ── Estados ─────────────────────────────────────────────────────────────────
    [Fact]
    public async Task Flujo_CrearEditarEnviarReabrirCancelarYEliminar_RespetaLosEstados()
    {
        await WithDatabase("SportlinkPedidosEstados", async factory =>
        {
            var e = await Seed(factory);
            using var admin = await LoginAdmin(factory, Ba);

            // Alta: proveedor vacío → "Sportlink"; número correlativo.
            var p1 = await Crear(admin, Pedido(null, Linea(e.ConColores, "verde", 100.5m, "para Sky Curt")));
            Assert.Equal(1, p1.GetProperty("numero").GetInt32());
            var id = p1.GetProperty("id").GetGuid();
            var detalle = await Detalle(admin, id);
            Assert.Equal("Sportlink", detalle.GetProperty("proveedor").GetString());
            Assert.Equal("Abierto", detalle.GetProperty("estado").GetString());
            var linea = Assert.Single(detalle.GetProperty("lineas").EnumerateArray());
            Assert.Equal("Verde", linea.GetProperty("color").GetString()); // normalizado al valor configurado
            Assert.Equal("para Sky Curt", linea.GetProperty("nota").GetString());

            // Un pedido abierto sin líneas no se puede enviar.
            var vacio = (await Crear(admin, Pedido("Otro"))).GetProperty("id").GetGuid();
            await AssertConflict(admin.PostAsync($"/api/pedidos/{vacio}/enviar", null), PedidoEndpoints.SinLineasParaEnviar);

            // Edición: reemplaza las líneas.
            Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"/api/pedidos/{id}", Pedido("Proveedor X",
                Linea(e.ConColores, "Azul", 50, null), Linea(e.SinColores, null, 20, null)))).StatusCode);
            detalle = await Detalle(admin, id);
            Assert.Equal("Proveedor X", detalle.GetProperty("proveedor").GetString());
            Assert.Equal(70m, detalle.GetProperty("totalM2").GetDecimal());
            Assert.Equal(2, detalle.GetProperty("lineas").GetArrayLength());

            // Enviar → no se puede eliminar más; se puede editar y reabrir.
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/pedidos/{id}/enviar", null)).StatusCode);
            Assert.Equal("Enviado", (await Detalle(admin, id)).GetProperty("estado").GetString());
            await AssertConflict(admin.PostAsync($"/api/pedidos/{id}/enviar", null), "El pedido ya fue enviado.");
            Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"/api/pedidos/{id}", Pedido("Proveedor X",
                Linea(e.ConColores, "Azul", 60, null)))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/pedidos/{id}/reabrir", null)).StatusCode);
            Assert.Equal("Abierto", (await Detalle(admin, id)).GetProperty("estado").GetString());
            await AssertConflict(admin.PostAsync($"/api/pedidos/{id}/reabrir", null), "Solo se pueden reabrir pedidos enviados.");
            await AssertConflict(admin.DeleteAsync($"/api/pedidos/{id}"), PedidoEndpoints.SoloAbiertoSinEnviar);

            // Cancelar con motivo → no se edita, no se envía, no se recibe, no se elimina.
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/api/pedidos/{id}/cancelar", new { motivo = "Lo pidió otro" })).StatusCode);
            detalle = await Detalle(admin, id);
            Assert.Equal("Cancelado", detalle.GetProperty("estado").GetString());
            Assert.Equal("Lo pidió otro", detalle.GetProperty("motivoCancelacion").GetString());
            await AssertConflict(admin.PutAsJsonAsync($"/api/pedidos/{id}", Pedido("X", Linea(e.SinColores, null, 1, null))), "El pedido ya fue cancelado.");
            await AssertConflict(admin.PostAsync($"/api/pedidos/{id}/enviar", null), "El pedido ya fue cancelado.");
            await AssertConflict(admin.PostAsJsonAsync($"/api/pedidos/{id}/recepcion", Recepcion(DepositoBa, Recibe(e.SinColores, null, 1))), "El pedido ya fue cancelado.");
            await AssertConflict(admin.DeleteAsync($"/api/pedidos/{id}"), PedidoEndpoints.SoloAbiertoSinEnviar);

            // Un pedido abierto que nunca se envió sí se elimina.
            Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/pedidos/{vacio}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/pedidos/{vacio}")).StatusCode);

            // Listado con filtros.
            var lista = await admin.GetFromJsonAsync<JsonElement>("/api/pedidos?estado=Cancelado");
            Assert.Equal(1, lista.GetProperty("total").GetInt32());
            Assert.Equal(1, (await admin.GetFromJsonAsync<JsonElement>("/api/pedidos?buscar=proveedor%20x")).GetProperty("total").GetInt32());
            Assert.Equal(0, (await admin.GetFromJsonAsync<JsonElement>("/api/pedidos?estado=Abierto")).GetProperty("total").GetInt32());
        });
    }

    // ── Habilitación y aislamiento ─────────────────────────────────────────────
    [Fact]
    public async Task ModuloDeshabilitado_Devuelve409_YCadaSucursalTieneSusPedidosYSuNumeracion()
    {
        await WithDatabase("SportlinkPedidosAislamiento", async factory =>
        {
            var e = await Seed(factory);
            using var sf = await LoginAdmin(factory, Sf);
            var mensaje = SucursalConfigService.PedidosDeshabilitados;
            var id = Guid.NewGuid();
            await AssertConflict(sf.GetAsync("/api/pedidos"), mensaje);
            await AssertConflict(sf.GetAsync($"/api/pedidos/{id}"), mensaje);
            await AssertConflict(sf.GetAsync($"/api/pedidos/{id}/pdf"), mensaje);
            await AssertConflict(sf.PostAsJsonAsync("/api/pedidos", Pedido(null)), mensaje);
            await AssertConflict(sf.PutAsJsonAsync($"/api/pedidos/{id}", Pedido(null)), mensaje);
            await AssertConflict(sf.PostAsync($"/api/pedidos/{id}/enviar", null), mensaje);
            await AssertConflict(sf.PostAsync($"/api/pedidos/{id}/reabrir", null), mensaje);
            await AssertConflict(sf.PostAsJsonAsync($"/api/pedidos/{id}/cancelar", new { }), mensaje);
            await AssertConflict(sf.DeleteAsync($"/api/pedidos/{id}"), mensaje);
            await AssertConflict(sf.PostAsJsonAsync($"/api/pedidos/{id}/recepcion", Recepcion(DepositoSf)), mensaje);
            Assert.False((await sf.GetFromJsonAsync<JsonElement>("/api/auth/me")).GetProperty("usaPedidos").GetBoolean());

            using var ba = await LoginAdmin(factory, Ba);
            Assert.True((await ba.GetFromJsonAsync<JsonElement>("/api/auth/me")).GetProperty("usaPedidos").GetBoolean());
            var pedidoBa = (await Crear(ba, Pedido(null, Linea(e.ConColores, "Verde", 10, null)))).GetProperty("id").GetGuid();
            Assert.Equal(2, (await Crear(ba, Pedido(null))).GetProperty("numero").GetInt32());

            // Habilitar San Francisco (sin importaciones, solo para el test): numeración propia y no ve los de BA.
            await SetFlags(factory, Sf, usaImportaciones: false, usaPedidos: true);
            Assert.Equal(1, (await Crear(sf, Pedido(null, Linea(e.ProductoSf, null, 5, null)))).GetProperty("numero").GetInt32());
            Assert.Equal(1, (await sf.GetFromJsonAsync<JsonElement>("/api/pedidos")).GetProperty("total").GetInt32());
            Assert.Equal(HttpStatusCode.NotFound, (await sf.GetAsync($"/api/pedidos/{pedidoBa}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await sf.PostAsync($"/api/pedidos/{pedidoBa}/enviar", null)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await sf.DeleteAsync($"/api/pedidos/{pedidoBa}")).StatusCode);
            // Un producto de otra sucursal no se puede pedir.
            Assert.Equal(HttpStatusCode.BadRequest, (await sf.PostAsJsonAsync("/api/pedidos", Pedido(null, Linea(e.SinColores, null, 1, null)))).StatusCode);
            Assert.Equal(2, (await ba.GetFromJsonAsync<JsonElement>("/api/pedidos")).GetProperty("total").GetInt32());

            // Usuario sin sucursal habilitada: también 409.
            await SetFlags(factory, Ba, usaImportaciones: false, usaPedidos: false);
            await AssertConflict(ba.GetAsync("/api/pedidos"), mensaje);
        });
    }

    [Fact]
    public async Task Sucursal_NoPermiteUsaPedidosJuntoConImportaciones()
    {
        await WithDatabase("SportlinkPedidosFlag", async factory =>
        {
            await Seed(factory);
            using var admin = await LoginAdmin(factory, Ba);
            // San Francisco usa importaciones: no se puede activar pedidos.
            var activarSf = await admin.PutAsJsonAsync($"/api/sucursales/{Sf}", await SucursalBody(admin, Sf, new() { ["usaPedidos"] = true }));
            Assert.Equal(HttpStatusCode.BadRequest, activarSf.StatusCode);
            Assert.Equal(SucursalConfigService.PedidosSoloSinImportaciones,
                (await activarSf.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors").GetProperty("usaPedidos")[0].GetString());
            // Buenos Aires ya tiene pedidos: no se puede volver a activar importaciones.
            var importacionesBa = await admin.PutAsJsonAsync($"/api/sucursales/{Ba}", await SucursalBody(admin, Ba, new() { ["usaImportaciones"] = true }));
            Assert.Equal(HttpStatusCode.BadRequest, importacionesBa.StatusCode);
            // Guardar la sucursal sin mandar usaPedidos (cliente anterior) no lo apaga.
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/sucursales/{Ba}", await SucursalBody(admin, Ba, new()))).StatusCode);
            var ba = await Sucursal(admin, Ba);
            Assert.True(ba.GetProperty("usaPedidos").GetBoolean());
            Assert.False(ba.GetProperty("usaImportaciones").GetBoolean());
            // Apagar pedidos y activar importaciones juntos sí se permite.
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/sucursales/{Ba}", await SucursalBody(admin, Ba,
                new() { ["usaPedidos"] = false, ["usaImportaciones"] = true }))).StatusCode);
            // Alta de sucursal con ambos activos → rechazo.
            var alta = await admin.PostAsJsonAsync("/api/sucursales", new { nombre = "Nueva", usaImportaciones = true, usaPedidos = true, activo = true });
            Assert.Equal(HttpStatusCode.BadRequest, alta.StatusCode);
        });
    }

    // ── Validaciones ───────────────────────────────────────────────────────────
    [Fact]
    public async Task Validaciones_DeLineasDelPedido()
    {
        await WithDatabase("SportlinkPedidosValidaciones", async factory =>
        {
            var e = await Seed(factory);
            using var admin = await LoginAdmin(factory, Ba);
            async Task<JsonElement> Errores(object body)
            {
                var r = await admin.PostAsJsonAsync("/api/pedidos", body);
                Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
                return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
            }
            Assert.Contains("se controla por lotes", (await Errores(Pedido(null, Linea(e.ConLotes, null, 10, null)))).GetProperty("lineas[0].tipoCespedId")[0].GetString());
            Assert.Contains("Seleccioná un color", (await Errores(Pedido(null, Linea(e.ConColores, "Rojo", 10, null)))).GetProperty("lineas[0].color")[0].GetString());
            Assert.Contains("Seleccioná un color", (await Errores(Pedido(null, Linea(e.ConColores, null, 10, null)))).GetProperty("lineas[0].color")[0].GetString());
            Assert.Contains("no tiene colores", (await Errores(Pedido(null, Linea(e.SinColores, "Verde", 10, null)))).GetProperty("lineas[0].color")[0].GetString());
            Assert.True((await Errores(Pedido(null, Linea(e.SinColores, null, 0, null)))).TryGetProperty("lineas[0].cantidadM2", out _));
            Assert.True((await Errores(Pedido(null, Linea(e.SinColores, null, -3, null)))).TryGetProperty("lineas[0].cantidadM2", out _));
            Assert.Contains("2 decimales", (await Errores(Pedido(null, Linea(e.SinColores, null, 1.234m, null)))).GetProperty("lineas[0].cantidadM2")[0].GetString());
            Assert.True((await Errores(Pedido(null, Linea(e.SinColores, null, 1, new string('n', 201))))).TryGetProperty("lineas[0].nota", out _));
            Assert.True((await Errores(new { fecha = Hoy, proveedor = new string('p', 151), lineas = Array.Empty<object>() })).TryGetProperty("proveedor", out _));
            Assert.True((await Errores(new { fecha = Hoy, observaciones = new string('o', 501), lineas = Array.Empty<object>() })).TryGetProperty("observaciones", out _));
            var muchas = Enumerable.Range(0, 101).Select(i => Linea(e.SinColores, null, 1, null)).ToArray();
            Assert.Contains("hasta 100 líneas", (await Errores(Pedido(null, muchas))).GetProperty("lineas")[0].GetString());
            // 100 líneas distintas no se pueden armar con estos productos; 2 decimales exactos y otros colores sí.
            Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/pedidos", Pedido(null,
                Linea(e.ConColores, "Verde", 1.25m, null), Linea(e.ConColores, "Azul", 2, null), Linea(e.SinColores, null, 3, null)))).StatusCode);
        });
    }

    // ── Recepción ──────────────────────────────────────────────────────────────
    [Fact]
    public async Task LineasRepetidas_DelMismoProductoYColor_SeAceptanAlCrearYEditar()
    {
        await WithDatabase("SportlinkPedidosRepetidas", async factory =>
        {
            var e = await Seed(factory);
            using var admin = await LoginAdmin(factory, Ba);
            var id = (await Crear(admin, Pedido(null,
                Linea(e.ConColores, "Verde", 100, "para Sky Curt"), Linea(e.ConColores, "VERDE", 50, "para Pérez")))).GetProperty("id").GetGuid();
            var lineas = (await Detalle(admin, id)).GetProperty("lineas").EnumerateArray().ToList();
            Assert.Equal([0, 1], lineas.Select(x => x.GetProperty("orden").GetInt32()));
            Assert.Equal(["para Sky Curt", "para Pérez"], lineas.Select(x => x.GetProperty("nota").GetString()));
            Assert.All(lineas, x => Assert.Equal("Verde", x.GetProperty("color").GetString()));
            Assert.Equal(2, lineas.Select(x => x.GetProperty("id").GetGuid()).Distinct().Count());

            // La edición también permite repetidos y respeta el orden enviado.
            Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"/api/pedidos/{id}", Pedido(null,
                Linea(e.SinColores, null, 10, "A"), Linea(e.ConColores, "Verde", 5, "B"), Linea(e.SinColores, null, 20, "C")))).StatusCode);
            lineas = (await Detalle(admin, id)).GetProperty("lineas").EnumerateArray().ToList();
            Assert.Equal(["A", "B", "C"], lineas.Select(x => x.GetProperty("nota").GetString()));
            Assert.Equal([10m, 5m, 20m], lineas.Select(x => x.GetProperty("cantidadPedidaM2").GetDecimal()));
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/pedidos/{id}/enviar", null)).StatusCode);
        });
    }

    [Fact]
    public async Task Recepcion_PorLinea_ConLineasRepetidas_CadaUnaConSuCantidadYSuNota()
    {
        await WithDatabase("SportlinkPedidosRecepcion", async factory =>
        {
            var e = await Seed(factory);
            using var admin = await LoginAdmin(factory, Ba);
            var id = (await Crear(admin, Pedido(null,
                Linea(e.ConColores, "Verde", 100, "para Sky Curt"),
                Linea(e.ConColores, "Verde", 50, "para Pérez"),
                Linea(e.ConColores, "Azul", 40, null),
                Linea(e.SinColores, null, 30, null)))).GetProperty("id").GetGuid();
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/pedidos/{id}/enviar", null)).StatusCode);
            var ids = await IdsDeLineas(admin, id);

            // Sky Curt llega de menos, Pérez completo, Azul en 0, el producto sin colores no viene en el body
            // y llega Verde de más en una fila sin id (no se fusiona con las líneas pedidas) y un color no pedido.
            var respuesta = await admin.PostAsJsonAsync($"/api/pedidos/{id}/recepcion", Recepcion(DepositoBa,
                Recibe(e.ConColores, "verde", 80, ids[0]), Recibe(e.ConColores, "Verde", 50, ids[1]), Recibe(e.ConColores, "Azul", 0, ids[2]),
                Recibe(e.ConColores, "Verde", 7), Recibe(e.ConColores, "Negro", 12.5m)));
            Assert.True(respuesta.StatusCode == HttpStatusCode.OK, await respuesta.Content.ReadAsStringAsync());
            var r = await respuesta.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(1, r.GetProperty("numero").GetInt32());
            Assert.Equal(149.5m, r.GetProperty("totalM2").GetDecimal());
            Assert.Equal(4, r.GetProperty("lineasIngresadas").GetInt32());
            var diferencias = r.GetProperty("diferencias").EnumerateArray().ToList();
            Assert.Equal([-20m, -40m, -30m, 7m, 12.5m], diferencias.Select(x => x.GetProperty("diferenciaM2").GetDecimal()));
            Assert.Equal(ids[0], diferencias[0].GetProperty("lineaId").GetGuid());
            Assert.Equal("para Sky Curt", diferencias[0].GetProperty("nota").GetString());
            Assert.DoesNotContain(diferencias, x => x.GetProperty("lineaId").GetGuid() == ids[1]);

            var detalle = await Detalle(admin, id);
            Assert.Equal("Recibido", detalle.GetProperty("estado").GetString());
            Assert.Equal(DepositoBa, detalle.GetProperty("depositoRecepcionId").GetGuid());
            var lineas = detalle.GetProperty("lineas").EnumerateArray().ToList();
            Assert.Equal(6, lineas.Count);
            Assert.Equal([80m, 50m, 0m, 0m, 7m, 12.5m], lineas.Select(x => x.GetProperty("cantidadRecibidaM2").GetDecimal()));
            Assert.Equal([100m, 50m, 40m, 30m, 0m, 0m], lineas.Select(x => x.GetProperty("cantidadPedidaM2").GetDecimal()));
            Assert.Equal([0, 1, 2, 3, 4, 5], lineas.Select(x => x.GetProperty("orden").GetInt32()));
            Assert.Equal("para Pérez", lineas[1].GetProperty("nota").GetString());

            // Un ingreso por fila con cantidad, con PedidoId y la nota de la línea en la observación.
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var movimientos = await db.MovimientosStock.Where(x => x.PedidoId == id).ToListAsync();
                Assert.Equal(4, movimientos.Count);
                Assert.All(movimientos, m =>
                {
                    Assert.Null(m.ImportacionId); Assert.Equal(DepositoBa, m.DepositoId); Assert.Equal(TipoMovimientoStock.Ingreso, m.Tipo);
                });
                var observaciones = movimientos.Select(x => x.Observaciones).ToHashSet();
                Assert.Contains("Recepción de pedido N° 1 · para Sky Curt: Control OK", observaciones);
                Assert.Contains("Recepción de pedido N° 1 · para Pérez: Control OK", observaciones);
                Assert.Equal(2, movimientos.Count(x => x.Observaciones == "Recepción de pedido N° 1: Control OK"));
                Assert.Equal(137m, movimientos.Where(x => x.Color == "Verde").Sum(x => x.CantidadM2));
            }

            // Stock por variante: Verde sube 80 + 50 + 7 (no 130 por línea).
            var variantes = await VariantesBa(admin, e.ConColores);
            Assert.Equal(137m, variantes["Verde"]); Assert.Equal(12.5m, variantes["Negro"]); Assert.False(variantes.ContainsKey("Azul"));

            var historial = await admin.GetFromJsonAsync<JsonElement>($"/api/stock/movimientos?depositoId={DepositoBa}&page=1&pageSize=50");
            Assert.All(historial.GetProperty("items").EnumerateArray(), x => Assert.Equal(1, x.GetProperty("pedidoNumero").GetInt32()));

            // Un pedido recibido ya no se edita, cancela ni recibe de nuevo.
            await AssertConflict(admin.PutAsJsonAsync($"/api/pedidos/{id}", Pedido(null, Linea(e.SinColores, null, 1, null))), "El pedido ya fue recibido.");
            await AssertConflict(admin.PostAsJsonAsync($"/api/pedidos/{id}/cancelar", new { }), "El pedido ya fue recibido.");
            await AssertConflict(admin.PostAsJsonAsync($"/api/pedidos/{id}/recepcion", Recepcion(DepositoBa, Recibe(e.SinColores, null, 1))), "El pedido ya fue recibido.");
            await using (var scope = factory.Services.CreateAsyncScope())
                Assert.Equal(4, await scope.ServiceProvider.GetRequiredService<AppDbContext>().MovimientosStock.CountAsync(x => x.PedidoId == id));
        });
    }

    [Fact]
    public async Task Recepcion_IdsDeLineaInvalidos_400_YPedidoEditado_409_SinIngresarNada()
    {
        await WithDatabase("SportlinkPedidosRecepcionIds", async factory =>
        {
            var e = await Seed(factory);
            using var admin = await LoginAdmin(factory, Ba);
            var id = await PedidoEnviado(admin, e);
            var otro = await PedidoEnviado(admin, e);
            var ids = await IdsDeLineas(admin, id);
            var idsOtro = await IdsDeLineas(admin, otro);
            async Task<JsonElement> Errores(params object[] filas)
            {
                var r = await admin.PostAsJsonAsync($"/api/pedidos/{id}/recepcion", Recepcion(DepositoBa, filas));
                Assert.True(r.StatusCode == HttpStatusCode.BadRequest, await r.Content.ReadAsStringAsync());
                return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
            }
            Assert.Contains("no pertenece", (await Errores(Recibe(e.ConColores, "Verde", 10, ids[0]), Recibe(e.ConColores, "Verde", 5, idsOtro[0])))
                .GetProperty("lineas[1].pedidoLineaId")[0].GetString());
            Assert.Contains("ya figura en la fila 1", (await Errores(Recibe(e.ConColores, "Verde", 10, ids[0]), Recibe(e.ConColores, "Verde", 5, ids[0])))
                .GetProperty("lineas[1].pedidoLineaId")[0].GetString());
            Assert.Contains("no coinciden", (await Errores(Recibe(e.ConColores, "Azul", 10, ids[0]))).GetProperty("lineas[0].pedidoLineaId")[0].GetString());
            Assert.Contains("no coinciden", (await Errores(Recibe(e.SinColores, null, 10, ids[0]))).GetProperty("lineas[0].pedidoLineaId")[0].GetString());

            // Pedido editado entre la carga de la recepción y la confirmación: las líneas cambiaron de id.
            Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"/api/pedidos/{id}", Pedido(null,
                Linea(e.ConColores, "Verde", 100, null), Linea(e.SinColores, null, 35, null)))).StatusCode);
            await AssertConflict(admin.PostAsJsonAsync($"/api/pedidos/{id}/recepcion", Recepcion(DepositoBa,
                Recibe(e.ConColores, "Verde", 100, ids[0]), Recibe(e.SinColores, null, 30, ids[1]))), PedidoEndpoints.PedidoCambio);

            Assert.Equal("Enviado", (await Detalle(admin, id)).GetProperty("estado").GetString());
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(0, await db.MovimientosStock.CountAsync());
            Assert.All(await db.PedidoLineas.IgnoreQueryFilters().ToListAsync(), l => Assert.Null(l.CantidadRecibidaM2));
        });
    }

    [Fact]
    public void ObservacionRecepcion_IncluyeLaNotaYSeTruncaA500()
    {
        Assert.Equal("Recepción de pedido N° 7", PedidoEndpoints.ObservacionRecepcion(7, null));
        Assert.Equal("Recepción de pedido N° 7: Control OK", PedidoEndpoints.ObservacionRecepcion(7, " Control OK "));
        Assert.Equal("Recepción de pedido N° 7 · para Pérez", PedidoEndpoints.ObservacionRecepcion(7, "  ", "para Pérez"));
        Assert.Equal("Recepción de pedido N° 7 · para Pérez: Control OK", PedidoEndpoints.ObservacionRecepcion(7, "Control OK", " para Pérez "));
        var larga = PedidoEndpoints.ObservacionRecepcion(7, new string('o', 500), new string('n', 200));
        Assert.Equal(500, larga.Length);
        Assert.StartsWith("Recepción de pedido N° 7 · nnn", larga);
        Assert.EndsWith("…", larga);
    }

    [Fact]
    public async Task Recepcion_ConErrorEnLaUltimaLinea_NoCargaNadaYElPedidoSigueEnviado()
    {
        await WithDatabase("SportlinkPedidosAtomicidad", async factory =>
        {
            var e = await Seed(factory);
            using var admin = await LoginAdmin(factory, Ba);
            var id = await PedidoEnviado(admin, e);
            async Task Rechazo(HttpStatusCode esperado, object body) =>
                Assert.Equal(esperado, (await admin.PostAsJsonAsync($"/api/pedidos/{id}/recepcion", body)).StatusCode);
            await Rechazo(HttpStatusCode.BadRequest, Recepcion(DepositoBa, Recibe(e.ConColores, "Verde", 10), Recibe(e.ConLotes, null, 5)));
            await Rechazo(HttpStatusCode.BadRequest, Recepcion(DepositoBa, Recibe(e.ConColores, "Verde", 10), Recibe(Guid.NewGuid(), null, 5)));
            await Rechazo(HttpStatusCode.BadRequest, Recepcion(DepositoBa, Recibe(e.ConColores, "Verde", 10), Recibe(e.ConColores, "Rojo", 5)));
            await Rechazo(HttpStatusCode.BadRequest, Recepcion(DepositoBa, Recibe(e.ConColores, "Verde", 10), Recibe(e.SinColores, null, -1)));
            await Rechazo(HttpStatusCode.BadRequest, Recepcion(DepositoBa, Recibe(e.ConColores, "Verde", 1.001m)));
            await Rechazo(HttpStatusCode.BadRequest, Recepcion(DepositoBa, Recibe(e.ConColores, "Verde", 0)));
            await Rechazo(HttpStatusCode.BadRequest, Recepcion(DepositoBa));
            // Depósito sin control de stock, de otra sucursal o inexistente.
            await Rechazo(HttpStatusCode.Conflict, Recepcion(e.DepositoSinControl, Recibe(e.ConColores, "Verde", 10)));
            await Rechazo(HttpStatusCode.BadRequest, Recepcion(DepositoSf, Recibe(e.ConColores, "Verde", 10)));
            await Rechazo(HttpStatusCode.BadRequest, Recepcion(Guid.NewGuid(), Recibe(e.ConColores, "Verde", 10)));
            // Producto que no está en el depósito elegido.
            await Rechazo(HttpStatusCode.BadRequest, Recepcion(e.DepositoSecundario, Recibe(e.ConColores, "Verde", 10)));

            Assert.Equal("Enviado", (await Detalle(admin, id)).GetProperty("estado").GetString());
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(0, await db.MovimientosStock.CountAsync());
            Assert.All(await db.PedidoLineas.IgnoreQueryFilters().ToListAsync(), l => Assert.Null(l.CantidadRecibidaM2));
        });
    }

    [Fact]
    public async Task Recepcion_DobleYConcurrente_SoloIngresaUnaVez()
    {
        await WithDatabase("SportlinkPedidosDobleRecepcion", async factory =>
        {
            var e = await Seed(factory);
            using var a = await LoginAdmin(factory, Ba);
            using var b = await LoginAdmin(factory, Ba);
            var id = await PedidoEnviado(a, e);
            var body = Recepcion(DepositoBa, Recibe(e.ConColores, "Verde", 100), Recibe(e.SinColores, null, 30));
            var respuestas = await Task.WhenAll(a.PostAsJsonAsync($"/api/pedidos/{id}/recepcion", body), b.PostAsJsonAsync($"/api/pedidos/{id}/recepcion", body));
            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], respuestas.Select(x => x.StatusCode).Order());
            await AssertConflict(a.PostAsJsonAsync($"/api/pedidos/{id}/recepcion", body), "El pedido ya fue recibido.");
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(2, await db.MovimientosStock.CountAsync(x => x.PedidoId == id));
            Assert.Equal(130m, await db.MovimientosStock.Where(x => x.PedidoId == id).SumAsync(x => x.CantidadM2));
        });
    }

    [Fact]
    public async Task Pdf_DevuelvePdf_ConResumenSoloSiHayVariantesRepetidas()
    {
        await WithDatabase("SportlinkPedidosPdf", async factory =>
        {
            var e = await Seed(factory);
            using var admin = await LoginAdmin(factory, Ba);
            var sinRepetidas = (await Crear(admin, Pedido(null, Linea(e.ConColores, "Verde", 100, "para Sky Curt"), Linea(e.SinColores, null, 30.5m, null)))).GetProperty("id").GetGuid();
            var conRepetidas = (await Crear(admin, Pedido(null, Linea(e.ConColores, "Verde", 100, "para Sky Curt"), Linea(e.SinColores, null, 30.5m, null),
                Linea(e.ConColores, "verde", 50, "para Pérez")))).GetProperty("id").GetGuid();
            foreach (var (id, archivo) in new[] { (sinRepetidas, ""), (conRepetidas, "-repetidas") })
            {
                var pdf = await admin.GetAsync($"/api/pedidos/{id}/pdf");
                Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
                Assert.Equal("application/pdf", pdf.Content.Headers.ContentType!.MediaType);
                var bytes = await pdf.Content.ReadAsByteArrayAsync();
                Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
                var output = Environment.GetEnvironmentVariable("SPORTLINK_PEDIDO_PDF_SAMPLE");
                if (!string.IsNullOrWhiteSpace(output)) await File.WriteAllBytesAsync(output.Replace(".pdf", $"{archivo}.pdf"), bytes);
            }

            // El cuadro de resumen sale del helper: vacío sin repetidas; con repetidas, totales por variante en orden de aparición.
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            async Task<List<PedidoLinea>> Lineas(Guid id) => await db.PedidoLineas.IgnoreQueryFilters().Include(x => x.TipoCesped)
                .Where(x => x.PedidoId == id).OrderBy(x => x.Orden).ToListAsync();
            Assert.Empty(PedidoPdf.ResumenPorVariante(await Lineas(sinRepetidas)));
            Assert.Equal([("Con colores", (string?)"Verde", 150m), ("Sin colores", null, 30.5m)], PedidoPdf.ResumenPorVariante(await Lineas(conRepetidas)));
        });
    }

    [Fact]
    public async Task Permisos_SoloVerPedidos_NoCreaEditaRecibeNiElimina()
    {
        await WithDatabase("SportlinkPedidosPermisos", async factory =>
        {
            var e = await Seed(factory);
            await SeedUsuario(factory, "solo-ver", ("ver", true), ("crear", false), ("editar", false), ("recibir", false), ("cancelar", false), ("eliminar", false));
            using var admin = await LoginAdmin(factory, Ba);
            var id = await PedidoEnviado(admin, e);
            using var lector = await LoginUser(factory, "solo-ver", "Test123!");
            Assert.Equal(HttpStatusCode.OK, (await lector.GetAsync("/api/pedidos")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await lector.GetAsync($"/api/pedidos/{id}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await lector.PostAsJsonAsync("/api/pedidos", Pedido(null))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await lector.PostAsync($"/api/pedidos/{id}/reabrir", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await lector.PostAsJsonAsync($"/api/pedidos/{id}/recepcion", Recepcion(DepositoBa, Recibe(e.SinColores, null, 1)))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await lector.PostAsJsonAsync($"/api/pedidos/{id}/cancelar", new { })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await lector.DeleteAsync($"/api/pedidos/{id}")).StatusCode);
        });
    }

    // ── Infraestructura ─────────────────────────────────────────────────────────
    private static object Linea(Guid producto, string? color, decimal cantidadM2, string? nota) => new { tipoCespedId = producto, color, cantidadM2, nota };
    private static object Pedido(string? proveedor, params object[] lineas) => new { fecha = Hoy, proveedor, observaciones = (string?)null, lineas };
    private static object Recibe(Guid producto, string? color, decimal cantidadM2, Guid? lineaId = null) =>
        new { tipoCespedId = producto, color, cantidadM2, pedidoLineaId = lineaId };

    private static async Task<List<Guid>> IdsDeLineas(HttpClient client, Guid id) =>
        (await Detalle(client, id)).GetProperty("lineas").EnumerateArray().Select(x => x.GetProperty("id").GetGuid()).ToList();

    private static async Task<Dictionary<string, decimal>> VariantesBa(HttpClient client, Guid producto)
    {
        var stock = await client.GetFromJsonAsync<JsonElement>("/api/stock");
        return stock.EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == DepositoBa).GetProperty("productos").EnumerateArray()
            .Single(x => x.GetProperty("tipoCespedId").GetGuid() == producto).GetProperty("variantes").EnumerateArray()
            .ToDictionary(x => x.GetProperty("color").GetString()!, x => x.GetProperty("saldoM2").GetDecimal());
    }
    private static object Recepcion(Guid deposito, params object[] lineas) => new { depositoId = deposito, observaciones = "Control OK", lineas };

    private static async Task<JsonElement> Crear(HttpClient client, object body)
    {
        var response = await client.PostAsJsonAsync("/api/pedidos", body);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static Task<JsonElement> Detalle(HttpClient client, Guid id) => client.GetFromJsonAsync<JsonElement>($"/api/pedidos/{id}");

    private static async Task<Guid> PedidoEnviado(HttpClient client, Escenario e)
    {
        var id = (await Crear(client, Pedido(null, Linea(e.ConColores, "Verde", 100, null), Linea(e.SinColores, null, 30, null)))).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/pedidos/{id}/enviar", null)).StatusCode);
        return id;
    }

    private static async Task AssertConflict(Task<HttpResponseMessage> request, string message)
    {
        var response = await request;
        Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        Assert.Equal(message, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString());
    }

    private static async Task SetFlags(BranchApiFactory factory, Guid sucursal, bool usaImportaciones, bool usaPedidos)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Sucursales.Where(x => x.Id == sucursal).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.UsaImportaciones, usaImportaciones).SetProperty(x => x.UsaPedidos, usaPedidos));
    }

    private static async Task<Escenario> Seed(BranchApiFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.Usuarios.SingleAsync(x => x.NombreUsuario == "admin")).DebeCambiarPassword = false;
        var sinControl = new Deposito { Nombre = "Depósito sin control BA", SucursalId = Ba, Activo = true, ControlaStock = false };
        var secundario = new Deposito { Nombre = "Depósito secundario BA", SucursalId = Ba, Activo = true };
        TipoCesped Producto(Guid deposito, string nombre, string colores = "[]", bool lotes = false) => new()
        {
            DepositoId = deposito, Nombre = nombre, PrecioVentaM2 = 20, PrecioContadoM2 = 20, PrecioFinanciadoM2 = 22, CostoM2 = 10,
            Activo = true, ControlPorLotes = lotes, ColoresJson = colores
        };
        var conColores = Producto(DepositoBa, "Con colores", """["Verde","Azul","Negro"]""");
        var sinColores = Producto(DepositoBa, "Sin colores");
        var conLotes = Producto(DepositoBa, "Con lotes", lotes: true);
        var sf = Producto(DepositoSf, "Producto SF");
        db.AddRange(sinControl, secundario, conColores, sinColores, conLotes, sf);
        await db.SaveChangesAsync();
        await SetFlags(factory, Ba, usaImportaciones: false, usaPedidos: true);
        return new(conColores.Id, sinColores.Id, conLotes.Id, sinControl.Id, secundario.Id, sf.Id);
    }

    private static async Task SeedUsuario(BranchApiFactory factory, string nombre, params (string Accion, bool Valor)[] pedidos)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<Usuario>>();
        var permisos = PermisosMatriz.Todos();
        foreach (var (accion, valor) in pedidos) permisos.Modulos["pedidos"][accion] = valor;
        var usuario = new Usuario
        {
            Nombre = nombre, NombreUsuario = nombre, Rol = "Usuario", Activo = true, DebeCambiarPassword = false,
            SucursalId = Ba, PermisosJson = JsonSerializer.Serialize(permisos)
        };
        usuario.PasswordHash = hasher.HashPassword(usuario, "Test123!");
        db.Usuarios.Add(usuario);
        await db.SaveChangesAsync();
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
}
