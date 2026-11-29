using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Myria.Server.MonoRealm.Migrations
{
    /// <inheritdoc />
    public partial class GuildApplications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "ApplicationsOpen",
                table: "Guilds",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);   // guilds founded before this slice stay open to applications

            migrationBuilder.AddColumn<long>(
                name: "Treasury",
                table: "Guilds",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<bool>(
                name: "AsRookie",
                table: "GuildInvites",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "GuildApplications",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    GuildId = table.Column<int>(type: "INTEGER", nullable: false),
                    ApplicantCharacterId = table.Column<int>(type: "INTEGER", nullable: false),
                    Message = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GuildApplications", x => x.Id);
                    table.ForeignKey(
                        name: "FK_GuildApplications_Characters_ApplicantCharacterId",
                        column: x => x.ApplicantCharacterId,
                        principalTable: "Characters",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_GuildApplications_Guilds_GuildId",
                        column: x => x.GuildId,
                        principalTable: "Guilds",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GuildApplications_ApplicantCharacterId",
                table: "GuildApplications",
                column: "ApplicantCharacterId");

            migrationBuilder.CreateIndex(
                name: "IX_GuildApplications_GuildId_ApplicantCharacterId",
                table: "GuildApplications",
                columns: new[] { "GuildId", "ApplicantCharacterId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "GuildApplications");

            migrationBuilder.DropColumn(
                name: "ApplicationsOpen",
                table: "Guilds");

            migrationBuilder.DropColumn(
                name: "Treasury",
                table: "Guilds");

            migrationBuilder.DropColumn(
                name: "AsRookie",
                table: "GuildInvites");
        }
    }
}
