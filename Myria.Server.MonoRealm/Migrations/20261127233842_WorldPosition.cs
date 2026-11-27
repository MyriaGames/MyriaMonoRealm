using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Myria.Server.MonoRealm.Migrations
{
    /// <inheritdoc />
    public partial class WorldPosition : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<float>(
                name: "PosX",
                table: "Characters",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<float>(
                name: "PosZ",
                table: "Characters",
                type: "REAL",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PosX",
                table: "Characters");

            migrationBuilder.DropColumn(
                name: "PosZ",
                table: "Characters");
        }
    }
}
