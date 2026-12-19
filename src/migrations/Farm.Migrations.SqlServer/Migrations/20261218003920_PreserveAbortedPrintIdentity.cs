using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Farm.Migrations.SqlServer.Migrations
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
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AbortedBackendJobId",
                table: "JobStateHistories",
                type: "nvarchar(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AbortedPrinterId",
                table: "JobStateHistories",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "AbortedStartMax",
                table: "JobStateHistories",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "AbortedStartMin",
                table: "JobStateHistories",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_JobStateHistories_AbortedPrinterId_AbortedBackendJobId",
                table: "JobStateHistories",
                columns: new[] { "AbortedPrinterId", "AbortedBackendJobId" });

            // Defer column binding: the idempotent script adds these columns in the same batch.
            migrationBuilder.Sql("""
                EXEC(N'
                UPDATE h SET AbortedPrinterId = a.PrinterId, AbortedBackendJobId = a.BackendJobId,
                    AbortedStartMin = DATEDIFF_BIG(second, ''19700101'', a.ClaimedAtUtc),
                    AbortedStartMax = DATEDIFF_BIG(second, ''19700101'', CASE WHEN a.StartPathKind = ''ExternalControlOwnership''
                        AND a.ClaimedAtUtc > ''19700101''
                        THEN a.ClaimedAtUtc ELSE a.TerminalAtUtc END)
                FROM JobStateHistories AS h
                JOIN QueueDispatchAttempts AS a ON h.JobId = a.PrintJobId AND h.TransitionedAtUtc = a.TerminalAtUtc
                JOIN QueueOperationAudits AS u ON u.DispatchAttemptId = a.Id
                    AND u.PrintJobId = a.PrintJobId AND u.PrinterId = a.PrinterId
                WHERE u.Operation = ''queue.abort'' AND u.Outcome = ''success'' AND h.ToState = ''Queued'';

                UPDATE j SET ExternalJobId = NULL FROM PrintJobs AS j
                WHERE j.Status = 0 AND j.ActualStartTime IS NULL AND EXISTS (
                    SELECT 1 FROM JobStateHistories AS h WHERE h.JobId = j.Id
                        AND h.AbortedPrinterId = j.SourcePrinterId AND h.AbortedBackendJobId = j.ExternalJobId);
                ');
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
