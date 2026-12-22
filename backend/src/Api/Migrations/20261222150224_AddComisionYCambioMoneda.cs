using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Api.Migrations
{
    /// <inheritdoc />
    public partial class AddComisionYCambioMoneda : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "Comision",
                table: "Partidas",
                type: "numeric(18,2)",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "GrupoCambioId",
                table: "Partidas",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ImporteVenta",
                table: "Partidas",
                type: "numeric(18,2)",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Partidas_GrupoCambioId",
                table: "Partidas",
                column: "GrupoCambioId",
                filter: "\"GrupoCambioId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Partidas_GrupoCambioId",
                table: "Partidas");

            migrationBuilder.DropColumn(
                name: "Comision",
                table: "Partidas");

            migrationBuilder.DropColumn(
                name: "GrupoCambioId",
                table: "Partidas");

            migrationBuilder.DropColumn(
                name: "ImporteVenta",
                table: "Partidas");
        }
    }
}
