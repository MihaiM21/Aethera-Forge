using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aethera.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddServerProxyPorts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "proxy_http_port",
                table: "servers",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "proxy_https_port",
                table: "servers",
                type: "integer",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_servers_proxy_ports",
                table: "servers",
                sql: "COALESCE(proxy_http_port, 80) BETWEEN 1 AND 65535 AND COALESCE(proxy_https_port, 443) BETWEEN 1 AND 65535 AND COALESCE(proxy_http_port, 80) <> COALESCE(proxy_https_port, 443)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_servers_proxy_ports",
                table: "servers");

            migrationBuilder.DropColumn(
                name: "proxy_http_port",
                table: "servers");

            migrationBuilder.DropColumn(
                name: "proxy_https_port",
                table: "servers");
        }
    }
}
