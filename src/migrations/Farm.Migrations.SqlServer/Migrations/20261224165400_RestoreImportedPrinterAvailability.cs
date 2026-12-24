using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Farm.Migrations.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class RestoreImportedPrinterAvailability : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Data import used to force IsAvailable=false and nothing reset it, so imported printers
            // could never be dispatched (issue #3668). In Service (IsEnabled) is the operator control.
            migrationBuilder.Sql("""
                UPDATE [Printers] SET [IsAvailable] = CAST(1 AS bit), [Revision] = [Revision] + 1 WHERE [IsEnabled] = CAST(1 AS bit) AND [IsAvailable] = CAST(0 AS bit);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Irreversible data repair: the previous import-forced values cannot be identified.
        }
    }
}
