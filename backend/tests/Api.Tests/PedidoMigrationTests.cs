using Api.Shared.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using static Api.Tests.BranchTestHost;

namespace Api.Tests;

/// <summary>La migración de pedidos es aditiva: no cambia datos existentes y se puede revertir.</summary>
public sealed class PedidoMigrationTests
{
    private const string Anterior = "20261207121329_AddSucursalTextosPresupuesto";

    [Fact]
    public async Task Migracion_AgregaPedidosSinTocarDatos_YSeRevierte()
    {
        var master = SqlIntegrationEnvironment.ConnectionOrSkip(); if (master is null) return;
        var name = $"SportlinkPedidosMigracion_{Guid.NewGuid():N}";
        var connection = new NpgsqlConnectionStringBuilder(master) { Database = name }.ConnectionString;
        await CreateDatabase(master, name);
        try
        {
            await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(Anterior);
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO "Depositos" ("Id","Nombre","Activo","CreatedAt") VALUES ('a0000000-0000-0000-0000-00000000000a','Depósito A',TRUE,now());
                INSERT INTO "Sucursales" ("Id","Nombre","DepositoPropioId","Activo","UsaImportaciones","CreatedAt") VALUES
                  ('b0000000-0000-0000-0000-00000000000a','Sucursal A','a0000000-0000-0000-0000-00000000000a',TRUE,FALSE,now());
                INSERT INTO "TiposCesped" ("Id","DepositoId","Nombre","PrecioVentaM2","PrecioContadoM2","PrecioFinanciadoM2","CostoM2","ColoresJson","ControlPorLotes","Activo","CreatedAt") VALUES
                  ('e0000000-0000-0000-0000-000000000001','a0000000-0000-0000-0000-00000000000a','Césped',20,20,22,10,'[]',FALSE,TRUE,now());
                INSERT INTO "MovimientosStock" ("Id","DepositoId","TipoCespedId","Tipo","CantidadM2","Fecha","Usuario","CreatedAt") VALUES
                  (gen_random_uuid(),'a0000000-0000-0000-0000-00000000000a','e0000000-0000-0000-0000-000000000001','Ingreso',40,now(),'t',now());
                """);

            await migrator.MigrateAsync();
            Assert.Equal(["false|false"], await Rows(connection, "SELECT \"UsaPedidos\"::text || '|' || \"UsaImportaciones\"::text FROM \"Sucursales\""));
            Assert.Equal(["40.00|null"], await Rows(connection, "SELECT \"CantidadM2\"::text || '|' || coalesce(\"PedidoId\"::text, 'null') FROM \"MovimientosStock\""));
            Assert.Equal(["0"], await Rows(connection, "SELECT count(*)::text FROM \"Pedidos\""));

            await migrator.MigrateAsync(Anterior);
            Assert.Equal(["true"], await Rows(connection, "SELECT (to_regclass('\"Pedidos\"') IS NULL)::text"));
            Assert.Equal(["0"], await Rows(connection, "SELECT count(*)::text FROM information_schema.columns WHERE table_name IN ('Sucursales','MovimientosStock') AND column_name IN ('UsaPedidos','PedidoId')"));
            Assert.Equal(["1"], await Rows(connection, "SELECT count(*)::text FROM \"MovimientosStock\""));
            await migrator.MigrateAsync();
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
}
