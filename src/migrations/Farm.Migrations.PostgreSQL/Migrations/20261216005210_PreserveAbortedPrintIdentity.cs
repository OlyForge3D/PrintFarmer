using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Farm.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class PreserveAbortedPrintIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PrinterEndpointHashAtClaim",
                table: "QueueDispatchAttempts",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AbortedBackendJobId",
                table: "JobStateHistories",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AbortedPrinterId",
                table: "JobStateHistories",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "AbortedStartMax",
                table: "JobStateHistories",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "AbortedStartMin",
                table: "JobStateHistories",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_JobStateHistories_AbortedPrinterId_AbortedBackendJobId",
                table: "JobStateHistories",
                columns: new[] { "AbortedPrinterId", "AbortedBackendJobId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_JobStateHistories_AbortedPrinterId_AbortedBackendJobId",
                table: "JobStateHistories");

            migrationBuilder.DropColumn(
                name: "PrinterEndpointHashAtClaim",
                table: "QueueDispatchAttempts");

            migrationBuilder.DropColumn(
                name: "AbortedBackendJobId",
                table: "JobStateHistories");

            migrationBuilder.DropColumn(
                name: "AbortedPrinterId",
                table: "JobStateHistories");

            migrationBuilder.DropColumn(
                name: "AbortedStartMax",
                table: "JobStateHistories");

            migrationBuilder.DropColumn(
                name: "AbortedStartMin",
                table: "JobStateHistories");
        }
    }
}
