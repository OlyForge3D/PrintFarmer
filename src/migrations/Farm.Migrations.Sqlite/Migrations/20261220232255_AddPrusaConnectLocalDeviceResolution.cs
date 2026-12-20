using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Farm.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddPrusaConnectLocalDeviceResolution : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ResolvedAtUtc",
                table: "PrusaConnectLocalDevices",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ResolvedBy",
                table: "PrusaConnectLocalDevices",
                type: "TEXT",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RollbackSnapshot",
                table: "PrusaConnectLocalDevices",
                type: "TEXT",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PrusaConnectLocalResolutionAuditEntries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OccurredAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Actor = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    Action = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    ServerId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ServerName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    DeviceId = table.Column<Guid>(type: "TEXT", nullable: false),
                    DeviceName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    PrinterId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PrinterName = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    PreviousBackend = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    NewBackend = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrusaConnectLocalResolutionAuditEntries", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PrusaConnectLocalResolutionAuditEntries_OccurredAtUtc",
                table: "PrusaConnectLocalResolutionAuditEntries",
                column: "OccurredAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_PrusaConnectLocalResolutionAuditEntries_PrinterId",
                table: "PrusaConnectLocalResolutionAuditEntries",
                column: "PrinterId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PrusaConnectLocalResolutionAuditEntries");

            migrationBuilder.DropColumn(
                name: "ResolvedAtUtc",
                table: "PrusaConnectLocalDevices");

            migrationBuilder.DropColumn(
                name: "ResolvedBy",
                table: "PrusaConnectLocalDevices");

            migrationBuilder.DropColumn(
                name: "RollbackSnapshot",
                table: "PrusaConnectLocalDevices");
        }
    }
}
