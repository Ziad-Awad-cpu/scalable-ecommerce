using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Notifications.Worker.Migrations
{
    /// <inheritdoc />
    public partial class AddNotificationProviderEmailId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ProviderEmailId",
                table: "NotificationDeliveries",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ProviderEmailId",
                table: "NotificationDeliveries");
        }
    }
}
