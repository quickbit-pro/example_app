using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NeoBanking.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSupportTicketKind : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Kind",
                schema: "neobanking",
                table: "support_tickets",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_support_tickets_CompanyInstallationId_UserId",
                schema: "neobanking",
                table: "support_tickets",
                columns: new[] { "CompanyInstallationId", "UserId" },
                unique: true,
                filter: "\"Kind\" = 'account_closure' AND \"Status\" <> 'resolved'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_support_tickets_CompanyInstallationId_UserId",
                schema: "neobanking",
                table: "support_tickets");

            migrationBuilder.DropColumn(
                name: "Kind",
                schema: "neobanking",
                table: "support_tickets");
        }
    }
}
