using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Farm.Migrations.Sqlite.Migrations
{
    /// <summary>
    /// Makes <c>Toolheads.CurrentSpoolId</c> the single source of truth for the loaded spool by
    /// moving the legacy <c>Printers.CurrentSpoolId</c> scalar onto each printer's primary
    /// toolhead and then dropping the printer column.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A printer with a loaded spool and no toolheads at all first gets a primary physical toolhead
    /// at index 0. A printer with toolheads but none marked primary has its lowest-index physical
    /// toolhead (else its lowest-index toolhead) promoted to primary instead, so no extra toolhead
    /// is created. A primary toolhead that already holds a spool wins over the printer scalar. A spool already held by a
    /// toolhead on another printer is not copied (spool exclusivity); mirroring a spool held by
    /// another toolhead on the same printer (e.g. an MMU gate) is valid. When two printers' scalars
    /// hold the same spool, the first printer by id wins.
    /// </para>
    /// <para>
    /// SQLite has no server-side logging, so unlike the PostgreSQL (RAISE NOTICE) and SQL Server
    /// (PRINT) migrations the conflict/skip counts are not reported; conflicting printer scalars
    /// are simply discarded in favour of the toolhead value.
    /// </para>
    /// </remarks>
    public partial class MoveLoadedSpoolToToolheads : Migration
    {
        private const string PrimaryToolheadIdExpression =
            "(SELECT s.\"Id\" FROM \"Toolheads\" s WHERE s.\"PrinterId\" = p.\"Id\" AND s.\"IsPrimary\" = 1 "
            + "ORDER BY s.\"Index\" LIMIT 1)";

        private const string PromotionCandidateIdExpression =
            "(SELECT c.\"Id\" FROM \"Toolheads\" c WHERE c.\"PrinterId\" = p.\"Id\" "
            + "ORDER BY CASE WHEN c.\"ToolheadType\" = 0 THEN 0 ELSE 1 END, c.\"Index\" LIMIT 1)";

        // EF Core stores SQLite GUIDs as upper-case TEXT; this builds a random version-4 GUID.
        private const string NewGuidExpression =
            "(upper(hex(randomblob(4))) || '-' || upper(hex(randomblob(2))) || '-4' || "
            + "substr(upper(hex(randomblob(2))), 2) || '-' || substr('89AB', 1 + (abs(random()) % 4), 1) || "
            + "substr(upper(hex(randomblob(2))), 2) || '-' || upper(hex(randomblob(6))))";

        private const string UtcNowExpression = "strftime('%Y-%m-%d %H:%M:%f', 'now')";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // a. Printers with a loaded spool and toolheads but no primary toolhead promote their
            //    lowest-index physical toolhead (else lowest-index toolhead) to primary.
            migrationBuilder.Sql(
                "UPDATE \"Toolheads\" SET \"IsPrimary\" = 1, \"UpdatedAt\" = " + UtcNowExpression + " "
                + "WHERE \"Id\" IN (SELECT " + PromotionCandidateIdExpression + " "
                + "FROM \"Printers\" p WHERE p.\"CurrentSpoolId\" IS NOT NULL "
                + "AND NOT EXISTS (SELECT 1 FROM \"Toolheads\" t WHERE t.\"PrinterId\" = p.\"Id\" AND t.\"IsPrimary\" = 1));");

            // Printers with a loaded spool and no toolheads at all get a primary physical toolhead
            // at index 0, matching PrintersService.StagePrimaryToolhead.
            migrationBuilder.Sql(
                "INSERT INTO \"Toolheads\" (\"Id\", \"PrinterId\", \"Name\", \"Index\", \"IsPrimary\", "
                + "\"ToolheadType\", \"CumulativePrintHours\", \"UpdatedAt\") "
                + "SELECT " + NewGuidExpression + ", p.\"Id\", 'Extruder 1', 0, 1, 0, 0, " + UtcNowExpression + " "
                + "FROM \"Printers\" p WHERE p.\"CurrentSpoolId\" IS NOT NULL "
                + "AND NOT EXISTS (SELECT 1 FROM \"Toolheads\" t WHERE t.\"PrinterId\" = p.\"Id\");");

            // b/c. Copy the scalar onto the primary toolhead only when it is empty and no toolhead on
            //      another printer holds the spool (first printer by id wins a shared spool).
            migrationBuilder.Sql(
                "CREATE TEMP TABLE pf_spool_move AS "
                + "SELECT toolhead_id, spool_id, material FROM ("
                + "SELECT m.toolhead_id, m.spool_id, m.material, "
                + "ROW_NUMBER() OVER (PARTITION BY m.spool_id ORDER BY m.printer_id) AS rn FROM ("
                + "SELECT p.\"Id\" AS printer_id, p.\"CurrentSpoolId\" AS spool_id, "
                + "substr(p.\"CurrentMaterial\", 1, 64) AS material, "
                + PrimaryToolheadIdExpression + " AS toolhead_id "
                + "FROM \"Printers\" p WHERE p.\"CurrentSpoolId\" IS NOT NULL) m "
                + "JOIN \"Toolheads\" t ON t.\"Id\" = m.toolhead_id "
                + "WHERE t.\"CurrentSpoolId\" IS NULL "
                + "AND NOT EXISTS (SELECT 1 FROM \"Toolheads\" o WHERE o.\"CurrentSpoolId\" = m.spool_id "
                + "AND o.\"PrinterId\" <> m.printer_id)) "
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

            // Best effort: restore the scalar from the primary toolhead. Toolheads created or
            // promoted to primary by Up() are kept as-is because they may have been edited since.
            migrationBuilder.Sql(
                "UPDATE \"Printers\" AS p SET \"CurrentSpoolId\" = (SELECT t.\"CurrentSpoolId\" "
                + "FROM \"Toolheads\" t WHERE t.\"Id\" = " + PrimaryToolheadIdExpression + ");");
        }
    }
}
