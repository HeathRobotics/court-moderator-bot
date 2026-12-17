using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CourtModerator.Api.Migrations;

/// <inheritdoc />
public partial class _20261217224324_AddJoinAttemptIp : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ClientIp",
            table: "JoinAttempts",
            type: "nvarchar(450)",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_JoinAttempts_ClientIp_At",
            table: "JoinAttempts",
            columns: new[] { "ClientIp", "At" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_JoinAttempts_ClientIp_At",
            table: "JoinAttempts");

        migrationBuilder.DropColumn(
            name: "ClientIp",
            table: "JoinAttempts");
    }
}
