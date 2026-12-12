using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sonic.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddDownloadSequence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SequenceKey",
                table: "Downloads",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SequenceKey",
                table: "Downloads");
        }
    }
}
