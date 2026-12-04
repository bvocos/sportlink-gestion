using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Api.Migrations
{
    /// <inheritdoc />
    public partial class AddCuentasCaja : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "CuentaCajaEntregaId",
                table: "Ventas",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "UsaCuentasCaja",
                table: "Sucursales",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // Primero nula: se completa con las cajas predeterminadas y recién después se vuelve obligatoria.
            migrationBuilder.AddColumn<Guid>(
                name: "CuentaCajaId",
                table: "MovimientosCaja",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TransferenciaCajaId",
                table: "MovimientosCaja",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CuentaCajaId",
                table: "CobrosVenta",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CuentasCaja",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SucursalId = table.Column<Guid>(type: "uuid", nullable: false),
                    Nombre = table.Column<string>(type: "citext", maxLength: 80, nullable: false),
                    Moneda = table.Column<string>(type: "text", nullable: false),
                    Tipo = table.Column<string>(type: "text", nullable: false),
                    Activa = table.Column<bool>(type: "boolean", nullable: false),
                    EsPredeterminada = table.Column<bool>(type: "boolean", nullable: false),
                    Orden = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CuentasCaja", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CuentasCaja_Sucursales_SucursalId",
                        column: x => x.SucursalId,
                        principalTable: "Sucursales",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            // Datos: dos cajas predeterminadas por sucursal (todas, sin mirar el nombre) y el historial asignado por moneda.
            // Ninguna sucursal queda con UsaCuentasCaja activo: se marca desde Administración.
            migrationBuilder.Sql("""
                INSERT INTO "CuentasCaja" ("Id", "SucursalId", "Nombre", "Moneda", "Tipo", "Activa", "EsPredeterminada", "Orden", "CreatedAt")
                SELECT gen_random_uuid(), s."Id", v.nombre, v.moneda, 'Efectivo', TRUE, TRUE, v.orden, now()
                FROM "Sucursales" s
                CROSS JOIN (VALUES ('Efectivo dólares', 'USD', 0), ('Efectivo pesos', 'ARS', 1)) AS v(nombre, moneda, orden);
                """);
            migrationBuilder.Sql("""
                UPDATE "MovimientosCaja" m SET "CuentaCajaId" = c."Id"
                FROM "CuentasCaja" c
                WHERE c."SucursalId" = m."SucursalId" AND c."EsPredeterminada" AND c."Moneda" = m."MonedaCobro";
                """);
            migrationBuilder.Sql("""
                UPDATE "Ventas" v SET "CuentaCajaEntregaId" = c."Id"
                FROM "CuentasCaja" c
                WHERE v."MontoEntrega" > 0 AND c."SucursalId" = v."SucursalId" AND c."EsPredeterminada" AND c."Moneda" = v."MonedaEntrega";
                """);
            migrationBuilder.Sql("""
                UPDATE "CobrosVenta" cv SET "CuentaCajaId" = c."Id"
                FROM "CuentasCaja" c
                WHERE c."SucursalId" = cv."SucursalId" AND c."EsPredeterminada" AND c."Moneda" = cv."MonedaCobro";
                """);

            migrationBuilder.AlterColumn<Guid>(
                name: "CuentaCajaId",
                table: "MovimientosCaja",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Ventas_CuentaCajaEntregaId",
                table: "Ventas",
                column: "CuentaCajaEntregaId");

            migrationBuilder.CreateIndex(
                name: "IX_MovimientosCaja_CuentaCajaId",
                table: "MovimientosCaja",
                column: "CuentaCajaId");

            migrationBuilder.CreateIndex(
                name: "IX_MovimientosCaja_TransferenciaCajaId",
                table: "MovimientosCaja",
                column: "TransferenciaCajaId");

            migrationBuilder.CreateIndex(
                name: "IX_CobrosVenta_CuentaCajaId",
                table: "CobrosVenta",
                column: "CuentaCajaId");

            migrationBuilder.CreateIndex(
                name: "IX_CuentasCaja_Predeterminada",
                table: "CuentasCaja",
                columns: new[] { "SucursalId", "Moneda" },
                unique: true,
                filter: "\"EsPredeterminada\"");

            migrationBuilder.CreateIndex(
                name: "IX_CuentasCaja_SucursalId_Nombre",
                table: "CuentasCaja",
                columns: new[] { "SucursalId", "Nombre" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_CobrosVenta_CuentasCaja_CuentaCajaId",
                table: "CobrosVenta",
                column: "CuentaCajaId",
                principalTable: "CuentasCaja",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_MovimientosCaja_CuentasCaja_CuentaCajaId",
                table: "MovimientosCaja",
                column: "CuentaCajaId",
                principalTable: "CuentasCaja",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Ventas_CuentasCaja_CuentaCajaEntregaId",
                table: "Ventas",
                column: "CuentaCajaEntregaId",
                principalTable: "CuentasCaja",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_CobrosVenta_CuentasCaja_CuentaCajaId",
                table: "CobrosVenta");

            migrationBuilder.DropForeignKey(
                name: "FK_MovimientosCaja_CuentasCaja_CuentaCajaId",
                table: "MovimientosCaja");

            migrationBuilder.DropForeignKey(
                name: "FK_Ventas_CuentasCaja_CuentaCajaEntregaId",
                table: "Ventas");

            migrationBuilder.DropTable(
                name: "CuentasCaja");

            migrationBuilder.DropIndex(
                name: "IX_Ventas_CuentaCajaEntregaId",
                table: "Ventas");

            migrationBuilder.DropIndex(
                name: "IX_MovimientosCaja_CuentaCajaId",
                table: "MovimientosCaja");

            migrationBuilder.DropIndex(
                name: "IX_MovimientosCaja_TransferenciaCajaId",
                table: "MovimientosCaja");

            migrationBuilder.DropIndex(
                name: "IX_CobrosVenta_CuentaCajaId",
                table: "CobrosVenta");

            migrationBuilder.DropColumn(
                name: "CuentaCajaEntregaId",
                table: "Ventas");

            migrationBuilder.DropColumn(
                name: "UsaCuentasCaja",
                table: "Sucursales");

            migrationBuilder.DropColumn(
                name: "CuentaCajaId",
                table: "MovimientosCaja");

            migrationBuilder.DropColumn(
                name: "TransferenciaCajaId",
                table: "MovimientosCaja");

            migrationBuilder.DropColumn(
                name: "CuentaCajaId",
                table: "CobrosVenta");
        }
    }
}
