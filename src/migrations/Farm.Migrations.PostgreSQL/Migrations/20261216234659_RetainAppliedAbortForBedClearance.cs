using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Farm.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class RetainAppliedAbortForBedClearance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "LastBedClearInvalidationAtUtc",
                table: "PrinterDispatchStates",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE "PrinterDispatchStates" AS s
                SET "LastBedClearInvalidationAtUtc" = a."LastAbort",
                    "BedPreConfirmed" = FALSE,
                    "AutoDispatchState" = CASE WHEN s."AutoDispatchState" = 2 THEN 0 ELSE s."AutoDispatchState" END,
                    "Revision" = s."Revision" + 1
                FROM (SELECT "AbortedPrinterId", MAX("TransitionedAtUtc") AS "LastAbort"
                      FROM "JobStateHistories" WHERE "AbortedPrinterId" IS NOT NULL GROUP BY "AbortedPrinterId") AS a
                WHERE a."AbortedPrinterId" = s."PrinterId";
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastBedClearInvalidationAtUtc",
                table: "PrinterDispatchStates");
        }
    }
}
