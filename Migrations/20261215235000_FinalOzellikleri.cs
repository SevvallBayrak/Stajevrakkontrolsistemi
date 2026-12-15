using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace StajEvrak.Migrations
{
    /// <inheritdoc />
    public partial class FinalOzellikleri : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "google_form_log",
                table: "applications",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "google_form_submitted",
                table: "applications",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "google_form_submitted_at",
                table: "applications",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "submitted_at",
                table: "applications",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "submitted_to_admin",
                table: "applications",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "google_form_log",
                table: "applications");

            migrationBuilder.DropColumn(
                name: "google_form_submitted",
                table: "applications");

            migrationBuilder.DropColumn(
                name: "google_form_submitted_at",
                table: "applications");

            migrationBuilder.DropColumn(
                name: "submitted_at",
                table: "applications");

            migrationBuilder.DropColumn(
                name: "submitted_to_admin",
                table: "applications");
        }
    }
}
