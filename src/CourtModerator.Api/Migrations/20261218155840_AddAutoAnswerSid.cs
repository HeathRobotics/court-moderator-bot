using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CourtModerator.Api.Migrations;

/// <inheritdoc />
public partial class _20261218155840_AddAutoAnswerSid : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "AutoAnswerSid",
            table: "Messages",
            type: "nvarchar(450)",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_Messages_AutoAnswerSid",
            table: "Messages",
            column: "AutoAnswerSid",
            unique: true,
            filter: "[AutoAnswerSid] IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Messages_AutoAnswerSid",
            table: "Messages");

        migrationBuilder.DropColumn(
            name: "AutoAnswerSid",
            table: "Messages");
    }
}
