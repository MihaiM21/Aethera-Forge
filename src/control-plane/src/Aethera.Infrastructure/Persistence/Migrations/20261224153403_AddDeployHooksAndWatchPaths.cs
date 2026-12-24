using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aethera.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDeployHooksAndWatchPaths : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "hook_service",
                table: "workloads",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "post_deploy_command",
                table: "workloads",
                type: "character varying(4000)",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "pre_deploy_command",
                table: "workloads",
                type: "character varying(4000)",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "watch_paths",
                table: "workloads",
                type: "character varying(11000)",
                maxLength: 11000,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "hook_service",
                table: "workloads");

            migrationBuilder.DropColumn(
                name: "post_deploy_command",
                table: "workloads");

            migrationBuilder.DropColumn(
                name: "pre_deploy_command",
                table: "workloads");

            migrationBuilder.DropColumn(
                name: "watch_paths",
                table: "workloads");
        }
    }
}
