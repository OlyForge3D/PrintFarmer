using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Farm.Migrations.PostgreSQL.Migrations
{
    /// <summary>
    /// Makes <c>Toolheads.CurrentSpoolId</c> the single source of truth for the loaded spool by
    /// moving the legacy <c>Printers.CurrentSpoolId</c> scalar onto each printer's primary
    /// toolhead and then dropping the printer column.
    /// </summary>
    /// <remarks>
    /// A printer with a loaded spool and no toolheads at all first gets a primary physical toolhead
    /// at index 0. A printer with toolheads but none marked primary has its lowest-index physical
    /// toolhead (else its lowest-index toolhead) promoted to primary instead, so no extra toolhead
    /// is created. A primary
    /// toolhead that already holds a spool wins over the printer scalar (conflicts are reported).
    /// A spool already held by a toolhead on another printer is not copied (spool exclusivity);
    /// mirroring a spool held by another toolhead on the same printer (e.g. an MMU gate) is valid.
    /// When two printers' scalars hold the same spool, the first printer by id wins.
    /// </remarks>
    public partial class MoveLoadedSpoolToToolheads : Migration
    {
        private const string PrimaryToolheadIdExpression =
            "(SELECT s.\"Id\" FROM \"Toolheads\" s WHERE s.\"PrinterId\" = p.\"Id\" AND s.\"IsPrimary\" "
            + "ORDER BY s.\"Index\" LIMIT 1)";

        private const string PromotionCandidateIdExpression =
            "(SELECT c.\"Id\" FROM \"Toolheads\" c WHERE c.\"PrinterId\" = p.\"Id\" "
            + "ORDER BY CASE WHEN c.\"ToolheadType\" = 0 THEN 0 ELSE 1 END, c.\"Index\" LIMIT 1)";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // a. Printers with a loaded spool and toolheads but no primary toolhead promote their
            //    lowest-index physical toolhead (else lowest-index toolhead) to primary.
            migrationBuilder.Sql(
                "UPDATE \"Toolheads\" SET \"IsPrimary\" = TRUE, \"UpdatedAt\" = now() "
                + "WHERE \"Id\" IN (SELECT " + PromotionCandidateIdExpression + " "
                + "FROM \"Printers\" p WHERE p.\"CurrentSpoolId\" IS NOT NULL "
                + "AND NOT EXISTS (SELECT 1 FROM \"Toolheads\" t WHERE t.\"PrinterId\" = p.\"Id\" AND t.\"IsPrimary\"));");

            // Printers with a loaded spool and no toolheads at all get a primary physical toolhead
            // at index 0, matching PrintersService.StagePrimaryToolhead.
            migrationBuilder.Sql(
                "INSERT INTO \"Toolheads\" (\"Id\", \"PrinterId\", \"Name\", \"Index\", \"IsPrimary\", "
                + "\"ToolheadType\", \"CumulativePrintHours\", \"UpdatedAt\") "
                + "SELECT gen_random_uuid(), p.\"Id\", 'Extruder 1', 0, TRUE, 0, 0, now() "
                + "FROM \"Printers\" p WHERE p.\"CurrentSpoolId\" IS NOT NULL "
                + "AND NOT EXISTS (SELECT 1 FROM \"Toolheads\" t WHERE t.\"PrinterId\" = p.\"Id\");");

            // b/c. Copy the scalar onto the primary toolhead only when it is empty and no toolhead on
            //      another printer holds the spool; report what was kept or skipped.
            migrationBuilder.Sql(
                "DO $$\n"
                + "DECLARE total integer; already integer; conflicts integer; copied integer;\n"
                + "BEGIN\n"
                + "CREATE TEMP TABLE pf_spool_move AS SELECT p.\"Id\" AS printer_id, "
                + "p.\"CurrentSpoolId\" AS spool_id, LEFT(p.\"CurrentMaterial\", 64) AS material, "
                + PrimaryToolheadIdExpression + " AS toolhead_id "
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
                + "AND NOT EXISTS (SELECT 1 FROM \"Toolheads\" o WHERE o.\"CurrentSpoolId\" = m.spool_id "
                + "AND o.\"PrinterId\" <> m.printer_id)) "
                + "UPDATE \"Toolheads\" t SET \"CurrentSpoolId\" = e.spool_id, "
                + "\"CurrentMaterial\" = COALESCE(t.\"CurrentMaterial\", e.material), \"UpdatedAt\" = now() "
                + "FROM eligible e WHERE t.\"Id\" = e.toolhead_id AND e.rn = 1;\n"
                + "GET DIAGNOSTICS copied = ROW_COUNT;\n"
                + "RAISE NOTICE 'MoveLoadedSpoolToToolheads: % printer spool(s): % copied to primary toolheads, "
                + "% already on the primary toolhead, % conflict(s) kept the toolhead spool, "
                + "% skipped because the spool is held on another printer', "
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

            // Best effort: restore the scalar from the primary toolhead. Toolheads created or
            // promoted to primary by Up() are kept as-is because they may have been edited since.
            migrationBuilder.Sql(
                "UPDATE \"Printers\" p SET \"CurrentSpoolId\" = (SELECT t.\"CurrentSpoolId\" "
                + "FROM \"Toolheads\" t WHERE t.\"Id\" = " + PrimaryToolheadIdExpression + ");");
        }
    }
}
