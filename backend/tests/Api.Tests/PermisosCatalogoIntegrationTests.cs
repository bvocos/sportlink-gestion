using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Api.Features.Auth;
using Api.Shared.Database;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using static Api.Tests.BranchTestHost;

namespace Api.Tests;

/// <summary>
/// Catálogo de permisos con metadatos, acciones separadas (importaciones, pedidos, entregar, cancelar, transferir,
/// eliminar productos), migración de datos que copia los accesos actuales y sesión con permisos en vivo.
/// </summary>
public sealed class PermisosCatalogoIntegrationTests
{
    private static readonly Guid Sf = SeedData.SanFranciscoSucursalId;
    private static readonly Guid Ba = SeedData.BuenosAiresSucursalId;

    // ── Catálogo ───────────────────────────────────────────────────────────────
    [Fact]
    public void Catalogo_EsCoherente()
    {
        foreach (var (modulo, accion) in Permissions.TodasLasAcciones())
        {
            Assert.False(string.IsNullOrWhiteSpace(modulo.Etiqueta)); Assert.False(string.IsNullOrWhiteSpace(modulo.Descripcion));
            Assert.Contains(modulo.Grupo, Permissions.Grupos);
            Assert.False(string.IsNullOrWhiteSpace(accion.Etiqueta), $"{modulo.Clave}.{accion.Clave} sin etiqueta");
            Assert.False(string.IsNullOrWhiteSpace(accion.Descripcion), $"{modulo.Clave}.{accion.Clave} sin descripción");
            foreach (var requerida in accion.Requiere)
                Assert.True(Permissions.Buscar(requerida) is not null, $"{modulo.Clave}.{accion.Clave} requiere {requerida}, que no existe");
            if (accion.Clave != "ver") Assert.Contains($"{modulo.Clave}.ver", accion.Requiere);
            if (accion.HeredaDe is { } origen)
            {
                // El origen puede ser una acción histórica que ya no está en el catálogo (stock.eliminar).
                var partes = origen.Split('.');
                Assert.True(Permissions.Buscar(origen) is not null ||
                    PermisosCatalogMigration.CatalogoHistorico.TryGetValue(partes[0], out var historicas) && historicas.Contains(partes[1]),
                    $"{modulo.Clave}.{accion.Clave} hereda de {origen}, que no existe");
            }
            if (modulo.RequiereFlagSucursal is { } flag) Assert.Contains(flag, new[] { "usaImportaciones", "usaPedidos", "usaCuentasCaja", "usaContabilidad" });
            if (modulo.RequiereFlagSucursal is { } flagModulo) Assert.Contains(flagModulo, Permissions.FlagsSucursal);
            if (accion.RequiereFlagSucursal is { } flagAccion) Assert.Contains(flagAccion, Permissions.FlagsSucursal);
        }
        Assert.Equal(["ventas", "cuotas"], Permissions.ModulosConMontos);
        Assert.DoesNotContain("eliminar", Permissions.Catalogo["stock"]);
        Assert.DoesNotContain("verMontos", Permissions.Catalogo["ventas"]);
        Assert.Equal(["ver", "crear", "editar", "entregar", "cancelar", "eliminar"], Permissions.Catalogo["ventas"]);
        Assert.Equal(["ver", "crear", "editar", "recibir", "cancelar", "eliminar"], Permissions.Catalogo["pedidos"]);

        var todos = PermisosMatriz.Todos();
        Assert.True(todos.Puede("pedidos", "recibir")); Assert.True(todos.PuedeVerMontos("cuotas"));
        Assert.Empty(todos.Validar());
        // Las requests nuevas no pueden mandar acciones o módulos inexistentes...
        var vieja = JsonSerializer.Deserialize<PermisosMatriz>("""{"stock":{"ver":true,"eliminar":true}}""")!;
        Assert.True(vieja.Validar().ContainsKey("permisos.stock"));
        Assert.True(JsonSerializer.Deserialize<PermisosMatriz>("""{"inventado":{"ver":true}}""")!.Validar().ContainsKey("permisos.inventado"));
        // ...pero leer datos guardados con claves viejas no falla.
        Assert.True(PermisosMatriz.DesdeJson("""{"stock":{"ver":true,"eliminar":true}}""").Puede("stock", "ver"));
    }

