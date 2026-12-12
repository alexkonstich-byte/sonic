using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sonic.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddPlaylistTags : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<uint>(
                name: "Hints_DiscNumber",
                table: "Downloads",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Hints_PlaylistId",
                table: "Downloads",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Hints_PlaylistName",
                table: "Downloads",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<uint>(
                name: "Hints_PlaylistPosition",
                table: "Downloads",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Hints_DiscNumber",
                table: "Downloads");

            migrationBuilder.DropColumn(
                name: "Hints_PlaylistId",
                table: "Downloads");

            migrationBuilder.DropColumn(
                name: "Hints_PlaylistName",
                table: "Downloads");

            migrationBuilder.DropColumn(
                name: "Hints_PlaylistPosition",
                table: "Downloads");
        }
    }
}
