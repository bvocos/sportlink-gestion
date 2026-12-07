using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Api.Migrations
{
    /// <inheritdoc />
    public partial class AddSeguimientoPresupuestos : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateOnly>(
                name: "SeguimientoPresupuestosDesde",
                table: "Sucursales",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "UsaSeguimientoPresupuestos",
                table: "Sucursales",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "EstadosSeguimiento",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SucursalId = table.Column<Guid>(type: "uuid", nullable: false),
                    Nombre = table.Column<string>(type: "citext", maxLength: 60, nullable: false),
                    Tipo = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Orden = table.Column<int>(type: "integer", nullable: false),
                    Activo = table.Column<bool>(type: "boolean", nullable: false),
                    EsDelSistema = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EstadosSeguimiento", x => x.Id);
                    table.ForeignKey(
                        name: "FK_EstadosSeguimiento_Sucursales_SucursalId",
                        column: x => x.SucursalId,
                        principalTable: "Sucursales",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PresupuestoContactos",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PresupuestoId = table.Column<Guid>(type: "uuid", nullable: false),
                    EstadoSeguimientoId = table.Column<Guid>(type: "uuid", nullable: false),
                    Fecha = table.Column<DateOnly>(type: "date", nullable: false),
                    FechaHora = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Usuario = table.Column<string>(type: "citext", maxLength: 150, nullable: false),
                    Nota = table.Column<string>(type: "citext", maxLength: 500, nullable: true),
                    ProximoContacto = table.Column<DateOnly>(type: "date", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PresupuestoContactos", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PresupuestoContactos_EstadosSeguimiento_EstadoSeguimientoId",
                        column: x => x.EstadoSeguimientoId,
                        principalTable: "EstadosSeguimiento",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PresupuestoContactos_Presupuestos_PresupuestoId",
                        column: x => x.PresupuestoId,
                        principalTable: "Presupuestos",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_EstadosSeguimiento_SucursalId_Nombre",
                table: "EstadosSeguimiento",
                columns: new[] { "SucursalId", "Nombre" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PresupuestoContactos_EstadoSeguimientoId",
                table: "PresupuestoContactos",
                column: "EstadoSeguimientoId");

            migrationBuilder.CreateIndex(
                name: "IX_PresupuestoContactos_PresupuestoId_FechaHora",
                table: "PresupuestoContactos",
                columns: new[] { "PresupuestoId", "FechaHora" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PresupuestoContactos");

            migrationBuilder.DropTable(
                name: "EstadosSeguimiento");

            migrationBuilder.DropColumn(
                name: "SeguimientoPresupuestosDesde",
                table: "Sucursales");

            migrationBuilder.DropColumn(
                name: "UsaSeguimientoPresupuestos",
                table: "Sucursales");
        }
    }
}
