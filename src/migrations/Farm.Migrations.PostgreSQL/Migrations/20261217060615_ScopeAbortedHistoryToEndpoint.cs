using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Farm.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class ScopeAbortedHistoryToEndpoint : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AbortedEndpointHash",
                table: "JobStateHistories",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "AbortedLegacyPrinterRevision",
                table: "JobStateHistories",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_QueueDispatchOutbox_AttemptId_EventType",
                table: "QueueDispatchOutbox",
                columns: new[] { "AttemptId", "EventType" });

            // Older claims have no fingerprint. Never grant them a printer-wide wildcard.
            migrationBuilder.Sql("""
                UPDATE "JobStateHistories" AS h
                SET "AbortedEndpointHash" = a."PrinterEndpointHashAtClaim",
                    "AbortedLegacyPrinterRevision" = CASE WHEN a."PrinterEndpointHashAtClaim" IS NULL
                        AND a."PrinterConfigRevision" = p."ConfigurationRevision" THEN p."Revision" END
                FROM "QueueDispatchAttempts" AS a JOIN "Printers" AS p ON p."Id" = a."PrinterId"
                WHERE h."AbortedPrinterId" = a."PrinterId" AND h."JobId" = a."PrintJobId"
                    AND h."AbortedBackendJobId" = a."BackendJobId" AND h."TransitionedAtUtc" = a."TerminalAtUtc";
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_QueueDispatchOutbox_AttemptId_EventType",
                table: "QueueDispatchOutbox");

            migrationBuilder.DropColumn(
                name: "AbortedEndpointHash",
                table: "JobStateHistories");

            migrationBuilder.DropColumn(
                name: "AbortedLegacyPrinterRevision",
                table: "JobStateHistories");
        }
    }
}
