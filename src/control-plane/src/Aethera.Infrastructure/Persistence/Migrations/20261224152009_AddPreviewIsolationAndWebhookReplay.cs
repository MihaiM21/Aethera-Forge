using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aethera.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPreviewIsolationAndWebhookReplay : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_secrets_purpose",
                table: "secrets");

            migrationBuilder.AddColumn<bool>(
                name: "preview_share_production",
                table: "workloads",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "body_hash",
                table: "webhook_deliveries",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_webhook_deliveries_endpoint_id_body_hash",
                table: "webhook_deliveries",
                columns: new[] { "endpoint_id", "body_hash" });

            migrationBuilder.AddCheckConstraint(
                name: "ck_secrets_purpose",
                table: "secrets",
                sql: "purpose IN ('user', 'registryCredential', 'sshCredential', 'gitCredential', 'serviceGenerated', 'backupCredential', 'notificationCredential', 'dnsCredential', 'basicAuth', 'webhookSecret')");

            // Existing applications' previews stop sharing production (the complex property cannot read null).
            migrationBuilder.Sql("UPDATE workloads SET preview_share_production = false WHERE kind = 'application';");

            // Webhook secrets get a purpose of their own (ADR 0006); they were created as git credentials.
            migrationBuilder.Sql("UPDATE secrets SET purpose = 'webhookSecret' WHERE id IN (SELECT secret_id FROM webhook_endpoints);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_webhook_deliveries_endpoint_id_body_hash",
                table: "webhook_deliveries");

            migrationBuilder.DropCheckConstraint(
                name: "ck_secrets_purpose",
                table: "secrets");

            // The old constraint does not know the webhook purpose.
            migrationBuilder.Sql("UPDATE secrets SET purpose = 'gitCredential' WHERE purpose = 'webhookSecret';");

            migrationBuilder.DropColumn(
                name: "preview_share_production",
                table: "workloads");

            migrationBuilder.DropColumn(
                name: "body_hash",
                table: "webhook_deliveries");

            migrationBuilder.AddCheckConstraint(
                name: "ck_secrets_purpose",
                table: "secrets",
                sql: "purpose IN ('user', 'registryCredential', 'sshCredential', 'gitCredential', 'serviceGenerated', 'backupCredential', 'notificationCredential', 'dnsCredential', 'basicAuth')");
        }
    }
}
