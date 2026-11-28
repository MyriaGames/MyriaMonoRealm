using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Myria.Server.MonoRealm.Migrations
{
    /// <inheritdoc />
    public partial class DiscoveredWaypoints : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DiscoveredWaypoints",
                table: "Characters",
                type: "TEXT",
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DiscoveredWaypoints",
                table: "Characters");
        }
    }
}
