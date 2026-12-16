using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Farm.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class PreserveAbortedPrintIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PrinterEndpointHashAtClaim",
                table: "QueueDispatchAttempts",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AbortedBackendJobId",
                table: "JobStateHistories",
                type: "TEXT",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AbortedPrinterId",
                table: "JobStateHistories",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "AbortedStartMax",
                table: "JobStateHistories",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "AbortedStartMin",
                table: "JobStateHistories",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_JobStateHistories_AbortedPrinterId_AbortedBackendJobId",
                table: "JobStateHistories",
                columns: new[] { "AbortedPrinterId", "AbortedBackendJobId" });

            // Only a successful, matching attempt and its terminal transition prove a legacy Abort.
            migrationBuilder.Sql("""
                UPDATE JobStateHistories AS h
                SET AbortedPrinterId = a.PrinterId, AbortedBackendJobId = a.BackendJobId,
                    AbortedStartMin = unixepoch(substr(a.ClaimedAtUtc, 1, 19)),
                    AbortedStartMax = CASE WHEN a.StartPathKind = 'ExternalControlOwnership'
                        AND unixepoch(substr(a.ClaimedAtUtc, 1, 19)) > 0
                        THEN unixepoch(substr(a.ClaimedAtUtc, 1, 19)) ELSE unixepoch(substr(a.TerminalAtUtc, 1, 19)) END
                FROM QueueDispatchAttempts AS a
                JOIN QueueOperationAudits AS u ON u.DispatchAttemptId = a.Id
                    AND u.PrintJobId = a.PrintJobId AND u.PrinterId = a.PrinterId
                WHERE u.Operation = 'queue.abort' AND u.Outcome = 'success'
                    AND h.JobId = a.PrintJobId AND h.TransitionedAtUtc = a.TerminalAtUtc AND h.ToState = 'Queued';

                UPDATE PrintJobs AS j SET ExternalJobId = NULL
                WHERE j.Status = 0 AND j.ActualStartTime IS NULL AND EXISTS (
                    SELECT 1 FROM JobStateHistories AS h WHERE h.JobId = j.Id
                        AND h.AbortedPrinterId = j.SourcePrinterId AND h.AbortedBackendJobId = j.ExternalJobId);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_JobStateHistories_AbortedPrinterId_AbortedBackendJobId",
                table: "JobStateHistories");

            migrationBuilder.DropColumn(
                name: "PrinterEndpointHashAtClaim",
                table: "QueueDispatchAttempts");

            migrationBuilder.DropColumn(
                name: "AbortedBackendJobId",
                table: "JobStateHistories");

            migrationBuilder.DropColumn(
                name: "AbortedPrinterId",
                table: "JobStateHistories");

            migrationBuilder.DropColumn(
                name: "AbortedStartMax",
                table: "JobStateHistories");

            migrationBuilder.DropColumn(
                name: "AbortedStartMin",
                table: "JobStateHistories");
        }
    }
}
