using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Farm.Migrations.SqlServer.Migrations
{
    /// <summary>
    /// Makes <c>Toolheads.CurrentSpoolId</c> the single source of truth for the loaded spool by
    /// moving the legacy <c>Printers.CurrentSpoolId</c> scalar onto each printer's active spool
    /// toolhead and then dropping the printer column.
    /// </summary>
    /// <remarks>
    /// The active spool toolhead mirrors <c>PrinterLoadedSpoolResolver.ResolveActiveSpoolToolhead</c>:
    /// the sole filament-source toolhead when exactly one exists (an MMU gate with index &gt; 0, or a
    /// physical toolhead on a printer without MMU gates), otherwise the primary toolhead, otherwise
    /// the lowest-index toolhead. A toolhead that already holds a spool wins over the printer scalar,
    /// and a spool already held by any toolhead is never copied a second time (spool exclusivity).
    /// </remarks>
    public partial class MoveLoadedSpoolToToolheads : Migration
    {
        private const string FilamentSourcePredicate =
            "(([s].[ToolheadType] = 1 AND [s].[Index] > 0) OR ([s].[ToolheadType] = 0 AND NOT EXISTS ("
            + "SELECT 1 FROM [Toolheads] [g] WHERE [g].[PrinterId] = [s].[PrinterId] AND [g].[ToolheadType] = 1)))";

        private const string ActiveToolheadIdExpression =
            "(CASE WHEN (SELECT COUNT(*) FROM [Toolheads] [s] WHERE [s].[PrinterId] = [p].[Id] AND "
            + FilamentSourcePredicate + ") = 1 "
            + "THEN (SELECT TOP (1) [s].[Id] FROM [Toolheads] [s] WHERE [s].[PrinterId] = [p].[Id] AND "
            + FilamentSourcePredicate + ") "
            + "ELSE (SELECT TOP (1) [s].[Id] FROM [Toolheads] [s] WHERE [s].[PrinterId] = [p].[Id] "
            + "ORDER BY [s].[IsPrimary] DESC, [s].[Index]) END)";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // a. Printers with a loaded spool but no toolhead rows get the same primary toolhead
            //    PrintersService.StagePrimaryToolhead creates.
            migrationBuilder.Sql(
                "INSERT INTO [Toolheads] ([Id], [PrinterId], [Name], [Index], [IsPrimary], "
                + "[ToolheadType], [CumulativePrintHours], [UpdatedAt]) "
                + "SELECT NEWID(), [p].[Id], N'Extruder 1', 0, CAST(1 AS bit), 0, 0, SYSUTCDATETIME() "
                + "FROM [Printers] [p] WHERE [p].[CurrentSpoolId] IS NOT NULL "
                + "AND NOT EXISTS (SELECT 1 FROM [Toolheads] [t] WHERE [t].[PrinterId] = [p].[Id]);");

            // b/c. Copy the scalar onto the active toolhead only when that toolhead is empty and no
            //      toolhead anywhere already holds the spool; report what was kept or skipped.
            migrationBuilder.Sql(
                "DECLARE @move TABLE ([PrinterId] uniqueidentifier NOT NULL, [SpoolId] int NOT NULL, "
                + "[Material] nvarchar(64) NULL, [ToolheadId] uniqueidentifier NULL);\n"
                + "DECLARE @total int, @already int, @conflicts int, @copied int;\n"
                + "INSERT INTO @move ([PrinterId], [SpoolId], [Material], [ToolheadId]) "
                + "SELECT [p].[Id], [p].[CurrentSpoolId], LEFT([p].[CurrentMaterial], 64), "
                + ActiveToolheadIdExpression + " "
                + "FROM [Printers] [p] WHERE [p].[CurrentSpoolId] IS NOT NULL;\n"
                + "SELECT @total = COUNT(*) FROM @move;\n"
                + "SELECT @already = COUNT(*) FROM @move [m] JOIN [Toolheads] [t] ON [t].[Id] = [m].[ToolheadId] "
                + "WHERE [t].[CurrentSpoolId] = [m].[SpoolId];\n"
                + "SELECT @conflicts = COUNT(*) FROM @move [m] JOIN [Toolheads] [t] ON [t].[Id] = [m].[ToolheadId] "
                + "WHERE [t].[CurrentSpoolId] IS NOT NULL AND [t].[CurrentSpoolId] <> [m].[SpoolId];\n"
                + "WITH [eligible] AS (SELECT [m].[ToolheadId], [m].[SpoolId], [m].[Material], "
                + "ROW_NUMBER() OVER (PARTITION BY [m].[SpoolId] ORDER BY [m].[PrinterId]) AS [rn] "
                + "FROM @move [m] JOIN [Toolheads] [t] ON [t].[Id] = [m].[ToolheadId] "
                + "WHERE [t].[CurrentSpoolId] IS NULL "
                + "AND NOT EXISTS (SELECT 1 FROM [Toolheads] [o] WHERE [o].[CurrentSpoolId] = [m].[SpoolId])) "
                + "UPDATE [t] SET [CurrentSpoolId] = [e].[SpoolId], "
                + "[CurrentMaterial] = COALESCE([t].[CurrentMaterial], [e].[Material]), [UpdatedAt] = SYSUTCDATETIME() "
                + "FROM [Toolheads] [t] JOIN [eligible] [e] ON [t].[Id] = [e].[ToolheadId] WHERE [e].[rn] = 1;\n"
                + "SET @copied = @@ROWCOUNT;\n"
                + "PRINT CONCAT(N'MoveLoadedSpoolToToolheads: ', @total, N' printer spool(s): ', @copied, "
                + "N' copied to toolheads, ', @already, N' already on the active toolhead, ', @conflicts, "
                + "N' conflict(s) kept the toolhead spool, ', @total - @copied - @already - @conflicts, "
                + "N' skipped because the spool is held by another toolhead');");

            migrationBuilder.DropColumn(
                name: "CurrentSpoolId",
                table: "Printers");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "CurrentSpoolId",
                table: "Printers",
                type: "int",
                nullable: true);

            // Best effort: restore the scalar from the active toolhead. Toolheads created by Up()
            // are kept because they may have been edited since.
            migrationBuilder.Sql(
                "UPDATE [p] SET [CurrentSpoolId] = (SELECT [t].[CurrentSpoolId] "
                + "FROM [Toolheads] [t] WHERE [t].[Id] = " + ActiveToolheadIdExpression + ") "
                + "FROM [Printers] [p];");
        }
    }
}
