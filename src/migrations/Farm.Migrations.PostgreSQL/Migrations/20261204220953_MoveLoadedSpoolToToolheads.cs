using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Farm.Migrations.PostgreSQL.Migrations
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
            "((s.\"ToolheadType\" = 1 AND s.\"Index\" > 0) OR (s.\"ToolheadType\" = 0 AND NOT EXISTS ("
            + "SELECT 1 FROM \"Toolheads\" g WHERE g.\"PrinterId\" = s.\"PrinterId\" AND g.\"ToolheadType\" = 1)))";

        private const string ActiveToolheadIdExpression =
            "(CASE WHEN (SELECT COUNT(*) FROM \"Toolheads\" s WHERE s.\"PrinterId\" = p.\"Id\" AND "
            + FilamentSourcePredicate + ") = 1 "
            + "THEN (SELECT s.\"Id\" FROM \"Toolheads\" s WHERE s.\"PrinterId\" = p.\"Id\" AND "
            + FilamentSourcePredicate + " LIMIT 1) "
            + "ELSE (SELECT s.\"Id\" FROM \"Toolheads\" s WHERE s.\"PrinterId\" = p.\"Id\" "
            + "ORDER BY s.\"IsPrimary\" DESC, s.\"Index\" LIMIT 1) END)";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // a. Printers with a loaded spool but no toolhead rows get the same primary toolhead
            //    PrintersService.StagePrimaryToolhead creates.
            migrationBuilder.Sql(
                "INSERT INTO \"Toolheads\" (\"Id\", \"PrinterId\", \"Name\", \"Index\", \"IsPrimary\", "
                + "\"ToolheadType\", \"CumulativePrintHours\", \"UpdatedAt\") "
                + "SELECT gen_random_uuid(), p.\"Id\", 'Extruder 1', 0, TRUE, 0, 0, now() "
                + "FROM \"Printers\" p WHERE p.\"CurrentSpoolId\" IS NOT NULL "
                + "AND NOT EXISTS (SELECT 1 FROM \"Toolheads\" t WHERE t.\"PrinterId\" = p.\"Id\");");

            // b/c. Copy the scalar onto the active toolhead only when that toolhead is empty and no
            //      toolhead anywhere already holds the spool; report what was kept or skipped.
            migrationBuilder.Sql(
                "DO $$\n"
                + "DECLARE total integer; already integer; conflicts integer; copied integer;\n"
                + "BEGIN\n"
                + "CREATE TEMP TABLE pf_spool_move AS SELECT p.\"Id\" AS printer_id, "
                + "p.\"CurrentSpoolId\" AS spool_id, LEFT(p.\"CurrentMaterial\", 64) AS material, "
                + ActiveToolheadIdExpression + " AS toolhead_id "
                + "FROM \"Printers\" p WHERE p.\"CurrentSpoolId\" IS NOT NULL;\n"
                + "SELECT COUNT(*) INTO total FROM pf_spool_move;\n"
                + "SELECT COUNT(*) INTO already FROM pf_spool_move m JOIN \"Toolheads\" t ON t.\"Id\" = m.toolhead_id "
                + "WHERE t.\"CurrentSpoolId\" = m.spool_id;\n"
                + "SELECT COUNT(*) INTO conflicts FROM pf_spool_move m JOIN \"Toolheads\" t ON t.\"Id\" = m.toolhead_id "
                + "WHERE t.\"CurrentSpoolId\" IS NOT NULL AND t.\"CurrentSpoolId\" <> m.spool_id;\n"
                + "WITH eligible AS (SELECT m.toolhead_id, m.spool_id, m.material, "
                + "ROW_NUMBER() OVER (PARTITION BY m.spool_id ORDER BY m.printer_id) AS rn "
                + "FROM pf_spool_move m JOIN \"Toolheads\" t ON t.\"Id\" = m.toolhead_id "
                + "WHERE t.\"CurrentSpoolId\" IS NULL "
                + "AND NOT EXISTS (SELECT 1 FROM \"Toolheads\" o WHERE o.\"CurrentSpoolId\" = m.spool_id)) "
                + "UPDATE \"Toolheads\" t SET \"CurrentSpoolId\" = e.spool_id, "
                + "\"CurrentMaterial\" = COALESCE(t.\"CurrentMaterial\", e.material), \"UpdatedAt\" = now() "
                + "FROM eligible e WHERE t.\"Id\" = e.toolhead_id AND e.rn = 1;\n"
                + "GET DIAGNOSTICS copied = ROW_COUNT;\n"
                + "RAISE NOTICE 'MoveLoadedSpoolToToolheads: % printer spool(s): % copied to toolheads, "
                + "% already on the active toolhead, % conflict(s) kept the toolhead spool, "
                + "% skipped because the spool is held by another toolhead', "
                + "total, copied, already, conflicts, total - copied - already - conflicts;\n"
                + "DROP TABLE pf_spool_move;\n"
                + "END $$;");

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
                type: "integer",
                nullable: true);

            // Best effort: restore the scalar from the active toolhead. Toolheads created by Up()
            // are kept because they may have been edited since.
            migrationBuilder.Sql(
                "UPDATE \"Printers\" p SET \"CurrentSpoolId\" = (SELECT t.\"CurrentSpoolId\" "
                + "FROM \"Toolheads\" t WHERE t.\"Id\" = " + ActiveToolheadIdExpression + ");");
        }
    }
}
