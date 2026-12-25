using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Farm.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class RestoreImportedPrinterAvailability : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Data import used to force IsAvailable=false and nothing reset it, so imported printers
            // could never be dispatched (issue #3668). In Service (IsEnabled) is the operator control.
            // Ready/pre-clear confirmations recorded while undispatchable are stale, so require a fresh one.
            migrationBuilder.Sql("""
                UPDATE "PrinterDispatchStates"
                SET "BedPreConfirmed" = FALSE,
                    "AutoDispatchState" = CASE WHEN "AutoDispatchState" = 2 THEN 1 ELSE "AutoDispatchState" END,
                    "AcknowledgedJobId" = NULL,
                    "AcknowledgedAtUtc" = NULL,
                    "AcknowledgedBySubject" = NULL,
                    "AcknowledgementIdempotencyKey" = NULL,
                    "AcknowledgementExpiresAtUtc" = NULL,
                    "AcknowledgedJobRowVersion" = NULL,
                    "AcknowledgedQueueRevision" = NULL,
                    "AcknowledgedPrinterConfigRevision" = NULL,
                    "Revision" = "Revision" + 1
                WHERE "PrinterId" IN (SELECT "Id" FROM "Printers" WHERE "IsEnabled" = TRUE AND "IsAvailable" = FALSE);
                UPDATE "Printers" SET "IsAvailable" = TRUE, "Revision" = "Revision" + 1 WHERE "IsEnabled" = TRUE AND "IsAvailable" = FALSE;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Irreversible data repair: the previous import-forced values cannot be identified.
        }
    }
}
