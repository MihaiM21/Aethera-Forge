using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aethera.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddChatNotificationChannels : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "chat_id",
                table: "notification_channels",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_notification_channels_chat",
                table: "notification_channels",
                sql: "(kind NOT IN ('discord', 'slack', 'telegram') OR webhook_secret_id IS NOT NULL) AND (kind <> 'telegram' OR chat_id IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The previous version cannot read these kinds: hide them from it instead of leaving rows that fail to load.
            migrationBuilder.Sql("UPDATE notification_channels SET deleted_at = now() WHERE kind IN ('discord', 'slack', 'telegram') AND deleted_at IS NULL;");

            migrationBuilder.DropCheckConstraint(
                name: "ck_notification_channels_chat",
                table: "notification_channels");

            migrationBuilder.DropColumn(
                name: "chat_id",
                table: "notification_channels");
        }
    }
}
