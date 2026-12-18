using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Farm.Migrations.SqlServer.Migrations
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
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "IdleAbsenceObservationCount",
                table: "QueueDispatchAttempts",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "IdleAbsenceProofBlocked",
                table: "QueueDispatchAttempts",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "IdleAbsenceWindowStartedAtUtc",
                table: "QueueDispatchAttempts",
                type: "datetime2",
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
