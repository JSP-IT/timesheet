using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Timesheet.Migrations.Postgres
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
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceId",
                table: "Projects",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceTitle",
                table: "Projects",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceUrl",
                table: "Projects",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceId",
                table: "Customers",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceTitle",
                table: "Customers",
                type: "character varying(200)",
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
