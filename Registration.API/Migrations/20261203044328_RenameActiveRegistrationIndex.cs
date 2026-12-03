using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Registration.API.Migrations
{
    /// <inheritdoc />
    public partial class RenameActiveRegistrationIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameIndex(
                name: "IX_Registrations_StudentId_CourseSectionId",
                table: "Registrations",
                newName: "UX_Registrations_Active_Student_CourseSection");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameIndex(
                name: "UX_Registrations_Active_Student_CourseSection",
                table: "Registrations",
                newName: "IX_Registrations_StudentId_CourseSectionId");
        }
    }
}
