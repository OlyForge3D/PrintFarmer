using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Farm.Migrations.PostgreSQL.Migrations
{
    /// <inheritdoc />
    public partial class AddIdleAbsenceReconciliationWindow : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "IdleAbsenceLastObservedAtUtc",
                table: "QueueDispatchAttempts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "IdleAbsenceObservationCount",
                table: "QueueDispatchAttempts",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "IdleAbsenceProofBlocked",
                table: "QueueDispatchAttempts",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "IdleAbsenceWindowStartedAtUtc",
                table: "QueueDispatchAttempts",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IdleAbsenceLastObservedAtUtc",
                table: "QueueDispatchAttempts");

            migrationBuilder.DropColumn(
                name: "IdleAbsenceObservationCount",
                table: "QueueDispatchAttempts");

            migrationBuilder.DropColumn(
                name: "IdleAbsenceProofBlocked",
                table: "QueueDispatchAttempts");

            migrationBuilder.DropColumn(
                name: "IdleAbsenceWindowStartedAtUtc",
                table: "QueueDispatchAttempts");
        }
    }
}
