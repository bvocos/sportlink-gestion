using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Api.Features.Auth;
using Api.Shared.Common;
using Api.Shared.Database;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Api.Tests.BranchTestHost;

namespace Api.Tests;

/// <summary>
/// Seguimiento de presupuestos (recontactos a los 7 y 20 días). Se habilita por sucursal con
/// UsaSeguimientoPresupuestos; apagado, todo responde 409 y el listado de presupuestos queda igual.
/// </summary>
public sealed class SeguimientoPresupuestosIntegrationTests
{
    private static readonly Guid Sf = SeedData.SanFranciscoSucursalId;
    private static readonly Guid Ba = SeedData.BuenosAiresSucursalId;
    private const string Deshabilitado = "El seguimiento de presupuestos no está habilitado para esta sucursal.";
    private static DateOnly Hoy => FechaArgentina.Hoy();

    // ── Flag apagado ───────────────────────────────────────────────────────────
    [Fact]
    public async Task FlagApagado_TodoResponde409_YElListadoNoCambia()
    {
        await WithDatabase("SportlinkSegApagado", async (factory, _) =>
        {
            var cliente = await SeedCliente(factory, Sf, "Apagado");
            var p = await SeedPresupuesto(factory, Sf, cliente, Hoy.AddDays(-8));
            using var admin = await LoginAdmin(factory, Sf);

            foreach (var url in new[] { "/api/presupuestos/seguimiento/resumen", "/api/presupuestos/seguimiento/recontactos",
                         $"/api/presupuestos/{p}/seguimiento", "/api/presupuestos/seguimiento/estados" })
                await AssertConflict(admin.GetAsync(url), Deshabilitado);
            await AssertConflict(admin.PostAsJsonAsync($"/api/presupuestos/{p}/contactos", new { estadoId = Guid.NewGuid() }), Deshabilitado);
            await AssertConflict(admin.PostAsync($"/api/presupuestos/{p}/contactos/confirmar-compra", null), Deshabilitado);
            await AssertConflict(admin.PostAsJsonAsync("/api/presupuestos/seguimiento/estados", new { nombre = "X", tipo = "Abierto" }), Deshabilitado);

            var listado = await admin.GetStringAsync("/api/presupuestos");
            Assert.DoesNotContain("seguimiento", listado);
            using var item = JsonDocument.Parse(listado);
            Assert.False(item.RootElement[0].TryGetProperty("seguimiento", out JsonElement _));

            // Sin flag tampoco se crean estados ni fecha de inicio.
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await db.EstadosSeguimiento.IgnoreQueryFilters().AnyAsync());
            Assert.Null((await db.Sucursales.SingleAsync(x => x.Id == Sf)).SeguimientoPresupuestosDesde);
        });
    }

    // ── Activación ─────────────────────────────────────────────────────────────
    [Fact]
    public async Task Activacion_FijaDesdeYCreaEstados_UnaSolaVez()
    {
        await WithDatabase("SportlinkSegActivacion", async (factory, _) =>
        {
            using var admin = await LoginAdmin(factory, Sf);
            await Activar(admin, Sf, true);

            var estados = await Estados(admin, incluirInactivos: true);
            Assert.Equal(["No contestó", "Lo está pensando", "Pidió cambios", "No está interesado", "Compró"],
                estados.Select(x => x.GetProperty("nombre").GetString()));
            Assert.All(estados, x => Assert.True(x.GetProperty("esDelSistema").GetBoolean()));
            Assert.Equal(["Abierto", "Abierto", "Abierto", "Perdido", "Ganado"], estados.Select(x => x.GetProperty("tipo").GetString()));
            var desde = await DesdeDe(factory, Sf);
            Assert.Equal(Hoy.AddDays(-30), desde);

            // Renombro uno, apago y vuelvo a prender: no se duplican estados ni cambia la fecha de inicio.
            var compro = Id(estados.Single(x => x.GetProperty("nombre").GetString() == "Compró"));
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/presupuestos/seguimiento/estados/{compro}", new { nombre = "Cerró" })).StatusCode);
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Sucursales.Where(x => x.Id == Sf).ExecuteUpdateAsync(s => s.SetProperty(x => x.SeguimientoPresupuestosDesde, Hoy.AddDays(-90)));
            }
            await Activar(admin, Sf, false);
            await AssertConflict(admin.GetAsync("/api/presupuestos/seguimiento/resumen"), Deshabilitado);
            await Activar(admin, Sf, true);
            var despues = await Estados(admin, incluirInactivos: true);
            Assert.Equal(5, despues.Count);
            Assert.Contains(despues, x => x.GetProperty("nombre").GetString() == "Cerró");
            Assert.Equal(Hoy.AddDays(-90), await DesdeDe(factory, Sf));

            // /auth/me y el listado de sucursales informan la bandera.
            Assert.True((await admin.GetFromJsonAsync<JsonElement>("/api/auth/me")).GetProperty("usaSeguimientoPresupuestos").GetBoolean());
            Assert.True((await Sucursal(admin, Sf)).GetProperty("usaSeguimientoPresupuestos").GetBoolean());
            Assert.False((await Sucursal(admin, Ba)).GetProperty("usaSeguimientoPresupuestos").GetBoolean());
        });
    }

    // ── Pendientes, contactos y listado ────────────────────────────────────────
    [Fact]
    public async Task Recontactos_PendientesMotivosYCierre()
    {
        await WithDatabase("SportlinkSegPendientes", async (factory, _) =>
        {
            using var admin = await LoginAdmin(factory, Sf);
            await Activar(admin, Sf, true);
            var estados = await Estados(admin);
            var noContesto = IdPorNombre(estados, "No contestó");
            var noInteresado = IdPorNombre(estados, "No está interesado");

            var ana = await SeedCliente(factory, Sf, "Ana", correo: "ana@test.com");
            var anterior = await SeedPresupuesto(factory, Sf, ana, Hoy.AddDays(-31));  // antes del inicio: no se sigue
            var nuevo = await SeedPresupuesto(factory, Sf, ana, Hoy.AddDays(-3));      // todavía no llega a 7
            var siete = await SeedPresupuesto(factory, Sf, ana, Hoy.AddDays(-12));     // 7 días, 5 de atraso
            var veinte = await SeedPresupuesto(factory, Sf, ana, Hoy.AddDays(-22));    // 20 días, 2 de atraso
            var repro = await SeedPresupuesto(factory, Sf, ana, Hoy.AddDays(-15));
            var cerrado = await SeedPresupuesto(factory, Sf, ana, Hoy.AddDays(-25));
            await SeedContacto(factory, repro, noContesto, Hoy.AddDays(-7), proximo: Hoy.AddDays(-1));
            await SeedContacto(factory, cerrado, noInteresado, Hoy.AddDays(-10));

            var r = await admin.GetFromJsonAsync<JsonElement>("/api/presupuestos/seguimiento/recontactos");
            var items = r.GetProperty("items").EnumerateArray().ToList();
            Assert.Equal([siete, veinte, repro], items.Select(x => x.GetProperty("presupuesto").GetProperty("id").GetGuid()));
            Assert.Equal(["7", "20", "reprogramado"], items.Select(x => x.GetProperty("motivo").GetString()));
            Assert.Equal([5, 2, 1], items.Select(x => x.GetProperty("atraso").GetInt32()));
            Assert.True(items[0].GetProperty("atrasado").GetBoolean()); Assert.False(items[1].GetProperty("atrasado").GetBoolean());
            Assert.Equal("ana@test.com", items[0].GetProperty("presupuesto").GetProperty("correo").GetString());
            Assert.Equal("No contestó", items[2].GetProperty("ultimoContacto").GetProperty("estado").GetString());
            var conteos = r.GetProperty("conteos");
            Assert.Equal((3, 1, 1, 1), (conteos.GetProperty("todos").GetInt32(), conteos.GetProperty("siete").GetInt32(),
                conteos.GetProperty("veinte").GetInt32(), conteos.GetProperty("reprogramados").GetInt32()));
            Assert.Equal(3, r.GetProperty("diasParaAtrasado").GetInt32());

            var soloVeinte = await admin.GetFromJsonAsync<JsonElement>("/api/presupuestos/seguimiento/recontactos?motivo=20");
            Assert.Single(soloVeinte.GetProperty("items").EnumerateArray());
            Assert.Equal(3, soloVeinte.GetProperty("conteos").GetProperty("todos").GetInt32());
            var numero = await NumeroDe(factory, veinte);
            var porNumero = await admin.GetFromJsonAsync<JsonElement>($"/api/presupuestos/seguimiento/recontactos?buscar={numero}");
            Assert.Contains(porNumero.GetProperty("items").EnumerateArray(), x => x.GetProperty("presupuesto").GetProperty("id").GetGuid() == veinte);
            Assert.Empty((await admin.GetFromJsonAsync<JsonElement>("/api/presupuestos/seguimiento/recontactos?buscar=zzz")).GetProperty("items").EnumerateArray());

            var resumen = await admin.GetFromJsonAsync<JsonElement>("/api/presupuestos/seguimiento/resumen");
            Assert.Equal(3, resumen.GetProperty("pendientes").GetInt32()); Assert.Equal(1, resumen.GetProperty("atrasados").GetInt32());

            // Listado: bloque "seguimiento" solo con la bandera; null para los anteriores al inicio.
            var listado = (await admin.GetFromJsonAsync<JsonElement>("/api/presupuestos")).EnumerateArray()
                .ToDictionary(x => x.GetProperty("id").GetGuid(), x => x.GetProperty("seguimiento"));
            Assert.Equal(JsonValueKind.Null, listado[anterior].ValueKind);
            Assert.Equal("Sin contactar", listado[nuevo].GetProperty("estado").GetString());
            Assert.Equal(JsonValueKind.Null, listado[nuevo].GetProperty("pendienteMotivo").ValueKind);
            Assert.Equal("7", listado[siete].GetProperty("pendienteMotivo").GetString());
            Assert.True(listado[siete].GetProperty("atrasado").GetBoolean());
            Assert.Equal("No está interesado", listado[cerrado].GetProperty("estado").GetString());
            Assert.Equal("Perdido", listado[cerrado].GetProperty("tipo").GetString());

            // Registrar un contacto lo saca de pendientes; uno anterior al inicio no se puede registrar.
            var creado = await admin.PostAsJsonAsync($"/api/presupuestos/{siete}/contactos", new { estadoId = noContesto, nota = "  Sin respuesta  " });
            Assert.Equal(HttpStatusCode.Created, creado.StatusCode);
            Assert.False((await creado.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("cerrado").GetBoolean());
            Assert.Equal(2, (await admin.GetFromJsonAsync<JsonElement>("/api/presupuestos/seguimiento/resumen")).GetProperty("pendientes").GetInt32());
            await AssertConflict(admin.PostAsJsonAsync($"/api/presupuestos/{anterior}/contactos", new { estadoId = noContesto }),
                "Este presupuesto es anterior al inicio del seguimiento.");

            var historial = await admin.GetFromJsonAsync<JsonElement>($"/api/presupuestos/{siete}/seguimiento");
            Assert.Equal("No contestó", historial.GetProperty("estadoActual").GetProperty("estado").GetString());
            var contacto = historial.GetProperty("contactos")[0];
            Assert.Equal("Sin respuesta", contacto.GetProperty("nota").GetString());
            Assert.Equal("Administrador", contacto.GetProperty("usuario").GetString()); // nombre visible del usuario
            Assert.Equal(Hoy, DateOnly.Parse(contacto.GetProperty("fecha").GetString()!));

            // Cerrado como Perdido y luego reabierto con un estado Abierto: vuelve a la regla.
            Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync($"/api/presupuestos/{veinte}/contactos", new { estadoId = noInteresado })).StatusCode);
            var h2 = await admin.GetFromJsonAsync<JsonElement>($"/api/presupuestos/{veinte}/seguimiento");
            Assert.False(h2.GetProperty("pendiente").GetBoolean());
            Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync($"/api/presupuestos/{veinte}/contactos",
                new { estadoId = noContesto, proximoContacto = Hoy.AddDays(2) })).StatusCode);
            Assert.Equal(2, (await admin.GetFromJsonAsync<JsonElement>($"/api/presupuestos/{veinte}/seguimiento")).GetProperty("contactos").GetArrayLength());
        });
    }

    [Fact]
    public async Task Contactos_Validaciones()
    {
        await WithDatabase("SportlinkSegValidaciones", async (factory, _) =>
        {
            using var admin = await LoginAdmin(factory, Sf);
            await Activar(admin, Sf, true);
            var estados = await Estados(admin);
            var abierto = IdPorNombre(estados, "Lo está pensando");
            var ganado = IdPorNombre(estados, "Compró");
            var cliente = await SeedCliente(factory, Sf, "Val");
            var p = await SeedPresupuesto(factory, Sf, cliente, Hoy.AddDays(-8));

            await AssertValidation(admin.PostAsJsonAsync($"/api/presupuestos/{p}/contactos", new { estadoId = Guid.NewGuid() }), "estadoId");
            await AssertValidation(admin.PostAsJsonAsync($"/api/presupuestos/{p}/contactos", new { estadoId = abierto, nota = new string('x', 501) }), "nota");
            await AssertValidation(admin.PostAsJsonAsync($"/api/presupuestos/{p}/contactos", new { estadoId = abierto, proximoContacto = Hoy }), "proximoContacto");
            await AssertValidation(admin.PostAsJsonAsync($"/api/presupuestos/{p}/contactos", new { estadoId = abierto, proximoContacto = Hoy.AddYears(1).AddDays(1) }), "proximoContacto");
            await AssertValidation(admin.PostAsJsonAsync($"/api/presupuestos/{p}/contactos", new { estadoId = ganado, proximoContacto = Hoy.AddDays(3) }), "proximoContacto");
            Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync($"/api/presupuestos/{Guid.NewGuid()}/contactos", new { estadoId = abierto })).StatusCode);

            // Un estado desactivado no se puede elegir.
            Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsJsonAsync($"/api/presupuestos/seguimiento/estados/{abierto}/activo", new { activo = false })).StatusCode);
            await AssertValidation(admin.PostAsJsonAsync($"/api/presupuestos/{p}/contactos", new { estadoId = abierto }), "estadoId");

            Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync($"/api/presupuestos/{p}/contactos",
                new { estadoId = IdPorNombre(estados, "No contestó"), nota = new string('x', 500), proximoContacto = Hoy.AddYears(1) })).StatusCode);
            Assert.Empty((await admin.GetFromJsonAsync<JsonElement>("/api/presupuestos/seguimiento/recontactos")).GetProperty("items").EnumerateArray());
        });
    }

    // ── Sugerencia "Compró" ────────────────────────────────────────────────────
    [Fact]
    public async Task Compro_SeSugiereConVentaPosterior_YSeConfirmaAMano()
    {
        await WithDatabase("SportlinkSegCompro", async (factory, _) =>
        {
            using var admin = await LoginAdmin(factory, Sf);
            await Activar(admin, Sf, true);
            var conVenta = await SeedCliente(factory, Sf, "ConVenta");
            var ventaAnterior = await SeedCliente(factory, Sf, "VentaAnterior");
            var cancelada = await SeedCliente(factory, Sf, "Cancelada");
            var otraSucursal = await SeedCliente(factory, Sf, "OtraSucursal");
            var p1 = await SeedPresupuesto(factory, Sf, conVenta, Hoy.AddDays(-10));
            var p2 = await SeedPresupuesto(factory, Sf, ventaAnterior, Hoy.AddDays(-10));
            var p3 = await SeedPresupuesto(factory, Sf, cancelada, Hoy.AddDays(-10));
            var p4 = await SeedPresupuesto(factory, Sf, otraSucursal, Hoy.AddDays(-10));
            var fechaVenta = Hoy.AddDays(-2);
            await SeedVenta(factory, Sf, conVenta, fechaVenta);
            await SeedVenta(factory, Sf, ventaAnterior, Hoy.AddDays(-11));
            await SeedVenta(factory, Sf, cancelada, Hoy.AddDays(-1), EstadoVenta.Cancelada);
            await SeedVenta(factory, Ba, otraSucursal, Hoy.AddDays(-1));

            var items = (await admin.GetFromJsonAsync<JsonElement>("/api/presupuestos/seguimiento/recontactos")).GetProperty("items")
                .EnumerateArray().ToDictionary(x => x.GetProperty("presupuesto").GetProperty("id").GetGuid(), x => x.GetProperty("ventaSugerida"));
            var nota = $"Venta del {fechaVenta:dd/MM/yyyy}";
            Assert.Equal(nota, items[p1].GetProperty("nota").GetString());
            Assert.All(new[] { p2, p3, p4 }, id => Assert.Equal(JsonValueKind.Null, items[id].ValueKind));

            foreach (var id in new[] { p2, p3, p4 })
                await AssertConflict(admin.PostAsync($"/api/presupuestos/{id}/contactos/confirmar-compra", null), "El cliente no tiene una venta posterior al presupuesto.");

            var confirmado = await admin.PostAsync($"/api/presupuestos/{p1}/contactos/confirmar-compra", null);
            Assert.Equal(HttpStatusCode.Created, confirmado.StatusCode);
            var body = await confirmado.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Compró", body.GetProperty("estado").GetString()); Assert.Equal(nota, body.GetProperty("nota").GetString());

            var historial = await admin.GetFromJsonAsync<JsonElement>($"/api/presupuestos/{p1}/seguimiento");
            Assert.Equal("Ganado", historial.GetProperty("estadoActual").GetProperty("tipo").GetString());
            Assert.Equal(JsonValueKind.Null, historial.GetProperty("ventaSugerida").ValueKind);
            await AssertConflict(admin.PostAsync($"/api/presupuestos/{p1}/contactos/confirmar-compra", null), "El presupuesto ya está marcado como compra.");
        });
    }

    // ── Administración de estados ─────────────────────────────────────────────
    [Fact]
    public async Task Estados_AdministracionYRestricciones()
    {
        await WithDatabase("SportlinkSegEstados", async (factory, _) =>
        {
            using var admin = await LoginAdmin(factory, Sf);
            await Activar(admin, Sf, true);
            var estados = await Estados(admin);
            var compro = IdPorNombre(estados, "Compró");
            var noInteresado = IdPorNombre(estados, "No está interesado");
            var noContesto = IdPorNombre(estados, "No contestó");

            // Crear, nombre repetido (sin distinguir mayúsculas), reordenar.
            var creado = await admin.PostAsJsonAsync("/api/presupuestos/seguimiento/estados", new { nombre = "Señado", tipo = "Ganado" });
            Assert.Equal(HttpStatusCode.Created, creado.StatusCode);
            var senado = Id(await creado.Content.ReadFromJsonAsync<JsonElement>());
            await AssertConflict(admin.PostAsJsonAsync("/api/presupuestos/seguimiento/estados", new { nombre = "no contestó", tipo = "Abierto" }), "Ya existe un estado con ese nombre.");
            await AssertConflict(admin.PutAsJsonAsync($"/api/presupuestos/seguimiento/estados/{senado}", new { nombre = "COMPRÓ" }), "Ya existe un estado con ese nombre.");
            await AssertValidation(admin.PostAsJsonAsync("/api/presupuestos/seguimiento/estados", new { nombre = " ", tipo = "Abierto" }), "nombre");
            Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync("/api/presupuestos/seguimiento/estados/orden", new { ids = new[] { senado, compro } })).StatusCode);
            var ordenados = await Estados(admin);
            Assert.Equal(senado, Id(ordenados[0])); Assert.Equal(compro, Id(ordenados[1]));

            // Un estado del sistema se renombra pero no cambia de tipo ni se elimina.
            await AssertConflict(admin.PutAsJsonAsync($"/api/presupuestos/seguimiento/estados/{noContesto}", new { nombre = "No atiende", tipo = "Perdido" }),
                "No se puede cambiar el tipo de un estado del sistema.");
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/presupuestos/seguimiento/estados/{noContesto}", new { nombre = "No atiende", tipo = "Abierto" })).StatusCode);
            await AssertConflict(admin.DeleteAsync($"/api/presupuestos/seguimiento/estados/{noContesto}"),
                "Los estados del sistema no se eliminan: podés renombrarlos o desactivarlos.");

            // Último Perdido activo: no se desactiva. Con dos Ganado, se puede desactivar uno pero no el último.
            await AssertConflict(admin.PatchAsJsonAsync($"/api/presupuestos/seguimiento/estados/{noInteresado}/activo", new { activo = false }),
                "Tiene que quedar al menos un estado activo de tipo Perdido.");
            Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsJsonAsync($"/api/presupuestos/seguimiento/estados/{compro}/activo", new { activo = false })).StatusCode);
            await AssertConflict(admin.PatchAsJsonAsync($"/api/presupuestos/seguimiento/estados/{senado}/activo", new { activo = false }),
                "Tiene que quedar al menos un estado activo de tipo Ganado.");
            Assert.DoesNotContain(await Estados(admin), x => Id(x) == compro);
            Assert.Contains(await Estados(admin, incluirInactivos: true), x => Id(x) == compro);

            // Un estado usado no se elimina (solo se desactiva); uno sin usar sí.
            var propio = Id(await (await admin.PostAsJsonAsync("/api/presupuestos/seguimiento/estados", new { nombre = "Visita", tipo = "Abierto" })).Content.ReadFromJsonAsync<JsonElement>());
            var libre = Id(await (await admin.PostAsJsonAsync("/api/presupuestos/seguimiento/estados", new { nombre = "Libre", tipo = "Abierto" })).Content.ReadFromJsonAsync<JsonElement>());
            var p = await SeedPresupuesto(factory, Sf, await SeedCliente(factory, Sf, "Est"), Hoy.AddDays(-8));
            Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync($"/api/presupuestos/{p}/contactos", new { estadoId = propio })).StatusCode);
            await AssertConflict(admin.DeleteAsync($"/api/presupuestos/seguimiento/estados/{propio}"),
                "Este estado ya se usó en contactos: podés desactivarlo, pero no eliminarlo.");
            Assert.True((await Estados(admin)).Single(x => Id(x) == propio).GetProperty("usado").GetBoolean());
            Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/presupuestos/seguimiento/estados/{libre}")).StatusCode);

            // Solo el administrador administra estados.
            await SeedUsuario(factory, "vendedor_seg", Sf, seguimiento: true);
            using var vendedor = await LoginUser(factory, "vendedor_seg", "Test123!");
            Assert.Equal(HttpStatusCode.OK, (await vendedor.GetAsync("/api/presupuestos/seguimiento/estados")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await vendedor.PostAsJsonAsync("/api/presupuestos/seguimiento/estados", new { nombre = "Z", tipo = "Abierto" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await vendedor.PatchAsJsonAsync($"/api/presupuestos/seguimiento/estados/{propio}/activo", new { activo = false })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await vendedor.DeleteAsync($"/api/presupuestos/seguimiento/estados/{propio}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await vendedor.PutAsJsonAsync("/api/presupuestos/seguimiento/estados/orden", new { ids = Array.Empty<Guid>() })).StatusCode);
        });
    }

    // ── Aislamiento entre sucursales ──────────────────────────────────────────
    [Fact]
    public async Task Sucursales_Aisladas()
    {
        await WithDatabase("SportlinkSegAislamiento", async (factory, _) =>
        {
            using var sf = await LoginAdmin(factory, Sf);
            using var ba = await LoginAdmin(factory, Ba);
            await Activar(sf, Sf, true);
            var pSf = await SeedPresupuesto(factory, Sf, await SeedCliente(factory, Sf, "SF"), Hoy.AddDays(-8));
            var pBa = await SeedPresupuesto(factory, Ba, await SeedCliente(factory, Ba, "BA"), Hoy.AddDays(-8));

            // Buenos Aires sigue apagada.
            await AssertConflict(ba.GetAsync("/api/presupuestos/seguimiento/recontactos"), Deshabilitado);
            Assert.False((await ba.GetFromJsonAsync<JsonElement>("/api/presupuestos"))[0].TryGetProperty("seguimiento", out JsonElement _));
            Assert.Null(await DesdeDe(factory, Ba));

            // Al prenderla tiene sus propios estados y sus propios pendientes.
            await Activar(sf, Ba, true);
            var estadosSf = await Estados(sf);
            var estadosBa = await Estados(ba);
            Assert.Empty(estadosSf.Select(Id).Intersect(estadosBa.Select(Id)));
            var recBa = (await ba.GetFromJsonAsync<JsonElement>("/api/presupuestos/seguimiento/recontactos")).GetProperty("items").EnumerateArray().ToList();
            Assert.Equal([pBa], recBa.Select(x => x.GetProperty("presupuesto").GetProperty("id").GetGuid()));

            Assert.Equal(HttpStatusCode.NotFound, (await ba.GetAsync($"/api/presupuestos/{pSf}/seguimiento")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await ba.PostAsJsonAsync($"/api/presupuestos/{pSf}/contactos", new { estadoId = Id(estadosBa[0]) })).StatusCode);
            await AssertValidation(sf.PostAsJsonAsync($"/api/presupuestos/{pSf}/contactos", new { estadoId = Id(estadosBa[0]) }), "estadoId");
            Assert.Equal(HttpStatusCode.NotFound, (await ba.PatchAsJsonAsync($"/api/presupuestos/seguimiento/estados/{Id(estadosSf[0])}/activo", new { activo = false })).StatusCode);
        });
    }

    // ── Permisos ──────────────────────────────────────────────────────────────
    [Fact]
    public void Catalogo_AccionSeguimiento_YPerfiles()
    {
        var accion = Permissions.Buscar("presupuestos.seguimiento")!;
        Assert.Equal("presupuestos.editar", accion.HeredaDe);
        Assert.Equal(["presupuestos.ver"], accion.Requiere);
        Assert.Equal("usaSeguimientoPresupuestos", accion.RequiereFlagSucursal);
        string[] Perfil(string clave) => Permissions.Perfiles.Single(x => x.Clave == clave).Permisos.ToArray();
        Assert.Contains("presupuestos.seguimiento", Perfil("vendedor"));
        Assert.Contains("presupuestos.seguimiento", Perfil("administrativo"));
        Assert.DoesNotContain("presupuestos.seguimiento", Perfil("soloLectura"));

        // La migración del catálogo copia el valor desde presupuestos.editar, sin sobrescribir.
        var conEditar = System.Text.Json.Nodes.JsonNode.Parse(PermisosCatalogMigration.Migrar("""{"presupuestos":{"ver":true,"editar":true}}""", out _)!)!;
        Assert.True((bool)conEditar["presupuestos"]!["seguimiento"]!);
        var sinEditar = System.Text.Json.Nodes.JsonNode.Parse(PermisosCatalogMigration.Migrar("""{"presupuestos":{"ver":true,"editar":false}}""", out _)!)!;
        Assert.False((bool)sinEditar["presupuestos"]!["seguimiento"]!);
        var migrado = PermisosCatalogMigration.Migrar("""{"presupuestos":{"ver":true,"editar":true,"seguimiento":false}}""", out var copiadas);
        Assert.DoesNotContain(copiadas, x => x.StartsWith("presupuestos.seguimiento"));
        if (migrado is not null) Assert.False((bool)System.Text.Json.Nodes.JsonNode.Parse(migrado)!["presupuestos"]!["seguimiento"]!);
    }

    [Fact]
    public async Task SinLaAccion_403_YConLaAccionAccede()
    {
        await WithDatabase("SportlinkSegPermisos", async (factory, _) =>
        {
            using var admin = await LoginAdmin(factory, Sf);
            await Activar(admin, Sf, true);
            var p = await SeedPresupuesto(factory, Sf, await SeedCliente(factory, Sf, "Perm"), Hoy.AddDays(-8));
            await SeedUsuario(factory, "sin_seg", Sf, seguimiento: false);
            await SeedUsuario(factory, "con_seg", Sf, seguimiento: true);
            using var sin = await LoginUser(factory, "sin_seg", "Test123!");
            using var con = await LoginUser(factory, "con_seg", "Test123!");

            foreach (var url in new[] { "/api/presupuestos/seguimiento/resumen", "/api/presupuestos/seguimiento/recontactos",
                         $"/api/presupuestos/{p}/seguimiento", "/api/presupuestos/seguimiento/estados" })
            {
                Assert.Equal(HttpStatusCode.Forbidden, (await sin.GetAsync(url)).StatusCode);
                Assert.Equal(HttpStatusCode.OK, (await con.GetAsync(url)).StatusCode);
            }
            var estado = IdPorNombre(await Estados(admin), "No contestó");
            Assert.Equal(HttpStatusCode.Forbidden, (await sin.PostAsJsonAsync($"/api/presupuestos/{p}/contactos", new { estadoId = estado })).StatusCode);
            var creado = await con.PostAsJsonAsync($"/api/presupuestos/{p}/contactos", new { estadoId = estado });
            Assert.Equal(HttpStatusCode.Created, creado.StatusCode);
            var historial = await con.GetFromJsonAsync<JsonElement>($"/api/presupuestos/{p}/seguimiento");
            Assert.Equal("con_seg", historial.GetProperty("contactos")[0].GetProperty("usuario").GetString());
            // El listado sigue disponible sin la acción (solo requiere presupuestos.ver).
            Assert.Equal(HttpStatusCode.OK, (await sin.GetAsync("/api/presupuestos")).StatusCode);
        });
    }

    // ── Sin N+1 ───────────────────────────────────────────────────────────────
    [Fact]
    public async Task Listado_CantidadDeConsultasNoCreceConLosPresupuestos()
    {
        await WithDatabase("SportlinkSegConsultas", async (factory, dbName) =>
        {
            using var admin = await LoginAdmin(factory, Sf);
            await Activar(admin, Sf, true);
            var estado = IdPorNombre(await Estados(admin), "No contestó");
            var cliente = await SeedCliente(factory, Sf, "Q");
            for (var i = 0; i < 2; i++) await SeedContacto(factory, await SeedPresupuesto(factory, Sf, cliente, Hoy.AddDays(-25 - i)), estado, Hoy.AddDays(-10));

            async Task<(int Listado, int Recontactos)> Medir()
            {
                using var contador = new ContadorConsultas(dbName);
                await admin.GetStringAsync("/api/presupuestos");
                var listado = contador.Reiniciar();
                await admin.GetStringAsync("/api/presupuestos/seguimiento/recontactos");
                return (listado, contador.Reiniciar());
            }

            await Medir(); // calentamiento
            var pocos = await Medir();
            for (var i = 0; i < 12; i++)
            {
                var p = await SeedPresupuesto(factory, Sf, cliente, Hoy.AddDays(-9 - i));
                await SeedContacto(factory, p, estado, Hoy.AddDays(-2));
                await SeedVenta(factory, Sf, cliente, Hoy);
            }
            var muchos = await Medir();
            Assert.True(pocos.Listado > 0);
            Assert.Equal(pocos, muchos);
        });
    }

    // ── Helpers ───────────────────────────────────────────────────────────────
    private sealed class ContadorConsultas : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly string _database;
        private readonly IDisposable _todos;
        private readonly List<IDisposable> _suscripciones = [];
        private int _cantidad;

        public ContadorConsultas(string database) { _database = database; _todos = DiagnosticListener.AllListeners.Subscribe(this); }

        public int Reiniciar() => Interlocked.Exchange(ref _cantidad, 0);

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == DbLoggerCategory.Name) lock (_suscripciones) _suscripciones.Add(value.Subscribe(this));
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key == RelationalEventId.CommandExecuting.Name && value.Value is CommandEventData data &&
                data.Command.Connection?.Database == _database)
                Interlocked.Increment(ref _cantidad);
        }

        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void Dispose() { _todos.Dispose(); lock (_suscripciones) _suscripciones.ForEach(x => x.Dispose()); }
    }

    private static Guid Id(JsonElement x) => x.GetProperty("id").GetGuid();
    private static Guid IdPorNombre(List<JsonElement> estados, string nombre) => Id(estados.Single(x => x.GetProperty("nombre").GetString() == nombre));

    private static async Task<List<JsonElement>> Estados(HttpClient client, bool incluirInactivos = false) =>
        (await client.GetFromJsonAsync<JsonElement>($"/api/presupuestos/seguimiento/estados?incluirInactivos={incluirInactivos.ToString().ToLowerInvariant()}"))
        .EnumerateArray().ToList();

    private static async Task AssertConflict(Task<HttpResponseMessage> request, string message)
    {
        var response = await request;
        Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        Assert.Equal(message, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString());
    }

    private static async Task AssertValidation(Task<HttpResponseMessage> request, string campo)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{response.StatusCode}: {body}");
        Assert.True(JsonDocument.Parse(body).RootElement.GetProperty("errors").TryGetProperty(campo, out JsonElement _), body);
    }

    private static async Task Activar(HttpClient admin, Guid sucursal, bool activo)
    {
        var body = await SucursalBody(admin, sucursal, new() { ["usaSeguimientoPresupuestos"] = activo });
        var response = await admin.PutAsJsonAsync($"/api/sucursales/{sucursal}", body);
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

    private static async Task<DateOnly?> DesdeDe(BranchApiFactory factory, Guid sucursal)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Sucursales.AsNoTracking().Where(x => x.Id == sucursal).Select(x => x.SeguimientoPresupuestosDesde).SingleAsync();
    }

    private static async Task<int> NumeroDe(BranchApiFactory factory, Guid presupuesto)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Presupuestos.IgnoreQueryFilters().Where(x => x.Id == presupuesto).Select(x => x.Numero).SingleAsync();
    }

    private static async Task<Guid> SeedCliente(BranchApiFactory factory, Guid sucursal, string sufijo, string? correo = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var cliente = NewClient(sucursal, sufijo);
        cliente.Correo = correo;
        db.Clientes.Add(cliente);
        await db.SaveChangesAsync();
        return cliente.Id;
    }

    private static int _numero = 9000;

    private static async Task<Guid> SeedPresupuesto(BranchApiFactory factory, Guid sucursal, Guid cliente, DateOnly fecha)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var p = new Presupuesto
        {
            SucursalId = sucursal, DepositoId = sucursal == Sf ? SeedData.SanFranciscoDepositoId : SeedData.BuenosAiresDepositoId,
            Numero = Interlocked.Increment(ref _numero), ClienteId = cliente, Fecha = fecha, ValidezHasta = fecha.AddDays(15)
        };
        db.Presupuestos.Add(p);
        await db.SaveChangesAsync();
        return p.Id;
    }

    private static async Task SeedContacto(BranchApiFactory factory, Guid presupuesto, Guid estado, DateOnly fecha, DateOnly? proximo = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.PresupuestoContactos.Add(new PresupuestoContacto
        {
            PresupuestoId = presupuesto, EstadoSeguimientoId = estado, Fecha = fecha, ProximoContacto = proximo,
            FechaHora = new DateTimeOffset(fecha.ToDateTime(new TimeOnly(15, 0)), TimeSpan.Zero), Usuario = "test"
        });
        await db.SaveChangesAsync();
    }

    private static async Task SeedVenta(BranchApiFactory factory, Guid sucursal, Guid cliente, DateOnly fecha, EstadoVenta estado = EstadoVenta.Confirmada)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var deposito = sucursal == Sf ? SeedData.SanFranciscoDepositoId : SeedData.BuenosAiresDepositoId;
        var producto = NewProduct(deposito, "seg");
        db.TiposCesped.Add(producto);
        var tax = await db.AlicuotasIva.FirstAsync();
        var venta = NewSale(sucursal, deposito, cliente, producto.Id, tax.Id);
        venta.FechaVenta = fecha; venta.Estado = estado;
        db.Ventas.Add(venta);
        await db.SaveChangesAsync();
    }

    private static async Task SeedUsuario(BranchApiFactory factory, string nombre, Guid sucursal, bool seguimiento)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<Usuario>>();
        var permisos = PermisosMatriz.Todos();
        permisos.Modulos["presupuestos"]["seguimiento"] = seguimiento;
        var usuario = new Usuario
        {
            Nombre = nombre, NombreUsuario = nombre, Rol = "Usuario", Activo = true, DebeCambiarPassword = false,
            SucursalId = sucursal, PermisosJson = JsonSerializer.Serialize(permisos)
        };
        usuario.PasswordHash = hasher.HashPassword(usuario, "Test123!");
        db.Usuarios.Add(usuario);
        await db.SaveChangesAsync();
    }

    private static async Task WithDatabase(string prefix, Func<BranchApiFactory, string, Task> test)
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
            await test(factory, name);
        }
        finally { NpgsqlConnection.ClearAllPools(); await DropDatabase(master, name); }
    }
}
