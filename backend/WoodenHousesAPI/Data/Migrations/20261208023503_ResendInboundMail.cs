using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace WoodenHousesAPI.Data.Migrations
{
    /// <inheritdoc />
    public partial class ResendInboundMail : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ExternalId",
                table: "InboxEmails",
                type: "text",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_InboxEmails_AccountEmail_ExternalId",
                table: "InboxEmails",
                columns: new[] { "AccountEmail", "ExternalId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_InboxEmails_AccountEmail_ExternalId",
                table: "InboxEmails");

            migrationBuilder.DropColumn(
                name: "ExternalId",
                table: "InboxEmails");
        }
    }
}
