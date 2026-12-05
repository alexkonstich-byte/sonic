using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sonic.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class RemoveLibrary : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Tracks_DateAdded",
                table: "Tracks");

            migrationBuilder.DropColumn(
                name: "IsFavorite",
                table: "Tracks");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsFavorite",
                table: "Tracks",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_Tracks_DateAdded",
                table: "Tracks",
                column: "DateAdded");
        }
    }
}
