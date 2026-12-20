using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Farm.Migrations.SqlServer.Migrations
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
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ResolvedBy",
                table: "PrusaConnectLocalDevices",
                type: "nvarchar(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RollbackSnapshot",
                table: "PrusaConnectLocalDevices",
                type: "nvarchar(4000)",
                maxLength: 4000,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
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
