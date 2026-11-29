using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Myria.Server.MonoRealm.Migrations
{
    /// <inheritdoc />
    public partial class GuildHalls : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "GuildHalls",
                columns: table => new
                {
                    GuildId = table.Column<int>(type: "INTEGER", nullable: false),
                    Type = table.Column<int>(type: "INTEGER", nullable: false),
                    Plot = table.Column<int>(type: "INTEGER", nullable: false),
                    DoorX = table.Column<float>(type: "REAL", nullable: false),
                    DoorZ = table.Column<float>(type: "REAL", nullable: false),
                    DoorRoomId = table.Column<int>(type: "INTEGER", nullable: true),
                    AcquiredAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GuildHalls", x => x.GuildId);
                    table.ForeignKey(
                        name: "FK_GuildHalls_Guilds_GuildId",
                        column: x => x.GuildId,
                        principalTable: "Guilds",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "GuildHallRooms",
                columns: table => new
                {
                    GuildId = table.Column<int>(type: "INTEGER", nullable: false),
                    Room = table.Column<int>(type: "INTEGER", nullable: false),
                    MinRank = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GuildHallRooms", x => new { x.GuildId, x.Room });
                    table.ForeignKey(
                        name: "FK_GuildHallRooms_GuildHalls_GuildId",
                        column: x => x.GuildId,
                        principalTable: "GuildHalls",
                        principalColumn: "GuildId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GuildHalls_Plot",
                table: "GuildHalls",
                column: "Plot",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "GuildHallRooms");

            migrationBuilder.DropTable(
                name: "GuildHalls");
        }
    }
}
