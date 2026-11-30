using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Myria.Server.MonoRealm.Migrations
{
    /// <inheritdoc />
    public partial class NameKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "NameKey",
                table: "Guilds",
                type: "TEXT",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NameKey",
                table: "Characters",
                type: "TEXT",
                maxLength: 120,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Guilds_NameKey",
                table: "Guilds",
                column: "NameKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Characters_NameKey",
                table: "Characters",
                column: "NameKey",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Guilds_NameKey",
                table: "Guilds");

            migrationBuilder.DropIndex(
                name: "IX_Characters_NameKey",
                table: "Characters");

            migrationBuilder.DropColumn(
                name: "NameKey",
                table: "Guilds");

            migrationBuilder.DropColumn(
                name: "NameKey",
                table: "Characters");
        }
    }
}
