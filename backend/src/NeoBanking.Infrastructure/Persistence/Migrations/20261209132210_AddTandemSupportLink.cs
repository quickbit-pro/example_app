using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NeoBanking.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddTandemSupportLink : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "TandemMessageId",
                schema: "neobanking",
                table: "support_tickets",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "TandemStatusAt",
                schema: "neobanking",
                table: "support_tickets",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TandemSubmissionId",
                schema: "neobanking",
                table: "support_tickets",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TandemAttemptCount",
                schema: "neobanking",
                table: "support_ticket_messages",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "TandemError",
                schema: "neobanking",
                table: "support_ticket_messages",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TandemMessageId",
                schema: "neobanking",
                table: "support_ticket_messages",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "TandemNextAttemptAt",
                schema: "neobanking",
                table: "support_ticket_messages",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TandemSyncStatus",
                schema: "neobanking",
                table: "support_ticket_messages",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_support_tickets_TandemMessageId",
                schema: "neobanking",
                table: "support_tickets",
                column: "TandemMessageId");

            migrationBuilder.CreateIndex(
                name: "IX_support_tickets_TandemSubmissionId",
                schema: "neobanking",
                table: "support_tickets",
                column: "TandemSubmissionId");

            migrationBuilder.CreateIndex(
                name: "IX_support_ticket_messages_TandemMessageId",
                schema: "neobanking",
                table: "support_ticket_messages",
                column: "TandemMessageId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_support_ticket_messages_TandemSyncStatus_TandemNextAttemptAt",
                schema: "neobanking",
                table: "support_ticket_messages",
                columns: new[] { "TandemSyncStatus", "TandemNextAttemptAt" },
                filter: "\"TandemSyncStatus\" = 'pending'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_support_tickets_TandemMessageId",
                schema: "neobanking",
                table: "support_tickets");

            migrationBuilder.DropIndex(
                name: "IX_support_tickets_TandemSubmissionId",
                schema: "neobanking",
                table: "support_tickets");

            migrationBuilder.DropIndex(
                name: "IX_support_ticket_messages_TandemMessageId",
                schema: "neobanking",
                table: "support_ticket_messages");

            migrationBuilder.DropIndex(
                name: "IX_support_ticket_messages_TandemSyncStatus_TandemNextAttemptAt",
                schema: "neobanking",
                table: "support_ticket_messages");

            migrationBuilder.DropColumn(
                name: "TandemMessageId",
                schema: "neobanking",
                table: "support_tickets");

            migrationBuilder.DropColumn(
                name: "TandemStatusAt",
                schema: "neobanking",
                table: "support_tickets");

            migrationBuilder.DropColumn(
                name: "TandemSubmissionId",
                schema: "neobanking",
                table: "support_tickets");

            migrationBuilder.DropColumn(
                name: "TandemAttemptCount",
                schema: "neobanking",
                table: "support_ticket_messages");

            migrationBuilder.DropColumn(
                name: "TandemError",
                schema: "neobanking",
                table: "support_ticket_messages");

            migrationBuilder.DropColumn(
                name: "TandemMessageId",
                schema: "neobanking",
                table: "support_ticket_messages");

            migrationBuilder.DropColumn(
                name: "TandemNextAttemptAt",
                schema: "neobanking",
                table: "support_ticket_messages");

            migrationBuilder.DropColumn(
                name: "TandemSyncStatus",
                schema: "neobanking",
                table: "support_ticket_messages");
        }
    }
}
