using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Farm.Migrations.SqlServer.Migrations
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
                type: "datetime2",
                nullable: true);

            // The idempotent script adds the column in the same batch.
            migrationBuilder.Sql("""
                EXEC(N'
                UPDATE s SET LastBedClearInvalidationAtUtc = a.LastAbort
                FROM PrinterDispatchStates AS s
                JOIN (SELECT AbortedPrinterId, MAX(TransitionedAtUtc) AS LastAbort
                      FROM JobStateHistories WHERE AbortedPrinterId IS NOT NULL GROUP BY AbortedPrinterId) AS a
                  ON a.AbortedPrinterId = s.PrinterId;
                ');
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
