using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aethera.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddGitHubApps : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "git_hub_account",
                table: "git_credentials",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "git_hub_app_id",
                table: "git_credentials",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "git_hub_app_slug",
                table: "git_credentials",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "git_hub_installation_id",
                table: "git_credentials",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "webhook_secret_id",
                table: "git_credentials",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_git_credentials_webhook_secret_id",
                table: "git_credentials",
                column: "webhook_secret_id");

            migrationBuilder.AddCheckConstraint(
                name: "ck_git_credentials_github_app",
                table: "git_credentials",
                sql: "kind <> 'gitHubApp' OR (git_hub_app_id IS NOT NULL AND webhook_secret_id IS NOT NULL)");

            migrationBuilder.AddForeignKey(
                name: "fk_git_credentials_secrets_webhook_secret_id",
                table: "git_credentials",
                column: "webhook_secret_id",
                principalTable: "secrets",
                principalColumn: "id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The previous version cannot read this kind: hide those credentials from it instead of leaving rows that fail to load.
            migrationBuilder.Sql("UPDATE git_credentials SET deleted_at = now() WHERE kind = 'gitHubApp' AND deleted_at IS NULL;");

            migrationBuilder.DropForeignKey(
                name: "fk_git_credentials_secrets_webhook_secret_id",
                table: "git_credentials");

            migrationBuilder.DropIndex(
                name: "ix_git_credentials_webhook_secret_id",
                table: "git_credentials");

            migrationBuilder.DropCheckConstraint(
                name: "ck_git_credentials_github_app",
                table: "git_credentials");

            migrationBuilder.DropColumn(
                name: "git_hub_account",
                table: "git_credentials");

            migrationBuilder.DropColumn(
                name: "git_hub_app_id",
                table: "git_credentials");

            migrationBuilder.DropColumn(
                name: "git_hub_app_slug",
                table: "git_credentials");

            migrationBuilder.DropColumn(
                name: "git_hub_installation_id",
                table: "git_credentials");

            migrationBuilder.DropColumn(
                name: "webhook_secret_id",
                table: "git_credentials");
        }
    }
}
