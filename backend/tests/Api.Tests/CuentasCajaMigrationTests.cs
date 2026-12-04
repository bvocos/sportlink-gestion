using Api.Shared.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using static Api.Tests.BranchTestHost;

namespace Api.Tests;

/// <summary>La migración de cajas crea las predeterminadas, asigna el historial por moneda y se puede revertir.</summary>
public sealed class CuentasCajaMigrationTests
{
    private const string Anterior = "20261203132258_AddDepositoControlaStock";

    [Fact]
    public async Task Migracion_CreaCajasPredeterminadasYAsignaElHistorial_YSeRevierte()
    {
        var master = SqlIntegrationEnvironment.ConnectionOrSkip(); if (master is null) return;
        var name = $"SportlinkCajasMigracion_{Guid.NewGuid():N}";
        var connection = new NpgsqlConnectionStringBuilder(master) { Database = name }.ConnectionString;
        await CreateDatabase(master, name);
        try
        {
            await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(Anterior);
            await db.Database.ExecuteSqlRawAsync(Datos);

            await migrator.MigrateAsync();

            var cajas = await Rows(connection, """
                SELECT s."Nombre" || '|' || c."Nombre" || '|' || c."Moneda" || '|' || c."Tipo" || '|' || c."EsPredeterminada" || '|' || c."Activa"
                FROM "CuentasCaja" c JOIN "Sucursales" s ON s."Id" = c."SucursalId" ORDER BY s."Nombre", c."Orden"
                """);
            Assert.Equal([
                "Sucursal A|Efectivo dólares|USD|Efectivo|true|true", "Sucursal A|Efectivo pesos|ARS|Efectivo|true|true",
                "Sucursal B|Efectivo dólares|USD|Efectivo|true|true", "Sucursal B|Efectivo pesos|ARS|Efectivo|true|true"], cajas);
            var movimientos = await Rows(connection, """
                SELECT m."Concepto" || '|' || c."Nombre" || '|' || (c."SucursalId" = m."SucursalId")
                FROM "MovimientosCaja" m JOIN "CuentasCaja" c ON c."Id" = m."CuentaCajaId" ORDER BY m."Concepto"
                """);
            Assert.Equal(["A ARS|Efectivo pesos|true", "A USD|Efectivo dólares|true", "B ARS|Efectivo pesos|true", "B USD|Efectivo dólares|true"], movimientos);
            Assert.Equal(["false", "false"], await Rows(connection, "SELECT \"UsaCuentasCaja\"::text FROM \"Sucursales\""));
            Assert.Equal(["Efectivo pesos", "sin caja"], await Rows(connection, """
                SELECT coalesce(c."Nombre", 'sin caja') FROM "Ventas" v LEFT JOIN "CuentasCaja" c ON c."Id" = v."CuentaCajaEntregaId" ORDER BY v."MontoEntrega" DESC
                """));
            Assert.Equal(["Efectivo dólares"], await Rows(connection, """
                SELECT c."Nombre" FROM "CobrosVenta" cv JOIN "CuentasCaja" c ON c."Id" = cv."CuentaCajaId"
                """));
            Assert.Equal(["NO"], await Rows(connection, """
                SELECT is_nullable FROM information_schema.columns WHERE table_name = 'MovimientosCaja' AND column_name = 'CuentaCajaId'
                """));

            // Revertir: vuelve al esquema anterior sin perder movimientos.
            await migrator.MigrateAsync(Anterior);
            Assert.Equal(["true"], await Rows(connection, "SELECT (to_regclass('\"CuentasCaja\"') IS NULL)::text"));
            Assert.Equal(["4"], await Rows(connection, "SELECT count(*)::text FROM \"MovimientosCaja\""));
            await migrator.MigrateAsync();
            Assert.Equal(["4"], await Rows(connection, "SELECT count(*)::text FROM \"CuentasCaja\""));
        }
        finally { NpgsqlConnection.ClearAllPools(); await DropDatabase(master, name); }
    }

