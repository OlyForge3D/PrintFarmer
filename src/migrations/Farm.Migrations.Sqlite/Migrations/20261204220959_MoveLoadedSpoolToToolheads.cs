using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Farm.Migrations.Sqlite.Migrations
{
    /// <summary>
    /// Makes <c>Toolheads.CurrentSpoolId</c> the single source of truth for the loaded spool by
    /// moving the legacy <c>Printers.CurrentSpoolId</c> scalar onto each printer's active spool
    /// toolhead and then dropping the printer column.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The active spool toolhead mirrors <c>PrinterLoadedSpoolResolver.ResolveActiveSpoolToolhead</c>:
    /// the sole filament-source toolhead when exactly one exists (an MMU gate with index &gt; 0, or a
    /// physical toolhead on a printer without MMU gates), otherwise the primary toolhead, otherwise
    /// the lowest-index toolhead. A toolhead that already holds a spool wins over the printer scalar,
    /// and a spool already held by any toolhead is never copied a second time (spool exclusivity).
    /// </para>
    /// <para>
    /// SQLite has no server-side logging, so unlike the PostgreSQL (RAISE NOTICE) and SQL Server
    /// (PRINT) migrations the conflict/skip counts are not reported; conflicting printer scalars
    /// are simply discarded in favour of the toolhead value.
    /// </para>
    /// </remarks>
    public partial class MoveLoadedSpoolToToolheads : Migration
    {
        private const string FilamentSourcePredicate =
            "((s.\"ToolheadType\" = 1 AND s.\"Index\" > 0) OR (s.\"ToolheadType\" = 0 AND NOT EXISTS ("
            + "SELECT 1 FROM \"Toolheads\" g WHERE g.\"PrinterId\" = s.\"PrinterId\" AND g.\"ToolheadType\" = 1)))";

        private const string ActiveToolheadIdExpression =
            "(CASE WHEN (SELECT COUNT(*) FROM \"Toolheads\" s WHERE s.\"PrinterId\" = p.\"Id\" AND "
            + FilamentSourcePredicate + ") = 1 "
            + "THEN (SELECT s.\"Id\" FROM \"Toolheads\" s WHERE s.\"PrinterId\" = p.\"Id\" AND "
            + FilamentSourcePredicate + " LIMIT 1) "
            + "ELSE (SELECT s.\"Id\" FROM \"Toolheads\" s WHERE s.\"PrinterId\" = p.\"Id\" "
            + "ORDER BY s.\"IsPrimary\" DESC, s.\"Index\" LIMIT 1) END)";

        // EF Core stores SQLite GUIDs as upper-case TEXT; this builds a random version-4 GUID.
        private const string NewGuidExpression =
            "(upper(hex(randomblob(4))) || '-' || upper(hex(randomblob(2))) || '-4' || "
            + "substr(upper(hex(randomblob(2))), 2) || '-' || substr('89AB', 1 + (abs(random()) % 4), 1) || "
            + "substr(upper(hex(randomblob(2))), 2) || '-' || upper(hex(randomblob(6))))";

        private const string UtcNowExpression = "strftime('%Y-%m-%d %H:%M:%f', 'now')";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // a. Printers with a loaded spool but no toolhead rows get the same primary toolhead
            //    PrintersService.StagePrimaryToolhead creates.
            migrationBuilder.Sql(
                "INSERT INTO \"Toolheads\" (\"Id\", \"PrinterId\", \"Name\", \"Index\", \"IsPrimary\", "
                + "\"ToolheadType\", \"CumulativePrintHours\", \"UpdatedAt\") "
                + "SELECT " + NewGuidExpression + ", p.\"Id\", 'Extruder 1', 0, 1, 0, 0, " + UtcNowExpression + " "
                + "FROM \"Printers\" p WHERE p.\"CurrentSpoolId\" IS NOT NULL "
                + "AND NOT EXISTS (SELECT 1 FROM \"Toolheads\" t WHERE t.\"PrinterId\" = p.\"Id\");");

            // b/c. Copy the scalar onto the active toolhead only when that toolhead is empty and no
            //      toolhead anywhere already holds the spool (first printer by id wins a shared spool).
            migrationBuilder.Sql(
                "CREATE TEMP TABLE pf_spool_move AS "
                + "SELECT toolhead_id, spool_id, material FROM ("
                + "SELECT m.toolhead_id, m.spool_id, m.material, "
                + "ROW_NUMBER() OVER (PARTITION BY m.spool_id ORDER BY m.printer_id) AS rn FROM ("
                + "SELECT p.\"Id\" AS printer_id, p.\"CurrentSpoolId\" AS spool_id, "
                + "substr(p.\"CurrentMaterial\", 1, 64) AS material, "
                + ActiveToolheadIdExpression + " AS toolhead_id "
                + "FROM \"Printers\" p WHERE p.\"CurrentSpoolId\" IS NOT NULL) m "
                + "JOIN \"Toolheads\" t ON t.\"Id\" = m.toolhead_id "
                + "WHERE t.\"CurrentSpoolId\" IS NULL "
                + "AND NOT EXISTS (SELECT 1 FROM \"Toolheads\" o WHERE o.\"CurrentSpoolId\" = m.spool_id)) "
                + "WHERE rn = 1;");
            migrationBuilder.Sql(
                "UPDATE \"Toolheads\" SET "
                + "\"CurrentSpoolId\" = (SELECT e.spool_id FROM pf_spool_move e WHERE e.toolhead_id = \"Toolheads\".\"Id\"), "
                + "\"CurrentMaterial\" = COALESCE(\"CurrentMaterial\", "
                + "(SELECT e.material FROM pf_spool_move e WHERE e.toolhead_id = \"Toolheads\".\"Id\")), "
                + "\"UpdatedAt\" = " + UtcNowExpression + " "
                + "WHERE \"Id\" IN (SELECT toolhead_id FROM pf_spool_move);");
            migrationBuilder.Sql("DROP TABLE pf_spool_move;");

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
                type: "INTEGER",
                nullable: true);

            // Best effort: restore the scalar from the active toolhead. Toolheads created by Up()
            // are kept because they may have been edited since.
            migrationBuilder.Sql(
                "UPDATE \"Printers\" AS p SET \"CurrentSpoolId\" = (SELECT t.\"CurrentSpoolId\" "
                + "FROM \"Toolheads\" t WHERE t.\"Id\" = " + ActiveToolheadIdExpression + ");");
        }
    }
}
