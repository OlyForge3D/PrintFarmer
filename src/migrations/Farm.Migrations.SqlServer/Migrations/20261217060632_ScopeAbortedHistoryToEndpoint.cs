using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Farm.Migrations.SqlServer.Migrations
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
                type: "nvarchar(64)",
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

            // Bind the new columns after creation, including in the idempotent script.
            migrationBuilder.Sql("""
                EXEC(N'
                UPDATE a SET LegacyControlPrinterRevision = p.Revision
                FROM QueueDispatchAttempts AS a JOIN Printers AS p ON p.Id = a.PrinterId
                WHERE a.PrinterEndpointHashAtClaim IS NULL AND a.BackendCallPhase <> 5
                    AND EXISTS (SELECT 1 FROM PrinterDispatchStates AS s
                        WHERE s.PrinterId = a.PrinterId AND s.ActiveJobId = a.PrintJobId
                            AND s.ActiveDispatchAttemptId = a.Id)
                    AND EXISTS (SELECT 1 FROM QueueDispatchOutbox AS c
                        WHERE c.AttemptId = a.Id AND c.PrinterId = a.PrinterId AND c.AggregateId = a.PrintJobId
                            AND c.EventType = ''PrintFarmer.Queue.BackendControlCommand.v1'' AND c.Status IN (0, 1));

                UPDATE h SET AbortedEndpointHash = a.PrinterEndpointHashAtClaim,
                    AbortedLegacyPrinterRevision = CASE WHEN a.PrinterEndpointHashAtClaim IS NULL
                        AND a.PrinterConfigRevision = p.ConfigurationRevision THEN p.Revision END
                FROM JobStateHistories AS h JOIN QueueDispatchAttempts AS a
                  ON h.AbortedPrinterId = a.PrinterId AND h.JobId = a.PrintJobId
                    AND h.AbortedBackendJobId = a.BackendJobId AND h.TransitionedAtUtc = a.TerminalAtUtc
                JOIN Printers AS p ON p.Id = a.PrinterId;
                ');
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
