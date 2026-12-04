using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Farm.Migrations.SqlServer.Migrations
{
    /// <summary>
    /// Makes <c>Toolheads.CurrentSpoolId</c> the single source of truth for the loaded spool by
    /// moving the legacy <c>Printers.CurrentSpoolId</c> scalar onto each printer's primary
    /// toolhead and then dropping the printer column.
    /// </summary>
    /// <remarks>
    /// A printer with a loaded spool but no primary toolhead (no toolheads at all, or only
    /// non-primary ones) first gets a primary physical toolhead at index 0, or at MAX(Index)+1
    /// when index 0 is taken. Existing toolheads keep their <c>IsPrimary</c> flag. A primary
    /// toolhead that already holds a spool wins over the printer scalar (conflicts are reported).
    /// A spool already held by a toolhead on another printer is not copied (spool exclusivity);
    /// mirroring a spool held by another toolhead on the same printer (e.g. an MMU gate) is valid.
    /// When two printers' scalars hold the same spool, the first printer by id wins.
    /// </remarks>
    public partial class MoveLoadedSpoolToToolheads : Migration
    {
        private const string PrimaryToolheadIdExpression =
            "(SELECT TOP (1) [s].[Id] FROM [Toolheads] [s] WHERE [s].[PrinterId] = [p].[Id] AND [s].[IsPrimary] = 1 "
            + "ORDER BY [s].[Index])";

        private const string NewPrimaryIndexExpression =
            "(CASE WHEN EXISTS (SELECT 1 FROM [Toolheads] [x] WHERE [x].[PrinterId] = [p].[Id] AND [x].[Index] = 0) "
            + "THEN (SELECT MAX([x].[Index]) + 1 FROM [Toolheads] [x] WHERE [x].[PrinterId] = [p].[Id]) ELSE 0 END)";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // a. Printers with a loaded spool but no primary toolhead get a primary physical toolhead
            //    matching PrintersService.StagePrimaryToolhead, at a non-conflicting index.
            migrationBuilder.Sql(
                "INSERT INTO [Toolheads] ([Id], [PrinterId], [Name], [Index], [IsPrimary], "
                + "[ToolheadType], [CumulativePrintHours], [UpdatedAt]) "
                + "SELECT NEWID(), [n].[PrinterId], CONCAT(N'Extruder ', [n].[Idx] + 1), [n].[Idx], CAST(1 AS bit), 0, 0, "
                + "SYSUTCDATETIME() FROM (SELECT [p].[Id] AS [PrinterId], " + NewPrimaryIndexExpression + " AS [Idx] "
                + "FROM [Printers] [p] WHERE [p].[CurrentSpoolId] IS NOT NULL "
                + "AND NOT EXISTS (SELECT 1 FROM [Toolheads] [t] WHERE [t].[PrinterId] = [p].[Id] AND [t].[IsPrimary] = 1)) [n];");

            // b/c. Copy the scalar onto the primary toolhead only when it is empty and no toolhead on
            //      another printer holds the spool; report what was kept or skipped.
            migrationBuilder.Sql(
                "DECLARE @move TABLE ([PrinterId] uniqueidentifier NOT NULL, [SpoolId] int NOT NULL, "
                + "[Material] nvarchar(64) NULL, [ToolheadId] uniqueidentifier NULL);\n"
                + "DECLARE @total int, @already int, @conflicts int, @copied int;\n"
                + "INSERT INTO @move ([PrinterId], [SpoolId], [Material], [ToolheadId]) "
                + "SELECT [p].[Id], [p].[CurrentSpoolId], LEFT([p].[CurrentMaterial], 64), "
                + PrimaryToolheadIdExpression + " "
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
                + "AND NOT EXISTS (SELECT 1 FROM [Toolheads] [o] WHERE [o].[CurrentSpoolId] = [m].[SpoolId] "
                + "AND [o].[PrinterId] <> [m].[PrinterId])) "
                + "UPDATE [t] SET [CurrentSpoolId] = [e].[SpoolId], "
                + "[CurrentMaterial] = COALESCE([t].[CurrentMaterial], [e].[Material]), [UpdatedAt] = SYSUTCDATETIME() "
                + "FROM [Toolheads] [t] JOIN [eligible] [e] ON [t].[Id] = [e].[ToolheadId] WHERE [e].[rn] = 1;\n"
                + "SET @copied = @@ROWCOUNT;\n"
                + "PRINT CONCAT(N'MoveLoadedSpoolToToolheads: ', @total, N' printer spool(s): ', @copied, "
                + "N' copied to primary toolheads, ', @already, N' already on the primary toolhead, ', @conflicts, "
                + "N' conflict(s) kept the toolhead spool, ', @total - @copied - @already - @conflicts, "
                + "N' skipped because the spool is held on another printer');");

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

            // Best effort: restore the scalar from the primary toolhead. Toolheads created by Up()
            // are kept because they may have been edited since.
            migrationBuilder.Sql(
                "UPDATE [p] SET [CurrentSpoolId] = (SELECT [t].[CurrentSpoolId] "
                + "FROM [Toolheads] [t] WHERE [t].[Id] = " + PrimaryToolheadIdExpression + ") "
                + "FROM [Printers] [p];");
        }
    }
}
