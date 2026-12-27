using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BackupManager.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddScanIgnoreSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "RespectIgnoreFiles",
                table: "BackupRules",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "SkipVcs",
                table: "BackupRules",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RespectIgnoreFiles",
                table: "BackupRules");

            migrationBuilder.DropColumn(
                name: "SkipVcs",
                table: "BackupRules");
        }
    }
}