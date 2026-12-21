using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Api.Migrations
{
    /// <inheritdoc />
    public partial class AddContabilidad : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "UsaContabilidad",
                table: "Sucursales",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "Partidas",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SucursalId = table.Column<Guid>(type: "uuid", nullable: false),
                    Rubro = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    Tipo = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    Fecha = table.Column<DateOnly>(type: "date", nullable: false),
                    Concepto = table.Column<string>(type: "citext", maxLength: 200, nullable: false),
                    Detalle = table.Column<string>(type: "citext", maxLength: 500, nullable: true),
                    Nota = table.Column<string>(type: "citext", maxLength: 1000, nullable: true),
                    Moneda = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    Importe = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    Cotizacion = table.Column<decimal>(type: "numeric(18,4)", nullable: true),
                    ImporteUsd = table.Column<decimal>(type: "numeric(18,2)", nullable: true),
                    Estado = table.Column<string>(type: "character varying(15)", maxLength: 15, nullable: false),
                    MovimientoCajaId = table.Column<Guid>(type: "uuid", nullable: true),
                    FechaReal = table.Column<DateOnly>(type: "date", nullable: true),
                    VentaId = table.Column<Guid>(type: "uuid", nullable: true),
                    CuotaId = table.Column<Guid>(type: "uuid", nullable: true),
                    ImportacionId = table.Column<Guid>(type: "uuid", nullable: true),
                    ClienteId = table.Column<Guid>(type: "uuid", nullable: true),
                    ExternalKey = table.Column<string>(type: "citext", maxLength: 200, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Partidas", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Partidas_Clientes_ClienteId",
                        column: x => x.ClienteId,
                        principalTable: "Clientes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_Partidas_Cuotas_CuotaId",
                        column: x => x.CuotaId,
                        principalTable: "Cuotas",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_Partidas_Importaciones_ImportacionId",
                        column: x => x.ImportacionId,
                        principalTable: "Importaciones",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_Partidas_MovimientosCaja_MovimientoCajaId",
                        column: x => x.MovimientoCajaId,
                        principalTable: "MovimientosCaja",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_Partidas_Sucursales_SucursalId",
                        column: x => x.SucursalId,
                        principalTable: "Sucursales",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Partidas_Ventas_VentaId",
                        column: x => x.VentaId,
                        principalTable: "Ventas",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "SucursalesContabilidadConfig",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SucursalId = table.Column<Guid>(type: "uuid", nullable: false),
                    MinimoCajaArs = table.Column<decimal>(type: "numeric(18,2)", nullable: true),
                    MinimoCajaUsd = table.Column<decimal>(type: "numeric(18,2)", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SucursalesContabilidadConfig", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SucursalesContabilidadConfig_Sucursales_SucursalId",
                        column: x => x.SucursalId,
                        principalTable: "Sucursales",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Partidas_ClienteId",
                table: "Partidas",
                column: "ClienteId");

            migrationBuilder.CreateIndex(
                name: "IX_Partidas_CuotaId",
                table: "Partidas",
                column: "CuotaId");

            migrationBuilder.CreateIndex(
                name: "IX_Partidas_ImportacionId",
                table: "Partidas",
                column: "ImportacionId");

            migrationBuilder.CreateIndex(
                name: "IX_Partidas_MovimientoCajaId",
                table: "Partidas",
                column: "MovimientoCajaId",
                unique: true,
                filter: "\"MovimientoCajaId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Partidas_SucursalId_Estado",
                table: "Partidas",
                columns: new[] { "SucursalId", "Estado" });

            migrationBuilder.CreateIndex(
                name: "IX_Partidas_SucursalId_ExternalKey",
                table: "Partidas",
                columns: new[] { "SucursalId", "ExternalKey" },
                unique: true,
                filter: "\"ExternalKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Partidas_SucursalId_Fecha",
                table: "Partidas",
                columns: new[] { "SucursalId", "Fecha" });

            migrationBuilder.CreateIndex(
                name: "IX_Partidas_SucursalId_Rubro",
                table: "Partidas",
                columns: new[] { "SucursalId", "Rubro" });

            migrationBuilder.CreateIndex(
                name: "IX_Partidas_VentaId",
                table: "Partidas",
                column: "VentaId");

            migrationBuilder.CreateIndex(
                name: "IX_SucursalesContabilidadConfig_SucursalId",
                table: "SucursalesContabilidadConfig",
                column: "SucursalId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Partidas");

            migrationBuilder.DropTable(
                name: "SucursalesContabilidadConfig");

            migrationBuilder.DropColumn(
                name: "UsaContabilidad",
                table: "Sucursales");
        }
    }
}
