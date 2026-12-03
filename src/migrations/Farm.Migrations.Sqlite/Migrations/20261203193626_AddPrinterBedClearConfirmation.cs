using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Farm.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddPrinterBedClearConfirmation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ConfirmedAfterPrintJobId",
                table: "BedClearEvaluations",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ConfirmsPrinterBedClear",
                table: "BedClearEvaluations",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_BedClearEvaluations_PrinterConfirmation",
                table: "BedClearEvaluations",
                columns: new[] { "PrinterId", "ConfirmsPrinterBedClear", "AcknowledgedAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_BedClearEvaluations_PrinterConfirmation",
                table: "BedClearEvaluations");

            migrationBuilder.DropColumn(
                name: "ConfirmedAfterPrintJobId",
                table: "BedClearEvaluations");

            migrationBuilder.DropColumn(
                name: "ConfirmsPrinterBedClear",
                table: "BedClearEvaluations");
        }
    }
}
