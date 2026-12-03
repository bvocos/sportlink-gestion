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
/// Depósitos que no controlan stock ("ficticios") y código de importación obligatorio en el depósito real.
/// </summary>
public sealed class DepositoSinControlStockIntegrationTests
{
    private sealed record Seeded(Guid Sucursal, Guid Real, Guid Ficticio, Guid Viejo, Guid Importado, Guid Nacional,
        Guid PorLotes, Guid ProductoBa, Guid Cliente, Guid Iva, Guid Importacion, Guid VentaVieja);

    [Fact]
    public async Task Ventas_EnDepositoFicticioYCodigoObligatorioEnElReal()
    {
        await WithDatabase("SportlinkFicticioVentas", async factory =>
        {
            var s = await Seed(factory.Services);
            using var admin = await LoginAdmin(factory, s.Sucursal);

            // ── Depósito ficticio ──────────────────────────────────────────────
            // Producto de la sucursal no asignado al depósito, importado y sin código, más m² de los que "hay".
            var ficticia = await admin.PostAsJsonAsync("/api/ventas", Body(s, s.Ficticio, Line(s.Importado, "verde", 1000m)));
            Assert.Equal(HttpStatusCode.Created, ficticia.StatusCode);
            var venta = await ficticia.Content.ReadFromJsonAsync<JsonElement>();
            var ventaId = venta.GetProperty("id").GetGuid();
            Assert.False(venta.GetProperty("mueveStock").GetBoolean());
            Assert.Equal("Verde", venta.GetProperty("lineas")[0].GetProperty("color").GetString());
            Assert.Equal(0, await Movimientos(factory, ventaId));

            // Producto por lotes sin lote: permitido y la línea queda sin lote.
            var lotes = await admin.PostAsJsonAsync("/api/ventas", Body(s, s.Ficticio, Line(s.PorLotes, null, 30m)));
            Assert.Equal(HttpStatusCode.Created, lotes.StatusCode);
            var ventaLotes = await lotes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(JsonValueKind.Null, ventaLotes.GetProperty("lineas")[0].GetProperty("loteStockId").ValueKind);

            // Producto de otra sucursal, código de importación, color inválido o faltante: rechazados.
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/ventas", Body(s, s.Ficticio, Line(s.ProductoBa, null, 1m)))).StatusCode);
            var conCodigo = await admin.PostAsJsonAsync("/api/ventas", Body(s, s.Ficticio, Line(s.Importado, "Verde", 1m, s.Importacion)));
            Assert.Equal(HttpStatusCode.BadRequest, conCodigo.StatusCode);
            Assert.Contains(SucursalConfigService.DepositoSinCodigoImportacion, await conCodigo.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/ventas", Body(s, s.Ficticio, Line(s.Importado, "Rojo", 1m)))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/ventas", Body(s, s.Ficticio, Line(s.Importado, null, 1m)))).StatusCode);

            // Editar, cancelar y eliminar una venta ficticia: no toca stock y MueveStock sigue en false.
            var editada = await admin.PutAsJsonAsync($"/api/ventas/{ventaId}", Body(s, s.Ficticio, Line(s.Importado, "Arena", 2000m)));
            Assert.Equal(HttpStatusCode.OK, editada.StatusCode);
            Assert.False((await editada.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("mueveStock").GetBoolean());
            Assert.Equal(0, await Movimientos(factory, ventaId));
            Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/api/ventas/{ventaId}/cancelar", null)).StatusCode);
            Assert.Equal(0, await Movimientos(factory, ventaId));
            Assert.False(await MueveStock(factory, ventaId));
            Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/ventas/{ventaId}")).StatusCode);

            // ── Depósito real con importaciones ────────────────────────────────
            // Sin código: rechazado aunque haya "stock anterior sin código".
            var sinCodigo = await admin.PostAsJsonAsync("/api/ventas", Body(s, s.Real, Line(s.Importado, "Verde", 1m)));
            Assert.Equal(HttpStatusCode.BadRequest, sinCodigo.StatusCode);
            Assert.Contains("Indicá el código de importación", await sinCodigo.Content.ReadAsStringAsync());
            // Con código: OK y mueve stock.
            var conCodigoReal = await admin.PostAsJsonAsync("/api/ventas", Body(s, s.Real, Line(s.Importado, "Verde", 3m, s.Importacion)));
            Assert.Equal(HttpStatusCode.Created, conCodigoReal.StatusCode);
            var real = await conCodigoReal.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(real.GetProperty("mueveStock").GetBoolean());
            Assert.Equal(1, await Movimientos(factory, real.GetProperty("id").GetGuid()));

            // Venta vieja sin código: editarla sin tocar esa línea se tolera; agregar otra línea sin código, no.
            var mismaLinea = await admin.PutAsJsonAsync($"/api/ventas/{s.VentaVieja}", Body(s, s.Real, "Nota nueva", Line(s.Importado, "Verde", 5m)));
            Assert.Equal(HttpStatusCode.OK, mismaLinea.StatusCode);
            var otraLinea = await admin.PutAsJsonAsync($"/api/ventas/{s.VentaVieja}", Body(s, s.Real, "Nota nueva",
                Line(s.Importado, "Verde", 5m), Line(s.Importado, "Arena", 1m)));
            Assert.Equal(HttpStatusCode.BadRequest, otraLinea.StatusCode);
        });
    }

    [Fact]
    public async Task StockImportacionesYAdministracion_RespetanLosDepositosFicticios()
    {
        await WithDatabase("SportlinkFicticioStock", async factory =>
        {
            var s = await Seed(factory.Services);
            using var admin = await LoginAdmin(factory, s.Sucursal);

            // Stock: nada se puede ingresar, ajustar ni reasignar en un depósito ficticio.
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/stock/ingresos", new { depositoId = s.Ficticio, tipoCespedId = s.Nacional, cantidadM2 = 5m })).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/stock/ajustes", new { depositoId = s.Ficticio, tipoCespedId = s.Nacional, nuevoStockM2 = 1m, observaciones = "Prueba" })).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/stock/reasignar-importacion", new { depositoId = s.Ficticio, tipoCespedId = s.Importado, desdeImportacionId = (Guid?)null, haciaImportacionId = s.Importacion, cantidadM2 = 1m })).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/stock/reasignar-variante", new { depositoId = s.Ficticio, tipoCespedId = s.Nacional, colorDestino = "Verde", cantidadM2 = 1m })).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/stock/lotes", new
            {
                depositoId = s.Ficticio, tipoCespedId = s.PorLotes, color = (string?)null, observaciones = "Prueba",
                rollos = new[] { new { posicion = 'A', codigoBarra = "F-A", cantidadM2 = 10m }, new { posicion = 'B', codigoBarra = "F-B", cantidadM2 = 10m }, new { posicion = 'C', codigoBarra = "F-C", cantidadM2 = 10m } }
            })).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/importaciones/recepcion", new
            {
                importacionId = s.Importacion, depositoId = s.Ficticio, lineas = new[] { new { tipoCespedId = s.Importado, variantes = new[] { new { color = "Verde", cantidadM2 = 1m } } } }
            })).StatusCode);

            // GET /api/stock no lista el ficticio; su historial sigue visible en movimientos.
            var stock = await admin.GetFromJsonAsync<JsonElement>("/api/stock");
            Assert.DoesNotContain(stock.EnumerateArray(), x => x.GetProperty("id").GetGuid() == s.Ficticio);
            Assert.Contains(stock.EnumerateArray(), x => x.GetProperty("id").GetGuid() == s.Real);
            var historial = await admin.GetFromJsonAsync<JsonElement>($"/api/stock/movimientos?depositoId={s.Ficticio}&page=1&pageSize=50");
            Assert.Equal(1, historial.GetProperty("total").GetInt32());
            Assert.Equal("Ficticio", historial.GetProperty("items")[0].GetProperty("depositoNombre").GetString());
            // Saldos por importación de un ficticio: vacíos.
            var saldos = await admin.GetFromJsonAsync<JsonElement>($"/api/ventas/importaciones/saldos?depositoId={s.Ficticio}&tipoCespedId={s.Importado}");
            Assert.Equal(0, saldos.GetArrayLength());

            // ── Administración de depósitos ────────────────────────────────────
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync($"/api/sucursales/depositos/{s.Real}", new { nombre = "San Francisco", activo = true, controlaStock = false })).StatusCode);

            // Depósito "Viejo" (controla stock) con una venta que movió stock.
            var ventaVieja = await admin.PostAsJsonAsync("/api/ventas", Body(s, s.Viejo, Line(s.Nacional, null, 5m)));
            Assert.Equal(HttpStatusCode.Created, ventaVieja.StatusCode);
            var ventaViejaId = (await ventaVieja.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            var resumen = await admin.GetFromJsonAsync<JsonElement>($"/api/sucursales/depositos/{s.Viejo}/resumen");
            Assert.Equal(1, resumen.GetProperty("ventas").GetInt32());
            Assert.Equal(2, resumen.GetProperty("movimientos").GetInt32());
            Assert.Equal(15m, resumen.GetProperty("saldoTotalM2").GetDecimal());

            // true → false con historial: permitido.
            var aFicticio = await admin.PutAsJsonAsync($"/api/sucursales/depositos/{s.Viejo}", new { nombre = "Viejo", activo = true, controlaStock = false });
            Assert.Equal(HttpStatusCode.OK, aFicticio.StatusCode);
            Assert.False((await aFicticio.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("controlaStock").GetBoolean());
            // La venta vieja sigue su propio MueveStock: al cancelar devuelve el stock.
            Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/api/ventas/{ventaViejaId}/cancelar", null)).StatusCode);
            Assert.Equal(0, await Movimientos(factory, ventaViejaId));
            // Una venta nueva en ese depósito ya no mueve stock.
            var nueva = await admin.PostAsJsonAsync("/api/ventas", Body(s, s.Viejo, Line(s.Nacional, null, 500m)));
            Assert.Equal(HttpStatusCode.Created, nueva.StatusCode);
            Assert.False((await nueva.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("mueveStock").GetBoolean());
            // false → true con ventas ficticias: rechazado.
            Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync($"/api/sucursales/depositos/{s.Viejo}", new { nombre = "Viejo", activo = true, controlaStock = true })).StatusCode);
            // Omitir controlaStock no lo cambia.
            var renombrado = await admin.PutAsJsonAsync($"/api/sucursales/depositos/{s.Viejo}", new { nombre = "Viejo renombrado", activo = true });
            Assert.False((await renombrado.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("controlaStock").GetBoolean());

            // Lista de depósitos y filtros de ventas exponen la configuración.
            var depositos = await admin.GetFromJsonAsync<JsonElement>("/api/sucursales/depositos");
            Assert.Contains(depositos.EnumerateArray(), x => x.GetProperty("id").GetGuid() == s.Real && x.GetProperty("esPropio").GetBoolean() && x.GetProperty("controlaStock").GetBoolean());
            var filtros = await admin.GetFromJsonAsync<JsonElement>("/api/ventas/filtros");
            Assert.Contains(filtros.GetProperty("depositos").EnumerateArray(), x => x.GetProperty("id").GetGuid() == s.Ficticio && !x.GetProperty("controlaStock").GetBoolean());

            // Sin permisos de administrador: 403. Otra sucursal: no ve el depósito.
            using var usuario = await LoginUser(factory, "ficticio-sf", "Test123!");
            Assert.Equal(HttpStatusCode.Forbidden, (await usuario.GetAsync($"/api/sucursales/depositos/{s.Ficticio}/resumen")).StatusCode);
            using var adminBa = await LoginAdmin(factory, SeedData.BuenosAiresSucursalId);
            Assert.Equal(HttpStatusCode.NotFound, (await adminBa.GetAsync($"/api/sucursales/depositos/{s.Ficticio}/resumen")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await adminBa.PutAsJsonAsync($"/api/sucursales/depositos/{s.Ficticio}", new { nombre = "X", activo = true, controlaStock = true })).StatusCode);

            // Helper: un depósito inexistente se considera "controla stock".
            await using var scope = factory.Services.CreateAsyncScope();
            Assert.True(await SucursalConfigService.ControlaStock(scope.ServiceProvider.GetRequiredService<AppDbContext>(), Guid.NewGuid()));
        });
    }

    // ── Infraestructura ────────────────────────────────────────────────────────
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

    private static async Task<Seeded> Seed(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<Usuario>>();
        (await db.Usuarios.SingleAsync(x => x.NombreUsuario == "admin")).DebeCambiarPassword = false;
        var sf = SeedData.SanFranciscoSucursalId; var real = SeedData.SanFranciscoDepositoId;
        var ficticio = new Deposito { SucursalId = sf, Nombre = "Ficticio", ControlaStock = false };
        var viejo = new Deposito { SucursalId = sf, Nombre = "Viejo" };
        var importado = NewProduct(real, "Importado"); importado.EsImportado = true; importado.ControlPorLotes = false;
        importado.ColoresJson = JsonSerializer.Serialize(new[] { "Verde", "Arena" });
        var porLotes = NewProduct(real, "Por lotes");
        var cliente = NewClient(sf, "Ficticio");
        var importacion = new Importacion { SucursalId = sf, Codigo = "IMP-1", Fecha = new DateOnly(2026, 1, 10) };
        db.AddRange(ficticio, viejo, importado, porLotes, cliente, importacion);
        await db.SaveChangesAsync();
        var nacional = NewProduct(viejo.Id, "Nacional"); nacional.ControlPorLotes = false;
        var productoBa = NewProduct(SeedData.BuenosAiresDepositoId, "Buenos Aires"); productoBa.ControlPorLotes = false;
        var permisos = JsonSerializer.Serialize(PermisosMatriz.Todos());
        var usuario = new Usuario { Nombre = "Ficticio SF", NombreUsuario = "ficticio-sf", Rol = "Usuario", Activo = true, DebeCambiarPassword = false, SucursalId = sf, PermisosJson = permisos };
        usuario.PasswordHash = hasher.HashPassword(usuario, "Test123!");
        db.AddRange(nacional, productoBa, usuario);
        await db.SaveChangesAsync();
        var iva = (await db.AlicuotasIva.FirstAsync()).Id;
        MovimientoStock Ingreso(Guid deposito, Guid producto, decimal m2, Guid? imp = null, string? color = null) =>
            new() { DepositoId = deposito, TipoCespedId = producto, Tipo = TipoMovimientoStock.Ingreso, CantidadM2 = m2, Fecha = DateTime.UtcNow, ImportacionId = imp, Color = color };
        db.MovimientosStock.AddRange(
            Ingreso(real, importado.Id, 100m, importacion.Id, "Verde"),
            Ingreso(real, importado.Id, 50m),                // stock anterior sin código
            Ingreso(viejo.Id, nacional.Id, 20m),
            Ingreso(ficticio.Id, nacional.Id, 30m));          // historial del depósito ficticio
        // Venta vieja del depósito real con un producto importado sin código.
        var lineaVieja = new { TipoCespedId = importado.Id, Color = "Verde", CantidadM2 = 5m, PrecioCompraM2 = 10m, PrecioVentaM2 = 20m, Total = 100m, LoteStockId = (Guid?)null, ImportacionId = (Guid?)null };
        var ventaVieja = NewSale(sf, real, cliente.Id, importado.Id, iva);
        ventaVieja.Color = "Verde"; ventaVieja.CantidadM2 = 5m; ventaVieja.PrecioUnitario = 20m; ventaVieja.PrecioTotal = 100m;
        ventaVieja.CostoCompraUnitario = 10m; ventaVieja.CostoCompraTotal = 50m;
        ventaVieja.LineasJson = JsonSerializer.Serialize(new[] { lineaVieja });
        db.Ventas.Add(ventaVieja);
        await db.SaveChangesAsync();
        db.MovimientosStock.Add(new MovimientoStock { DepositoId = real, TipoCespedId = importado.Id, Tipo = TipoMovimientoStock.SalidaPorVenta, CantidadM2 = 5m, Fecha = DateTime.UtcNow, VentaId = ventaVieja.Id });
        await db.SaveChangesAsync();
        return new(sf, real, ficticio.Id, viejo.Id, importado.Id, nacional.Id, porLotes.Id, productoBa.Id, cliente.Id, iva, importacion.Id, ventaVieja.Id);
    }

    private static object Line(Guid producto, string? color, decimal m2, Guid? importacionId = null) => new
    {
        tipoCespedId = producto, color, cantidadM2 = m2, precioCompraM2 = 10m, precioVentaM2 = 20m, total = 20m * m2,
        loteStockId = (Guid?)null, importacionId
    };

    private static object Body(Seeded s, Guid deposito, params object[] lines) => Body(s, deposito, "", lines);

    private static object Body(Seeded s, Guid deposito, string observaciones, params object[] lines)
    {
        var first = JsonSerializer.SerializeToElement(lines[0]);
        return new
        {
            clienteId = s.Cliente, fechaVenta = DateOnly.FromDateTime(DateTime.Today),
            tipoCespedId = first.GetProperty("tipoCespedId").GetGuid(), color = first.GetProperty("color").GetString(),
            cantidadM2 = 1m, precioUnitario = 20m, precioTotal = 20m, montoEntrega = 0m, formaPago = "Contado",
            cantidadCuotas = (int?)null, estado = "Confirmada", fechaEntregaEstimada = (DateOnly?)null, observaciones,
            costoCompraUnitario = 10m, costoEnvio = 0m, otrosCostos = 0m, alicuotaIvaId = s.Iva, depositoId = deposito,
            lineas = lines
        };
    }

    private static async Task<int> Movimientos(BranchApiFactory factory, Guid ventaId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().MovimientosStock.CountAsync(x => x.VentaId == ventaId);
    }

    private static async Task<bool> MueveStock(BranchApiFactory factory, Guid ventaId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Ventas.IgnoreQueryFilters()
            .Where(x => x.Id == ventaId).Select(x => x.MueveStock).SingleAsync();
    }
}
