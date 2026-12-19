using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Farm.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class AddPrusaConnectLocalServers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PrusaConnectLocalServers",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    BaseUrl = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    EncryptedApiKey = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    IsEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    AutoEnrollEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastSyncAttemptAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastSyncSucceededAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastSyncError = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrusaConnectLocalServers", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PrusaConnectLocalDevices",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ServerId = table.Column<Guid>(type: "uuid", nullable: false),
                    DeviceId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Model = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Serial = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Firmware = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Connected = table.Column<bool>(type: "boolean", nullable: false),
                    PresentOnServer = table.Column<bool>(type: "boolean", nullable: false),
                    FirstSeenAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastSeenAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    State = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    StateDetail = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    PrinterId = table.Column<Guid>(type: "uuid", nullable: true),
                    ConflictPrinterId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrusaConnectLocalDevices", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PrusaConnectLocalDevices_Printers_PrinterId",
                        column: x => x.PrinterId,
                        principalTable: "Printers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_PrusaConnectLocalDevices_PrusaConnectLocalServers_ServerId",
                        column: x => x.ServerId,
                        principalTable: "PrusaConnectLocalServers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PrusaConnectLocalDevices_PrinterId",
                table: "PrusaConnectLocalDevices",
                column: "PrinterId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PrusaConnectLocalDevices_Serial",
                table: "PrusaConnectLocalDevices",
                column: "Serial");

            migrationBuilder.CreateIndex(
                name: "IX_PrusaConnectLocalDevices_ServerId_DeviceId",
                table: "PrusaConnectLocalDevices",
                columns: new[] { "ServerId", "DeviceId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PrusaConnectLocalServers_BaseUrl",
                table: "PrusaConnectLocalServers",
                column: "BaseUrl",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PrusaConnectLocalDevices");

            migrationBuilder.DropTable(
                name: "PrusaConnectLocalServers");
        }
    }
}
