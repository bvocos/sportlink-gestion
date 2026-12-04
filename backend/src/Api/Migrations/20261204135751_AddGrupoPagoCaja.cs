using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Api.Migrations
{
    /// <inheritdoc />
    public partial class AddGrupoPagoCaja : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "GrupoPagoId",
                table: "MovimientosCaja",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_MovimientosCaja_GrupoPagoId",
                table: "MovimientosCaja",
                column: "GrupoPagoId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MovimientosCaja_GrupoPagoId",
                table: "MovimientosCaja");

            migrationBuilder.DropColumn(
                name: "GrupoPagoId",
                table: "MovimientosCaja");
        }
    }
}
