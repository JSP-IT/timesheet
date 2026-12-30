using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Timesheet.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class AppLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SourceApp",
                table: "Projects",
                type: "TEXT",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceId",
                table: "Projects",
                type: "TEXT",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceTitle",
                table: "Projects",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceUrl",
                table: "Projects",
                type: "TEXT",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceId",
                table: "Customers",
                type: "TEXT",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceTitle",
                table: "Customers",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Projects_SourceApp_SourceId",
                table: "Projects",
                columns: new[] { "SourceApp", "SourceId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Projects_SourceApp_SourceId",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "SourceApp",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "SourceId",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "SourceTitle",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "SourceUrl",
                table: "Projects");

            migrationBuilder.DropColumn(
                name: "SourceId",
                table: "Customers");

            migrationBuilder.DropColumn(
                name: "SourceTitle",
                table: "Customers");
        }
    }
}
