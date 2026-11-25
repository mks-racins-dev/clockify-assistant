using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ClockifyAssistant.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ActiveDate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateOnly>(
                name: "ActiveDate",
                table: "UserSettings",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "ActiveDateSetOn",
                table: "UserSettings",
                type: "date",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ActiveDate",
                table: "UserSettings");

            migrationBuilder.DropColumn(
                name: "ActiveDateSetOn",
                table: "UserSettings");
        }
    }
}