    [Fact]
    public void Perfiles_RespetanLasDependencias_YUsanAccionesExistentes()
    {
        Assert.Equal(["soloLectura", "vendedor", "administrativo", "sinAccesos"], Permissions.Perfiles.Select(x => x.Clave));
        foreach (var perfil in Permissions.Perfiles)
        {
            Assert.All(perfil.Permisos, x => Assert.NotNull(Permissions.Buscar(x)));
            Assert.Equal(perfil.Permisos.Order(), Permissions.ConDependencias(perfil.Permisos).Order());
        }
        var soloLectura = Permissions.Perfiles[0].Permisos;
        Assert.All(soloLectura, x => Assert.EndsWith(".ver", x));
        Assert.DoesNotContain(soloLectura, x => x.StartsWith("caja.") || x.StartsWith("gastos.") || x.StartsWith("rentabilidad."));
        var administrativo = Permissions.Perfiles[2].Permisos;
        Assert.DoesNotContain(administrativo, x => x.EndsWith(".eliminar") || x == "stock.editar" || x.StartsWith("rentabilidad."));
        Assert.Contains("caja.transferir", administrativo); Assert.Contains("pedidos.recibir", administrativo);
        // caja.moverBanco: en los perfiles que tienen caja.crear, y en ningún otro.
        Assert.All(Permissions.Perfiles, p => Assert.Equal(p.Permisos.Contains("caja.crear"), p.Permisos.Contains("caja.moverBanco")));
        Assert.Contains("caja.moverBanco", administrativo);
    }

    [Fact]
    public void Contabilidad_EnFinanzas_ConFlag_SinPerfiles_YLaMigracionNoConcedeNada()
    {
        var modulo = Permissions.Modulos.Single(x => x.Clave == "contabilidad");
        Assert.Equal("Finanzas", modulo.Grupo);
        Assert.Equal(Permissions.FlagContabilidad, modulo.RequiereFlagSucursal);
        Assert.Equal("usaContabilidad", Permissions.FlagContabilidad);
        Assert.Equal(["ver", "crear", "editar", "eliminar", "conciliar", "exportar", "configurar", "importar"], Permissions.Catalogo["contabilidad"]);
        Assert.True(Permissions.Buscar("contabilidad.eliminar")!.Sensible);
        // Importar la planilla: sensible, solo con el flag de la sucursal, y nadie lo recibe por perfil, herencia ni migración.
        var importar = Permissions.Buscar("contabilidad.importar")!;
        Assert.True(importar.Sensible);
        Assert.Equal(Permissions.FlagContabilidad, importar.RequiereFlagSucursal);
        Assert.True(PermisosMatriz.Todos().Puede("contabilidad", "importar"));
        Assert.False(PermisosMatriz.DesdeJson("""{"contabilidad":{"ver":true,"crear":true,"editar":true,"eliminar":true,"conciliar":true,"exportar":true,"configurar":true}}""").Puede("contabilidad", "importar"));
        Assert.True(Permissions.Buscar("contabilidad.configurar")!.Sensible);
        Assert.All(modulo.Acciones, a => Assert.Null(a.HeredaDe)); // nadie lo recibe por herencia
        // Ningún perfil predefinido lo trae; el Administrador lo tiene como todo.
        Assert.All(Permissions.Perfiles, p => Assert.DoesNotContain(p.Permisos, x => x.StartsWith("contabilidad.")));
        Assert.True(PermisosMatriz.Todos().Puede("contabilidad", "configurar"));
        // La migración de permisos no escribe nada de contabilidad (ni en usuarios con todo lo demás) y sigue idempotente.
        var completo = JsonSerializer.Serialize(PermisosMatriz.Todos().Modulos.Where(x => x.Key != "contabilidad").ToDictionary(x => x.Key, x => x.Value));
        var migrado = PermisosCatalogMigration.Migrar(completo, out var copiadas) ?? completo;
        Assert.DoesNotContain(copiadas, x => x.StartsWith("contabilidad."));
        Assert.Null(JsonNode.Parse(migrado)!["contabilidad"]);
        Assert.Null(PermisosCatalogMigration.Migrar(migrado, out _));
        foreach (var legacy in new[] { """["caja","gastos","rentabilidad"]""", "[]" })
        {
            var json = PermisosCatalogMigration.Migrar(legacy, out _)!;
            Assert.Null(JsonNode.Parse(json)!["contabilidad"]);
            Assert.False(PermisosMatriz.DesdeJson(legacy).Puede("contabilidad", "ver"));
        }
    }

