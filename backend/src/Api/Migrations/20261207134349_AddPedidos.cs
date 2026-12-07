using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Api.Migrations
{
    /// <inheritdoc />
    public partial class AddPedidos : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "UsaPedidos",
                table: "Sucursales",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "PedidoId",
                table: "MovimientosStock",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Pedidos",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SucursalId = table.Column<Guid>(type: "uuid", nullable: false),
                    Numero = table.Column<int>(type: "integer", nullable: false),
                    Fecha = table.Column<DateOnly>(type: "date", nullable: false),
                    Proveedor = table.Column<string>(type: "citext", maxLength: 150, nullable: false),
                    Observaciones = table.Column<string>(type: "citext", maxLength: 500, nullable: true),
                    Estado = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    DepositoRecepcionId = table.Column<Guid>(type: "uuid", nullable: true),
                    FechaEnvio = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    FechaRecepcion = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    MotivoCancelacion = table.Column<string>(type: "citext", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Pedidos", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Pedidos_Depositos_DepositoRecepcionId",
                        column: x => x.DepositoRecepcionId,
                        principalTable: "Depositos",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Pedidos_Sucursales_SucursalId",
                        column: x => x.SucursalId,
                        principalTable: "Sucursales",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PedidoLineas",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PedidoId = table.Column<Guid>(type: "uuid", nullable: false),
                    TipoCespedId = table.Column<Guid>(type: "uuid", nullable: false),
                    Color = table.Column<string>(type: "citext", maxLength: 100, nullable: true),
                    CantidadPedidaM2 = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    CantidadRecibidaM2 = table.Column<decimal>(type: "numeric(18,2)", nullable: true),
                    Nota = table.Column<string>(type: "citext", maxLength: 200, nullable: true),
                    Orden = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PedidoLineas", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PedidoLineas_Pedidos_PedidoId",
                        column: x => x.PedidoId,
                        principalTable: "Pedidos",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_PedidoLineas_TiposCesped_TipoCespedId",
                        column: x => x.TipoCespedId,
                        principalTable: "TiposCesped",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MovimientosStock_PedidoId",
                table: "MovimientosStock",
                column: "PedidoId");

            migrationBuilder.CreateIndex(
                name: "IX_PedidoLineas_PedidoId",
                table: "PedidoLineas",
                column: "PedidoId");

            migrationBuilder.CreateIndex(
                name: "IX_PedidoLineas_TipoCespedId",
                table: "PedidoLineas",
                column: "TipoCespedId");

            migrationBuilder.CreateIndex(
                name: "IX_Pedidos_DepositoRecepcionId",
                table: "Pedidos",
                column: "DepositoRecepcionId");

            migrationBuilder.CreateIndex(
                name: "IX_Pedidos_SucursalId_Estado",
                table: "Pedidos",
                columns: new[] { "SucursalId", "Estado" });

            migrationBuilder.CreateIndex(
                name: "IX_Pedidos_SucursalId_Numero",
                table: "Pedidos",
                columns: new[] { "SucursalId", "Numero" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_MovimientosStock_Pedidos_PedidoId",
                table: "MovimientosStock",
                column: "PedidoId",
                principalTable: "Pedidos",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_MovimientosStock_Pedidos_PedidoId",
                table: "MovimientosStock");

            migrationBuilder.DropTable(
                name: "PedidoLineas");

            migrationBuilder.DropTable(
                name: "Pedidos");

            migrationBuilder.DropIndex(
                name: "IX_MovimientosStock_PedidoId",
                table: "MovimientosStock");

            migrationBuilder.DropColumn(
                name: "UsaPedidos",
                table: "Sucursales");

            migrationBuilder.DropColumn(
                name: "PedidoId",
                table: "MovimientosStock");
        }
    }
}
