using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Notifications.Worker.Migrations
{
    /// <inheritdoc />
    public partial class AddNotificationRecipientEmail : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RecipientEmail",
                table: "NotificationDeliveries",
                type: "character varying(320)",
                maxLength: 320,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RecipientEmail",
                table: "NotificationDeliveries");
        }
    }
}