    [Fact]
    public void CajaMoverBanco_RequiereCajaCrear_HeredaDeCajaCrear_ConFlag_Sensible()
    {
        var accion = Permissions.Buscar("caja.moverBanco");
        Assert.NotNull(accion);
        Assert.Equal("Ingresar y retirar dinero en cajas Banco", accion.Etiqueta);
        Assert.Contains("caja.crear", accion.Requiere); Assert.Contains("caja.ver", accion.Requiere);
        Assert.Equal("caja.crear", accion.HeredaDe);
        Assert.Equal(Permissions.FlagCuentasCaja, accion.RequiereFlagSucursal);
        Assert.True(accion.Sensible); // incluye retiros
        Assert.Equal(["caja.moverBanco", "caja.ver", "caja.crear"], Permissions.ConDependencias(["caja.moverBanco"]));
    }

    // ── Endpoints re-asignados ─────────────────────────────────────────────────
    private static readonly (string Method, string Route, string Nueva, string? Vieja)[] EndpointsReasignados =
    [
        ("POST", "/api/ventas/{id:guid}/entregar", "ventas.entregar", "ventas.editar"),
        ("POST", "/api/ventas/{id:guid}/confirmar", "ventas.entregar", "ventas.editar"),
        ("POST", "/api/ventas/{id:guid}/cancelar", "ventas.cancelar", "ventas.editar"),
        ("POST", "/api/ventas/{id:guid}/seguimiento-saldo", "ventas.editar", null),
        ("POST", "/api/caja/transferencias", "caja.transferir", "caja.crear"),
        ("DELETE", "/api/maestros/tipos-cesped/{id:guid}", "administracion.eliminar", "administracion.editar"),
        ("GET", "/api/importaciones/", "importaciones.ver", "stock.ver"),
        ("GET", "/api/importaciones/saldos", "importaciones.ver", "stock.ver"),
        ("GET", "/api/importaciones/{id:guid}", "importaciones.ver", "stock.ver"),
        ("GET", "/api/importaciones/{id:guid}/ventas", "importaciones.ver", "stock.ver"),
        ("POST", "/api/importaciones/", "importaciones.crear", "stock.crear"),
        ("POST", "/api/importaciones/recepcion", "importaciones.crear", "stock.crear"),
        ("PUT", "/api/importaciones/{id:guid}", "importaciones.editar", "stock.editar"),
        ("DELETE", "/api/importaciones/{id:guid}", "importaciones.eliminar", "stock.eliminar"),
        ("GET", "/api/ventas/importaciones/saldos", "ventas.crear", null),
        ("GET", "/api/pedidos/", "pedidos.ver", "stock.ver"),
        ("GET", "/api/pedidos/{id:guid}", "pedidos.ver", "stock.ver"),
        ("GET", "/api/pedidos/{id:guid}/pdf", "pedidos.ver", "stock.ver"),
        ("POST", "/api/pedidos/", "pedidos.crear", "stock.crear"),
        ("PUT", "/api/pedidos/{id:guid}", "pedidos.editar", "stock.editar"),
        ("POST", "/api/pedidos/{id:guid}/enviar", "pedidos.editar", "stock.editar"),
        ("POST", "/api/pedidos/{id:guid}/reabrir", "pedidos.editar", "stock.editar"),
        ("POST", "/api/pedidos/{id:guid}/recepcion", "pedidos.recibir", "stock.crear"),
        ("POST", "/api/pedidos/{id:guid}/cancelar", "pedidos.cancelar", "stock.editar"),
        ("DELETE", "/api/pedidos/{id:guid}", "pedidos.eliminar", "stock.eliminar"),
        ("POST", "/api/stock/ingresos", "stock.crear", null),
        ("POST", "/api/stock/ajustes", "stock.editar", null)
    ];

