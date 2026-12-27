using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aethera.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkloadImportSource : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "imported_from",
                table: "workloads",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "imported_id",
                table: "workloads",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_workloads_imported_id",
                table: "workloads",
                column: "imported_id",
                filter: "imported_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_workloads_imported_id",
                table: "workloads");

            migrationBuilder.DropColumn(
                name: "imported_from",
                table: "workloads");

            migrationBuilder.DropColumn(
                name: "imported_id",
                table: "workloads");
        }
    }
}
