using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Api.Migrations
{
    /// <inheritdoc />
    public partial class AddSucursalTextosPresupuesto : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PresupuestoTextoEntrega",
                table: "Sucursales",
                type: "citext",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PresupuestoTextoFinanciacion",
                table: "Sucursales",
                type: "citext",
                maxLength: 400,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PresupuestoTextoGarantia",
                table: "Sucursales",
                type: "citext",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PresupuestoTextoValidez",
                table: "Sucursales",
                type: "citext",
                maxLength: 100,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PresupuestoTextoEntrega",
                table: "Sucursales");

            migrationBuilder.DropColumn(
                name: "PresupuestoTextoFinanciacion",
                table: "Sucursales");

            migrationBuilder.DropColumn(
                name: "PresupuestoTextoGarantia",
                table: "Sucursales");

            migrationBuilder.DropColumn(
                name: "PresupuestoTextoValidez",
                table: "Sucursales");
        }
    }
}
