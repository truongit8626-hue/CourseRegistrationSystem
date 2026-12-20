using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Registration.API.Migrations
{
    /// <inheritdoc />
    public partial class AddRegistrationReservationWorkflow : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_Registrations_Active_Student_CourseSection",
                table: "Registrations");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Registrations_Status",
                table: "Registrations");

            migrationBuilder.AddColumn<Guid>(
                name: "ReservationId",
                table: "Registrations",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "UX_Registrations_NonTerminal_Student_CourseSection",
                table: "Registrations",
                columns: new[] { "StudentId", "CourseSectionId" },
                unique: true,
                filter: "[Status] IN (0, 1, 3)");

            migrationBuilder.CreateIndex(
                name: "UX_Registrations_ReservationId",
                table: "Registrations",
                column: "ReservationId",
                unique: true,
                filter: "[ReservationId] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Registrations_Status",
                table: "Registrations",
                sql: "[Status] IN (0, 1, 2, 3)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_Registrations_NonTerminal_Student_CourseSection",
                table: "Registrations");

            migrationBuilder.DropIndex(
                name: "UX_Registrations_ReservationId",
                table: "Registrations");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Registrations_Status",
                table: "Registrations");

            migrationBuilder.DropColumn(
                name: "ReservationId",
                table: "Registrations");

            migrationBuilder.CreateIndex(
                name: "UX_Registrations_Active_Student_CourseSection",
                table: "Registrations",
                columns: new[] { "StudentId", "CourseSectionId" },
                unique: true,
                filter: "[Status] = 1");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Registrations_Status",
                table: "Registrations",
                sql: "[Status] IN (1, 2)");
        }
    }
}