    [Fact]
    public async Task EndpointsReasignados_ExigenLaAccionNueva_YNoLaVieja()
    {
        await WithDatabase("SportlinkPermisosEndpoints", async factory =>
        {
          foreach (var (method, route, nueva, vieja) in EndpointsReasignados)
          {
            var endpoint = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
                .SingleOrDefault(x => Normalizar(x.RoutePattern.RawText) == Normalizar(route) &&
                    x.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains(method) == true);
            Assert.True(endpoint is not null, $"No se encontró {method} {route}");
            var requisitos = endpoint!.Metadata.GetOrderedMetadata<AuthorizationPolicy>().SelectMany(p => p.Requirements).OfType<PermisoRequirement>().ToList();
            var claves = string.Join(",", requisitos.Select(r => $"{r.Modulo}.{r.Accion}"));
            Assert.True(claves == nueva, $"{method} {route}: {claves}");

            Assert.True(await Autoriza(requisitos, Principal(nueva)), $"{nueva} debería poder {method} {route}");
            if (vieja is not null) Assert.False(await Autoriza(requisitos, Principal(vieja)), $"{vieja} ya no debería poder {method} {route}");
            Assert.True(await Autoriza(requisitos, new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "Administrador")], "Test"))));
          }
        });
    }

    [Fact]
    public async Task EndpointReasignado_PorHttp_UsuarioConLaAccionViejaRecibe403()
    {
        await WithDatabase("SportlinkPermisosHttp", async factory =>
        {
            // Pedidos activos en Buenos Aires para probar el endpoint real.
            await Ejecutar(factory, async db =>
            {
                var ba = await db.Sucursales.SingleAsync(x => x.Id == Ba); ba.UsaImportaciones = false; ba.UsaPedidos = true;
                await db.SaveChangesAsync();
            });
            await SeedUsuario(factory, "viejo", Ba, """{"stock":{"ver":true,"crear":true,"editar":true},"pedidos":{"ver":true}}""");
            await SeedUsuario(factory, "nuevo", Ba, """{"pedidos":{"ver":true,"crear":true}}""");
            using var viejo = await LoginUser(factory, "viejo", "Test123!");
            using var nuevo = await LoginUser(factory, "nuevo", "Test123!");
            var pedido = new { fecha = "2026-12-07", proveedor = (string?)null, observaciones = (string?)null, lineas = Array.Empty<object>() };
            Assert.Equal(HttpStatusCode.Forbidden, (await viejo.PostAsJsonAsync("/api/pedidos", pedido)).StatusCode);
            Assert.Equal(HttpStatusCode.Created, (await nuevo.PostAsJsonAsync("/api/pedidos", pedido)).StatusCode);
        });
    }

    // ── Migración de datos ─────────────────────────────────────────────────────
    [Fact]
    public void Migrar_CopiaLosAccesosSeparados_SinSobrescribir()
    {
        var json = PermisosCatalogMigration.Migrar("""
            {"ventas":{"ver":true,"crear":true,"editar":true,"eliminar":false},"ventas.verMontos":false,
             "stock":{"ver":true,"crear":true,"editar":false,"eliminar":true},
             "caja":{"ver":true,"crear":true,"editar":false},"administracion":{"ver":true,"crear":false,"editar":true},
             "pedidos":{"recibir":false},"extra":{"cosa":true}}
            """, out var copiadas);
        var o = JsonNode.Parse(json!)!.AsObject();
        Assert.True((bool)o["ventas"]!["entregar"]!); Assert.True((bool)o["ventas"]!["cancelar"]!);
        Assert.Equal([true, true, false, true], new[] { "ver", "crear", "editar", "eliminar" }.Select(a => (bool)o["importaciones"]![a]!));
        Assert.True((bool)o["pedidos"]!["ver"]!); Assert.True((bool)o["pedidos"]!["crear"]!);
        Assert.False((bool)o["pedidos"]!["editar"]!); Assert.False((bool)o["pedidos"]!["cancelar"]!);
        Assert.True((bool)o["pedidos"]!["eliminar"]!);
        Assert.False((bool)o["pedidos"]!["recibir"]!); // ya existía: no se sobrescribe
        Assert.True((bool)o["caja"]!["transferir"]!); Assert.True((bool)o["administracion"]!["eliminar"]!);
        Assert.True((bool)o["caja"]!["moverBanco"]!);
        Assert.True((bool)o["stock"]!["eliminar"]!); Assert.True((bool)o["extra"]!["cosa"]!); // claves desconocidas se conservan
        Assert.False((bool)o["ventas.verMontos"]!);
        Assert.DoesNotContain(copiadas, x => x.StartsWith("pedidos.recibir"));
        // Segunda pasada: nada que cambiar.
        Assert.Null(PermisosCatalogMigration.Migrar(json, out var segunda)); Assert.Empty(segunda);
    }

    [Fact]
    public void Migrar_VentasEditarFalse_CopiaFalse_YSinOrigenEscribeFalse()
    {
        var o = JsonNode.Parse(PermisosCatalogMigration.Migrar("""{"ventas":{"ver":true,"editar":false}}""", out _)!)!.AsObject();
        Assert.False((bool)o["ventas"]!["entregar"]!); Assert.False((bool)o["ventas"]!["cancelar"]!);
        Assert.False((bool)o["pedidos"]!["ver"]!); Assert.False((bool)o["caja"]!["transferir"]!);
        Assert.False((bool)o["caja"]!["moverBanco"]!);
        Assert.Null(o["ventas.verMontos"]); // verMontos no se hereda de nada
    }

    [Fact]
    public void Migrar_MoverBanco_SeHeredaDeCajaCrear_SinPisarLoExistente()
    {
        static bool? MoverBanco(string json) =>
            (bool?)JsonNode.Parse(PermisosCatalogMigration.Migrar(json, out _) ?? json)!["caja"]?["moverBanco"];
        Assert.True(MoverBanco("""{"caja":{"ver":true,"crear":true}}"""));
        Assert.False(MoverBanco("""{"caja":{"ver":true,"crear":false}}"""));
        Assert.False(MoverBanco("""{"caja":{"ver":true}}"""));
        // Ya existía (aunque contradiga a caja.crear): no se pisa.
        Assert.False(MoverBanco("""{"caja":{"ver":true,"crear":true,"moverBanco":false}}"""));
        // Idempotente: la segunda pasada no cambia nada.
        var primera = PermisosCatalogMigration.Migrar("""{"caja":{"ver":true,"crear":true}}""", out _);
        Assert.Null(PermisosCatalogMigration.Migrar(primera, out _));
    }

    [Fact]
    public void Migrar_FormatoLegacy_UsaElCatalogoHistorico()
    {
        var o = JsonNode.Parse(PermisosCatalogMigration.Migrar("""["ventas","stock","caja","inexistente"]""", out var copiadas)!)!.AsObject();
        Assert.Contains("formato legacy convertido", copiadas);
        Assert.True((bool)o["ventas"]!["editar"]!); Assert.True((bool)o["ventas"]!["entregar"]!); Assert.True((bool)o["ventas.verMontos"]!);
        Assert.False((bool)o["stock"]!["editar"]!); // regla legacy: sin ajustes manuales
        Assert.True((bool)o["stock"]!["eliminar"]!); // del catálogo histórico
        Assert.True((bool)o["importaciones"]!["eliminar"]!); Assert.True((bool)o["pedidos"]!["recibir"]!);
        Assert.False((bool)o["pedidos"]!["editar"]!);
        Assert.True((bool)o["caja"]!["transferir"]!); Assert.True((bool)o["caja"]!["moverBanco"]!);
        Assert.Null(o["inexistente"]);
        // Los módulos que no estaban quedan explícitamente en false (no aparecen como "nuevos" en la pantalla).
        Assert.False((bool)o["gastos"]!["ver"]!); Assert.False((bool)o["cuotas.verMontos"]!);
        Assert.False((bool)o["administracion"]!["eliminar"]!);
        // En runtime (sin migrar) el legacy da lo mismo, sin las claves que ya no existen.
        var matriz = PermisosMatriz.DesdeJson("""["stock"]""");
        Assert.True(matriz.Puede("pedidos", "recibir")); Assert.False(matriz.Puede("stock", "editar")); Assert.False(matriz.Puede("stock", "eliminar"));
        Assert.Empty(matriz.Validar());
    }

    [Fact]
    public async Task RunAsync_ActualizaUsuarios_SinTocarAdministradores_YEsIdempotente()
    {
        await WithDatabase("SportlinkPermisosMigracion", async factory =>
        {
            var admin = await Ejecutar(factory, db => db.Usuarios.Where(x => x.NombreUsuario == "admin").Select(x => new { x.Id, x.PermisosJson, x.UpdatedAt }).SingleAsync());
            await SeedUsuario(factory, "legacy", Sf, """["stock","ventas"]""");
            await SeedUsuario(factory, "objeto", Sf, """{"stock":{"ver":true,"crear":false},"caja":{"ver":true,"crear":true}}""");
            await SeedUsuario(factory, "completo", Sf, JsonSerializer.Serialize(PermisosMatriz.Todos()));
            await SeedUsuario(factory, "sinCrear", Sf, """{"caja":{"ver":true,"crear":false}}""");
            var antes = await Ejecutar(factory, db => db.Usuarios.ToDictionaryAsync(x => x.NombreUsuario, x => x.UpdatedAt));
            var auditoriaAntes = await Ejecutar(factory, db => db.RegistrosAuditoria.CountAsync());

            var actualizados = await Ejecutar(factory, db => PermisosCatalogMigration.RunAsync(db, NullLogger.Instance));
            Assert.Equal(3, actualizados);
            var usuarios = await Ejecutar(factory, db => db.Usuarios.ToDictionaryAsync(x => x.NombreUsuario));
            Assert.Equal(admin.PermisosJson, usuarios["admin"].PermisosJson);
            var objeto = PermisosMatriz.DesdeJson(usuarios["objeto"].PermisosJson);
            Assert.True(objeto.Puede("pedidos", "ver")); Assert.False(objeto.Puede("pedidos", "crear")); Assert.True(objeto.Puede("caja", "transferir"));
            // caja.moverBanco: activo para quien tenía caja.crear, inactivo para quien no.
            Assert.True(objeto.Puede("caja", "moverBanco"));
            Assert.False(PermisosMatriz.DesdeJson(usuarios["sinCrear"].PermisosJson).Puede("caja", "moverBanco"));
            Assert.Equal(usuarios["completo"].PermisosJson, JsonSerializer.Serialize(PermisosMatriz.Todos()));
            Assert.StartsWith("{", usuarios["legacy"].PermisosJson);
            Assert.True(PermisosMatriz.DesdeJson(usuarios["legacy"].PermisosJson).Puede("importaciones", "eliminar"));
            // Sin auditoría engañosa ni cambio de UpdatedAt.
            Assert.All(usuarios, u => Assert.Equal(antes[u.Key], u.Value.UpdatedAt));
            Assert.Equal(auditoriaAntes, await Ejecutar(factory, db => db.RegistrosAuditoria.CountAsync()));

            Assert.Equal(0, await Ejecutar(factory, db => PermisosCatalogMigration.RunAsync(db, NullLogger.Instance)));
        });
    }

    // ── Permisos en vivo ───────────────────────────────────────────────────────
    [Fact]
    public async Task SesionEnVivo_CambiosDePermisosYDesactivacion_SinVolverAIngresar()
    {
        await WithDatabase("SportlinkPermisosEnVivo", async factory =>
        {
            await SeedUsuario(factory, "cajero", Sf, """{"gastos":{"ver":true},"caja":{"ver":true}}""");
            await SeedUsuario(factory, "borrable", Sf, """{"gastos":{"ver":true}}""");
            using var admin = await LoginAdmin(factory, Sf);
            using var cajero = await LoginUser(factory, "cajero", "Test123!");
            Assert.Equal(HttpStatusCode.OK, (await cajero.GetAsync("/api/gastos?page=1&pageSize=10")).StatusCode);

            // El admin le quita Gastos: la misma sesión recibe 403 y /me lo refleja, sin volver a ingresar.
            var id = await IdDe(factory, "cajero");
            Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"/api/usuarios/{id}",
                Usuario("cajero", JsonNode.Parse("""{"caja":{"ver":true}}"""), activo: true))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cajero.GetAsync("/api/gastos?page=1&pageSize=10")).StatusCode);
            var me = await cajero.GetFromJsonAsync<JsonElement>("/api/auth/me");
            Assert.False(me.GetProperty("permisos").TryGetProperty("gastos", out var gastos) && gastos.TryGetProperty("ver", out var ver) && ver.GetBoolean());
            Assert.True(me.GetProperty("permisos").GetProperty("caja").GetProperty("ver").GetBoolean());

            // Se le devuelve: vuelve a poder.
            Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"/api/usuarios/{id}",
                Usuario("cajero", JsonNode.Parse("""{"caja":{"ver":true},"gastos":{"ver":true}}"""), activo: true))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await cajero.GetAsync("/api/gastos?page=1&pageSize=10")).StatusCode);

            // Desactivado → 401 en la misma sesión.
            Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"/api/usuarios/{id}",
                Usuario("cajero", JsonNode.Parse("""{"caja":{"ver":true}}"""), activo: false))).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await cajero.GetAsync("/api/auth/me")).StatusCode);

            // Eliminado → 401 en la misma sesión.
            using var borrable = await LoginUser(factory, "borrable", "Test123!");
            Assert.Equal(HttpStatusCode.OK, (await borrable.GetAsync("/api/auth/me")).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/usuarios/{await IdDe(factory, "borrable")}")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await borrable.GetAsync("/api/gastos?page=1&pageSize=10")).StatusCode);

            // El administrador con X-Sucursal-Id sigue operando sobre la sucursal elegida.
            var meAdmin = await admin.GetFromJsonAsync<JsonElement>("/api/auth/me");
            Assert.Equal(Sf, meAdmin.GetProperty("sucursalId").GetGuid());
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/caja")).StatusCode);
        });
    }

    [Fact]
    public async Task SesionEnVivo_CambioDirectoEnLaBase_SeAplicaAlVencerLaCache()
    {
        await WithDatabase("SportlinkPermisosCache", async factory =>
        {
            await SeedUsuario(factory, "lector", Sf, """{"gastos":{"ver":true}}""");
            using var lector = await LoginUser(factory, "lector", "Test123!");
            Assert.Equal(HttpStatusCode.OK, (await lector.GetAsync("/api/gastos?page=1&pageSize=10")).StatusCode);
            // Cambio por fuera de la API (sin invalidación): se aplica al vencer el TTL; invalidando, al instante.
            await Ejecutar(factory, async db =>
            {
                var u = await db.Usuarios.SingleAsync(x => x.NombreUsuario == "lector"); u.PermisosJson = """{"gastos":{"ver":false}}""";
                await db.SaveChangesAsync();
            });
            Assert.Equal(HttpStatusCode.OK, (await lector.GetAsync("/api/gastos?page=1&pageSize=10")).StatusCode);
            SesionVigente.Invalidar(factory.Services.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(), await IdDe(factory, "lector"));
            Assert.Equal(HttpStatusCode.Forbidden, (await lector.GetAsync("/api/gastos?page=1&pageSize=10")).StatusCode);
        });
    }

    // ── Catálogo y usuarios por API ────────────────────────────────────────────
    [Fact]
    public async Task CatalogoApi_SoloAdministrador_ConFlagsYPerfiles_YUsuariosDevuelveLoGuardado()
    {
        await WithDatabase("SportlinkPermisosCatalogoApi", async factory =>
        {
            await SeedUsuario(factory, "comun", Sf, """{"ventas":{"ver":true}}""");
            using var admin = await LoginAdmin(factory, Sf);
            using var comun = await LoginUser(factory, "comun", "Test123!");
            Assert.Equal(HttpStatusCode.Forbidden, (await comun.GetAsync("/api/permisos/catalogo")).StatusCode);

            var catalogo = await admin.GetFromJsonAsync<JsonElement>("/api/permisos/catalogo");
            Assert.Equal(["Comercial", "Finanzas", "Sistema"], catalogo.GetProperty("grupos").EnumerateArray().Select(x => x.GetString()));
            var modulos = catalogo.GetProperty("modulos").EnumerateArray().ToDictionary(x => x.GetProperty("clave").GetString()!);
            Assert.Equal("usaPedidos", modulos["pedidos"].GetProperty("requiereFlagSucursal").GetString());
            Assert.Equal("usaImportaciones", modulos["importaciones"].GetProperty("requiereFlagSucursal").GetString());
            Assert.Equal("usaContabilidad", modulos["contabilidad"].GetProperty("requiereFlagSucursal").GetString());
            Assert.Equal("Finanzas", modulos["contabilidad"].GetProperty("grupo").GetString());
            var importar = modulos["contabilidad"].GetProperty("acciones").EnumerateArray().Single(x => x.GetProperty("clave").GetString() == "importar");
            Assert.True(importar.GetProperty("sensible").GetBoolean());
            Assert.Equal("usaContabilidad", importar.GetProperty("requiereFlagSucursal").GetString());
            Assert.Equal(JsonValueKind.Null, importar.GetProperty("heredaDe").ValueKind);
            var transferir = modulos["caja"].GetProperty("acciones").EnumerateArray().Single(x => x.GetProperty("clave").GetString() == "transferir");
            Assert.Equal("usaCuentasCaja", transferir.GetProperty("requiereFlagSucursal").GetString());
            Assert.Equal("caja.crear", transferir.GetProperty("heredaDe").GetString());
            var moverBanco = modulos["caja"].GetProperty("acciones").EnumerateArray().Single(x => x.GetProperty("clave").GetString() == "moverBanco");
            Assert.Equal("usaCuentasCaja", moverBanco.GetProperty("requiereFlagSucursal").GetString());
            Assert.Equal("caja.crear", moverBanco.GetProperty("heredaDe").GetString());
            Assert.Contains("caja.crear", moverBanco.GetProperty("requiere").EnumerateArray().Select(x => x.GetString()));
            Assert.True(moverBanco.GetProperty("sensible").GetBoolean());
            var montos = modulos["ventas"].GetProperty("acciones").EnumerateArray().Single(x => x.GetProperty("clave").GetString() == "verMontos");
            Assert.True(montos.GetProperty("sensible").GetBoolean());
            var perfiles = catalogo.GetProperty("perfiles").EnumerateArray().ToList();
            Assert.Equal(4, perfiles.Count);
            foreach (var perfil in perfiles)
            {
                var permisos = perfil.GetProperty("permisos").EnumerateArray().Select(x => x.GetString()!).ToList();
                Assert.Equal(permisos.Order(), Permissions.ConDependencias(permisos).Order());
            }

            // /api/usuarios devuelve las claves tal como están guardadas (sin completar las ausentes).
            var usuarios = await admin.GetFromJsonAsync<JsonElement>("/api/usuarios");
            var permisosComun = usuarios.EnumerateArray().Single(x => x.GetProperty("nombreUsuario").GetString() == "comun").GetProperty("permisos");
            Assert.Equal(["ventas"], permisosComun.EnumerateObject().Select(x => x.Name));
            Assert.Equal(["ver"], permisosComun.GetProperty("ventas").EnumerateObject().Select(x => x.Name));
        });
    }

    // ── Infraestructura ─────────────────────────────────────────────────────────
    private static string Normalizar(string? ruta) => (ruta ?? "").TrimEnd('/');

    private static ClaimsPrincipal Principal(params string[] permisos) =>
        new(new ClaimsIdentity(permisos.Select(x => new Claim("permiso", x)), "Test"));

    private static async Task<bool> Autoriza(IEnumerable<PermisoRequirement> requisitos, ClaimsPrincipal user)
    {
        var lista = requisitos.ToList();
        var context = new AuthorizationHandlerContext(lista, user, null);
        await new PermisoHandler().HandleAsync(context);
        return context.HasSucceeded;
    }

    private static object Usuario(string nombre, JsonNode? permisos, bool activo) => new
    {
        nombre, nombreUsuario = nombre, password = (string?)null, rol = "Usuario", permisos, activo, sucursalId = Sf
    };

    private static Task<Guid> IdDe(BranchApiFactory factory, string nombre) =>
        Ejecutar(factory, db => db.Usuarios.Where(x => x.NombreUsuario == nombre).Select(x => x.Id).SingleAsync());

    private static async Task<T> Ejecutar<T>(BranchApiFactory factory, Func<AppDbContext, Task<T>> accion)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await accion(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private static async Task Ejecutar(BranchApiFactory factory, Func<AppDbContext, Task> accion)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await accion(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private static async Task SeedUsuario(BranchApiFactory factory, string nombre, Guid sucursal, string permisosJson)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<Usuario>>();
        (await db.Usuarios.SingleAsync(x => x.NombreUsuario == "admin")).DebeCambiarPassword = false;
        var usuario = new Usuario
        {
            Nombre = nombre, NombreUsuario = nombre, Rol = "Usuario", Activo = true, DebeCambiarPassword = false,
            SucursalId = sucursal, PermisosJson = permisosJson
        };
        usuario.PasswordHash = hasher.HashPassword(usuario, "Test123!");
        db.Usuarios.Add(usuario);
        await db.SaveChangesAsync();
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
