using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Api.Features.Auth;
using Api.Features.Presupuestos;
using Api.Shared.Common;
using Api.Shared.Database;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Api.Tests.BranchTestHost;
using static Api.Tests.PresupuestoTextosSucursalTests;

namespace Api.Tests;

/// <summary>
/// Textos del presupuesto por sucursal: alta/edición por administrador, normalización, límites,
/// permisos, aislamiento entre sucursales y migración.
/// </summary>
public sealed class SucursalTextosPresupuestoIntegrationTests
{
    private static readonly Guid Sf = SeedData.SanFranciscoSucursalId;
    private static readonly Guid Ba = SeedData.BuenosAiresSucursalId;

    [Fact]
    public async Task Administrador_GuardaYLeeLosTextos_NormalizaYNoPisaLosDemasDatos()
    {
        await WithDatabase("SportlinkTextosPresupuesto", async factory =>
        {
            await SeedUsuario(factory);
            using var admin = await LoginAdmin(factory, Ba);
            // Datos previos de la sucursal que no deben perderse.
            var fiscal = new { razonSocial = "Empresa BA S.A.", domicilioFiscal = "Av. Siempre Viva 123", localidad = "CABA", telefono = "11 5555-5555", email = "ba@example.com" };
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/sucursales/{Ba}", await Body(admin, Ba, fiscal))).StatusCode);

            var guardar = await admin.PutAsJsonAsync($"/api/sucursales/{Ba}", await Body(admin, Ba, fiscal, new Dictionary<string, object?>
            {
                ["presupuestoTextoFinanciacion"] = "  " + FinanciacionBa + "  ",
                ["presupuestoTextoEntrega"] = "Entrega\r\na  coordinar.",
                ["presupuestoTextoGarantia"] = GarantiaBa,
                ["presupuestoTextoValidez"] = "   "
            }));
            Assert.Equal(HttpStatusCode.OK, guardar.StatusCode);
            var respuesta = await guardar.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(EntregaBa, respuesta.GetProperty("presupuestoTextoEntrega").GetString());

            var ba = await Sucursal(admin, Ba);
            Assert.Equal(FinanciacionBa, ba.GetProperty("presupuestoTextoFinanciacion").GetString());
            Assert.Equal(EntregaBa, ba.GetProperty("presupuestoTextoEntrega").GetString());
            Assert.Equal(GarantiaBa, ba.GetProperty("presupuestoTextoGarantia").GetString());
            Assert.Equal(JsonValueKind.Null, ba.GetProperty("presupuestoTextoValidez").ValueKind);
            Assert.Equal("Empresa BA S.A.", ba.GetProperty("razonSocial").GetString());
            Assert.Equal("Av. Siempre Viva 123", ba.GetProperty("domicilioFiscal").GetString());
            Assert.Equal("ba@example.com", ba.GetProperty("email").GetString());

            // Un cliente que no envía los textos (contrato anterior) no los borra.
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/sucursales/{Ba}", await Body(admin, Ba, fiscal))).StatusCode);
            Assert.Equal(EntregaBa, (await Sucursal(admin, Ba)).GetProperty("presupuestoTextoEntrega").GetString());

            // Vacío o en blanco vuelve al texto estándar (null).
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/sucursales/{Ba}", await Body(admin, Ba, fiscal,
                new Dictionary<string, object?> { ["presupuestoTextoGarantia"] = "", ["presupuestoTextoEntrega"] = " \n " }))).StatusCode);
            ba = await Sucursal(admin, Ba);
            Assert.Equal(JsonValueKind.Null, ba.GetProperty("presupuestoTextoGarantia").ValueKind);
            Assert.Equal(JsonValueKind.Null, ba.GetProperty("presupuestoTextoEntrega").ValueKind);
            Assert.Equal(FinanciacionBa, ba.GetProperty("presupuestoTextoFinanciacion").GetString());

            // San Francisco no cambia.
            var sf = await Sucursal(admin, Sf);
            foreach (var campo in Campos) Assert.Equal(JsonValueKind.Null, sf.GetProperty(campo).ValueKind);
        });
    }

    [Theory]
    [InlineData("presupuestoTextoFinanciacion", 400, "El texto de financiación admite hasta 400 caracteres.")]
    [InlineData("presupuestoTextoEntrega", 200, "El texto de entrega admite hasta 200 caracteres.")]
    [InlineData("presupuestoTextoGarantia", 200, "El texto de garantía admite hasta 200 caracteres.")]
    [InlineData("presupuestoTextoValidez", 100, "El texto de validez admite hasta 100 caracteres.")]
    public async Task TextoMasLargoQueElMaximo_Devuelve400ConMensajeClaro(string campo, int max, string mensaje)
    {
        await WithDatabase("SportlinkTextosPresupuestoMax", async factory =>
        {
            await SeedUsuario(factory);
            using var admin = await LoginAdmin(factory, Ba);
            // Exactamente el máximo: se acepta (los saltos de línea al final no suman).
            var alMaximo = await admin.PutAsJsonAsync($"/api/sucursales/{Ba}", await Body(admin, Ba, null,
                new Dictionary<string, object?> { [campo] = new string('a', max) + "\r\n" }));
            Assert.Equal(HttpStatusCode.OK, alMaximo.StatusCode);

            var largo = await admin.PutAsJsonAsync($"/api/sucursales/{Ba}", await Body(admin, Ba, null,
                new Dictionary<string, object?> { [campo] = new string('a', max + 1) }));
            Assert.Equal(HttpStatusCode.BadRequest, largo.StatusCode);
            var errores = (await largo.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
            Assert.Equal(mensaje, errores.GetProperty(campo)[0].GetString());
            Assert.Equal(max, (await Sucursal(admin, Ba)).GetProperty(campo).GetString()!.Length);
        });
    }

    [Fact]
    public async Task UsuarioNoAdministrador_NoPuedeModificarLosTextos()
    {
        await WithDatabase("SportlinkTextosPresupuestoPermisos", async factory =>
        {
            await SeedUsuario(factory);
            using var admin = await LoginAdmin(factory, Ba);
            var body = await Body(admin, Ba, null, new Dictionary<string, object?> { ["presupuestoTextoEntrega"] = EntregaBa });
            using var usuario = await LoginUser(factory, "vendedor", "Test123!");
            Assert.Equal(HttpStatusCode.Forbidden, (await usuario.PutAsJsonAsync($"/api/sucursales/{Ba}", body)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await usuario.GetAsync("/api/sucursales")).StatusCode);
            Assert.Equal(JsonValueKind.Null, (await Sucursal(admin, Ba)).GetProperty("presupuestoTextoEntrega").ValueKind);
        });
    }

    [Fact]
    public async Task Aislamiento_CadaSucursalGeneraSusTextos()
    {
        await WithDatabase("SportlinkTextosPresupuestoAislamiento", async factory =>
        {
            await SeedUsuario(factory);
            using var adminBa = await LoginAdmin(factory, Ba);
            Assert.Equal(HttpStatusCode.OK, (await adminBa.PutAsJsonAsync($"/api/sucursales/{Ba}", await Body(adminBa, Ba, null, new Dictionary<string, object?>
            {
                ["presupuestoTextoFinanciacion"] = FinanciacionBa, ["presupuestoTextoEntrega"] = EntregaBa, ["presupuestoTextoGarantia"] = GarantiaBa
            }))).StatusCode);

            var (presupuestoSf, presupuestoBa) = await SeedPresupuestos(factory);
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var branding = scope.ServiceProvider.GetRequiredService<SucursalBrandingService>();
                var sf = (await branding.GetAsync(Sf, CancellationToken.None))!;
                var ba = (await branding.GetAsync(Ba, CancellationToken.None))!;
                Assert.Equal(PresupuestoPdf.DefaultFinanciacionText, PresupuestoPdf.FinanciacionText(sf));
                Assert.Equal(PresupuestoPdf.DefaultEntregaText, PresupuestoPdf.EntregaText(sf));
                Assert.Equal(PresupuestoPdf.DefaultGarantiaText, PresupuestoPdf.GarantiaText(sf));
                Assert.Equal(FinanciacionBa, PresupuestoPdf.FinanciacionText(ba));
                Assert.Equal(EntregaBa, PresupuestoPdf.EntregaText(ba));
                Assert.Equal(GarantiaBa, PresupuestoPdf.GarantiaText(ba));
                Assert.Equal(PresupuestoPdf.DefaultValidezText, PresupuestoPdf.ValidezText(ba));
            }

            // Cada presupuesto se descarga desde su sucursal.
            using var adminSf = await LoginAdmin(factory, Sf);
            var pdfSf = await adminSf.GetAsync($"/api/presupuestos/{presupuestoSf}/pdf");
            var pdfBa = await adminBa.GetAsync($"/api/presupuestos/{presupuestoBa}/pdf");
            Assert.Equal(HttpStatusCode.OK, pdfSf.StatusCode);
            Assert.Equal(HttpStatusCode.OK, pdfBa.StatusCode);
            Assert.Equal("application/pdf", pdfBa.Content.Headers.ContentType!.MediaType);

            // Cambiar San Francisco no toca Buenos Aires.
            Assert.Equal(HttpStatusCode.OK, (await adminSf.PutAsJsonAsync($"/api/sucursales/{Sf}", await Body(adminSf, Sf, null,
                new Dictionary<string, object?> { ["presupuestoTextoGarantia"] = "Garantía SF." }))).StatusCode);
            Assert.Equal(GarantiaBa, (await Sucursal(adminBa, Ba)).GetProperty("presupuestoTextoGarantia").GetString());
        });
    }

    [Fact]
    public async Task Migracion_AgregaColumnasNulasSobreDatosExistentes_YSeRevierte()
    {
        const string anterior = "20261204135751_AddGrupoPagoCaja";
        var master = SqlIntegrationEnvironment.ConnectionOrSkip(); if (master is null) return;
        var name = $"SportlinkTextosMigracion_{Guid.NewGuid():N}";
        var connection = new NpgsqlConnectionStringBuilder(master) { Database = name }.ConnectionString;
        await CreateDatabase(master, name);
        try
        {
            await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(anterior);
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO "Depositos" ("Id","Nombre","Activo","CreatedAt") VALUES
                  ('a0000000-0000-0000-0000-00000000000a','Depósito A',TRUE,now()), ('a0000000-0000-0000-0000-00000000000b','Depósito B',TRUE,now());
                INSERT INTO "Sucursales" ("Id","Nombre","DepositoPropioId","Activo","RazonSocial","CreatedAt") VALUES
                  ('b0000000-0000-0000-0000-00000000000a','Sucursal A','a0000000-0000-0000-0000-00000000000a',TRUE,'Razón A',now()),
                  ('b0000000-0000-0000-0000-00000000000b','Sucursal B','a0000000-0000-0000-0000-00000000000b',TRUE,'Razón B',now());
                """);

            await migrator.MigrateAsync();
            Assert.Equal(["Razón A|0", "Razón B|0"], await Rows(connection, """
                SELECT "RazonSocial" || '|' || num_nonnulls("PresupuestoTextoFinanciacion","PresupuestoTextoEntrega","PresupuestoTextoGarantia","PresupuestoTextoValidez")
                FROM "Sucursales" ORDER BY "Nombre"
                """));
            Assert.Equal(["PresupuestoTextoEntrega|YES", "PresupuestoTextoFinanciacion|YES", "PresupuestoTextoGarantia|YES", "PresupuestoTextoValidez|YES"],
                await Rows(connection, """
                    SELECT column_name || '|' || is_nullable FROM information_schema.columns
                    WHERE table_name = 'Sucursales' AND column_name LIKE 'PresupuestoTexto%' ORDER BY column_name
                    """));

            await migrator.MigrateAsync(anterior);
            Assert.Equal(["0"], await Rows(connection, """
                SELECT count(*)::text FROM information_schema.columns WHERE table_name = 'Sucursales' AND column_name LIKE 'PresupuestoTexto%'
                """));
            Assert.Equal(["2"], await Rows(connection, "SELECT count(*)::text FROM \"Sucursales\""));
            await migrator.MigrateAsync();
            Assert.Equal(["4"], await Rows(connection, """
                SELECT count(*)::text FROM information_schema.columns WHERE table_name = 'Sucursales' AND column_name LIKE 'PresupuestoTexto%' AND is_nullable = 'YES'
                """));
        }
        finally { NpgsqlConnection.ClearAllPools(); await DropDatabase(master, name); }
    }

    // ── Infraestructura ─────────────────────────────────────────────────────────
    private static readonly string[] Campos = ["presupuestoTextoFinanciacion", "presupuestoTextoEntrega", "presupuestoTextoGarantia", "presupuestoTextoValidez"];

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

    private static async Task SeedUsuario(BranchApiFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<Usuario>>();
        (await db.Usuarios.SingleAsync(x => x.NombreUsuario == "admin")).DebeCambiarPassword = false;
        var usuario = new Usuario
        {
            Nombre = "Vendedor", NombreUsuario = "vendedor", Rol = "Usuario", Activo = true, DebeCambiarPassword = false,
            SucursalId = Ba, PermisosJson = JsonSerializer.Serialize(PermisosMatriz.Todos())
        };
        usuario.PasswordHash = hasher.HashPassword(usuario, "Test123!");
        db.Usuarios.Add(usuario);
        await db.SaveChangesAsync();
    }

    private static async Task<JsonElement> Sucursal(HttpClient admin, Guid id) =>
        (await admin.GetFromJsonAsync<JsonElement>("/api/sucursales")).EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == id);

    /// <summary>Cuerpo del PUT con los datos actuales de la sucursal, más los campos indicados.</summary>
    private static async Task<Dictionary<string, object?>> Body(HttpClient admin, Guid id, object? fiscal, Dictionary<string, object?>? extra = null)
    {
        var s = await Sucursal(admin, id);
        string? Str(string p) => s.GetProperty(p).ValueKind == JsonValueKind.Null ? null : s.GetProperty(p).GetString();
        var body = new Dictionary<string, object?>
        {
            ["nombre"] = Str("nombre"), ["depositoPropioId"] = s.GetProperty("depositoPropioId").GetGuid(),
            ["puntoVentaAfip"] = s.GetProperty("puntoVentaAfip").ValueKind == JsonValueKind.Null ? null : s.GetProperty("puntoVentaAfip").GetInt32(),
            ["activo"] = s.GetProperty("activo").GetBoolean(), ["usaImportaciones"] = s.GetProperty("usaImportaciones").GetBoolean(),
            ["razonSocial"] = Str("razonSocial"), ["cuit"] = Str("cuit"), ["condicionIva"] = Str("condicionIva"),
            ["domicilioFiscal"] = Str("domicilioFiscal"), ["localidad"] = Str("localidad"), ["telefono"] = Str("telefono"),
            ["email"] = Str("email"), ["ingresosBrutos"] = Str("ingresosBrutos")
        };
        if (fiscal is not null)
            foreach (var p in fiscal.GetType().GetProperties()) body[p.Name] = p.GetValue(fiscal);
        if (extra is not null) foreach (var (k, v) in extra) body[k] = v;
        return body;
    }

    private static async Task<(Guid Sf, Guid Ba)> SeedPresupuestos(BranchApiFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Presupuesto Nuevo(Sucursal s, Cliente c) => new()
        {
            Numero = 1, SucursalId = s.Id, DepositoId = s.DepositoPropioId, ClienteId = c.Id,
            Fecha = DateOnly.FromDateTime(DateTime.Today), ValidezHasta = DateOnly.FromDateTime(DateTime.Today.AddDays(1)),
            Lineas = [new PresupuestoLinea { Producto = "Césped", CantidadM2 = 10, PrecioContadoM2 = 20, PrecioFinanciadoM2 = 22, TotalContado = 200, TotalFinanciado = 220 }]
        };
        var sf = await db.Sucursales.SingleAsync(x => x.Id == Sf); var ba = await db.Sucursales.SingleAsync(x => x.Id == Ba);
        var clienteSf = NewClient(Sf, "SF"); var clienteBa = NewClient(Ba, "BA");
        var productoSf = NewProduct(sf.DepositoPropioId, "SF"); var productoBa = NewProduct(ba.DepositoPropioId, "BA");
        db.AddRange(clienteSf, clienteBa, productoSf, productoBa); await db.SaveChangesAsync();
        var pSf = Nuevo(sf, clienteSf); pSf.Lineas[0].TipoCespedId = productoSf.Id;
        var pBa = Nuevo(ba, clienteBa); pBa.Lineas[0].TipoCespedId = productoBa.Id;
        db.AddRange(pSf, pBa); await db.SaveChangesAsync();
        return (pSf.Id, pBa.Id);
    }

    private static async Task<List<string>> Rows(string connection, string sql)
    {
        await using var conn = new NpgsqlConnection(connection); await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn); await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
        return rows;
    }
}
