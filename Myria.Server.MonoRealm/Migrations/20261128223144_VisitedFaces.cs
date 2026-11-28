using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Myria.Server.MonoRealm.Migrations
{
    /// <inheritdoc />
    public partial class VisitedFaces : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "VisitedFaces",
                table: "Characters",
                type: "TEXT",
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "VisitedFaces",
                table: "Characters");
        }
    }
}
