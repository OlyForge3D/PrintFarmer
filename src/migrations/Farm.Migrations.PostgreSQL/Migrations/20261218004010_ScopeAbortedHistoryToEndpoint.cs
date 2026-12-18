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
            migrationBuilder.AddColumn<long>(
                name: "LegacyControlPrinterRevision",
                table: "QueueDispatchAttempts",
                type: "bigint",
                nullable: true);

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
                UPDATE "QueueDispatchAttempts" AS a
                SET "LegacyControlPrinterRevision" = p."Revision"
                FROM "Printers" AS p
                WHERE p."Id" = a."PrinterId"
                    AND a."PrinterEndpointHashAtClaim" IS NULL AND a."BackendCallPhase" <> 5
                    AND EXISTS (SELECT 1 FROM "PrinterDispatchStates" AS s
                        WHERE s."PrinterId" = a."PrinterId" AND s."ActiveJobId" = a."PrintJobId"
                            AND s."ActiveDispatchAttemptId" = a."Id")
                    AND EXISTS (SELECT 1 FROM "QueueDispatchOutbox" AS c
                        WHERE c."AttemptId" = a."Id" AND c."PrinterId" = a."PrinterId" AND c."AggregateId" = a."PrintJobId"
                            AND c."EventType" = 'PrintFarmer.Queue.BackendControlCommand.v1' AND c."Status" IN (0, 1));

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
            migrationBuilder.DropColumn(
                name: "LegacyControlPrinterRevision",
                table: "QueueDispatchAttempts");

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