    private static async Task<List<string>> Rows(string connection, string sql)
    {
        await using var conn = new NpgsqlConnection(connection); await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn); await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
        return rows;
    }

    private const string Datos = """
        INSERT INTO "Depositos" ("Id","Nombre","Activo","CreatedAt") VALUES
          ('a0000000-0000-0000-0000-00000000000a','Depósito A',TRUE,now()), ('a0000000-0000-0000-0000-00000000000b','Depósito B',TRUE,now());
        INSERT INTO "Sucursales" ("Id","Nombre","DepositoPropioId","Activo","CreatedAt") VALUES
          ('b0000000-0000-0000-0000-00000000000a','Sucursal A','a0000000-0000-0000-0000-00000000000a',TRUE,now()),
          ('b0000000-0000-0000-0000-00000000000b','Sucursal B','a0000000-0000-0000-0000-00000000000b',TRUE,now());
        UPDATE "Depositos" SET "SucursalId" = 'b0000000-0000-0000-0000-00000000000a' WHERE "Id" = 'a0000000-0000-0000-0000-00000000000a';
        INSERT INTO "MovimientosCaja" ("Id","SucursalId","Tipo","Fecha","Monto","MonedaCobro","ImporteMonedaCobro","CotizacionAplicada","Concepto","Usuario","CreatedAt") VALUES
          (gen_random_uuid(),'b0000000-0000-0000-0000-00000000000a','Ingreso',now(),10,'USD',10,NULL,'A USD','t',now()),
          (gen_random_uuid(),'b0000000-0000-0000-0000-00000000000a','Ingreso',now(),10,'ARS',10000,1000,'A ARS','t',now()),
          (gen_random_uuid(),'b0000000-0000-0000-0000-00000000000b','Ingreso',now(),5,'USD',5,NULL,'B USD','t',now()),
          (gen_random_uuid(),'b0000000-0000-0000-0000-00000000000b','Retiro',now(),1,'ARS',1000,1000,'B ARS','t',now());
        INSERT INTO "AlicuotasIva" ("Id","Nombre","Porcentaje","CreatedAt") VALUES ('c0000000-0000-0000-0000-000000000001','IVA 21%',21,now());
        INSERT INTO "Clientes" ("Id","SucursalId","Nombre","Apellido","Telefono","Localidad","Provincia","Tipo","FechaPrimerContacto","CreatedAt") VALUES
          ('d0000000-0000-0000-0000-000000000001','b0000000-0000-0000-0000-00000000000a','Ana','Pérez','1','X','Y','Particular',current_date,now());
        INSERT INTO "TiposCesped" ("Id","DepositoId","Nombre","PrecioVentaM2","PrecioContadoM2","PrecioFinanciadoM2","CostoM2","ColoresJson","ControlPorLotes","Activo","CreatedAt") VALUES
          ('e0000000-0000-0000-0000-000000000001','a0000000-0000-0000-0000-00000000000a','Césped',20,20,22,10,'[]',FALSE,TRUE,now());
        INSERT INTO "Ventas" ("Id","SucursalId","DepositoId","ClienteId","TipoCespedId","AlicuotaIvaId","FechaVenta","CantidadM2","PrecioUnitario","PrecioTotal",
          "MontoEntrega","MonedaEntrega","CotizacionEntrega","CostoCompraUnitario","CostoCompraTotal","CostoEnvio","OtrosCostos","Iva","GananciaBruta","GananciaNeta","Margen","FormaPago","Estado","CreatedAt") VALUES
          ('f0000000-0000-0000-0000-000000000001','b0000000-0000-0000-0000-00000000000a','a0000000-0000-0000-0000-00000000000a','d0000000-0000-0000-0000-000000000001',
           'e0000000-0000-0000-0000-000000000001','c0000000-0000-0000-0000-000000000001',current_date,10,20,200,50,'ARS',1000,10,100,0,0,0,0,0,0,'Contado','Confirmada',now()),
          ('f0000000-0000-0000-0000-000000000002','b0000000-0000-0000-0000-00000000000a','a0000000-0000-0000-0000-00000000000a','d0000000-0000-0000-0000-000000000001',
           'e0000000-0000-0000-0000-000000000001','c0000000-0000-0000-0000-000000000001',current_date,10,20,200,0,'USD',NULL,10,100,0,0,0,0,0,0,'Contado','Confirmada',now());
        INSERT INTO "CobrosVenta" ("Id","SucursalId","VentaId","FechaCobro","ImporteUsd","MonedaCobro","ImporteMonedaCobro","MedioPago","NumeroRecibo","Anulado","CreatedAt") VALUES
          (gen_random_uuid(),'b0000000-0000-0000-0000-00000000000a','f0000000-0000-0000-0000-000000000001',current_date,30,'USD',30,'Efectivo',1,FALSE,now());
        """;
}
