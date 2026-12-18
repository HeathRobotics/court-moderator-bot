using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CourtModerator.Api.Migrations;

/// <inheritdoc />
public partial class _20261218074950_AddFactRetryBackoff : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "AutoAnswerSource",
            table: "Messages",
            type: "nvarchar(max)",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "FactsNextAttemptAt",
            table: "Messages",
            type: "datetimeoffset",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "AcceptedMessageId",
            table: "CaseFacts",
            type: "uniqueidentifier",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "AutoAnswerSource",
            table: "Messages");

        migrationBuilder.DropColumn(
            name: "FactsNextAttemptAt",
            table: "Messages");

        migrationBuilder.DropColumn(
            name: "AcceptedMessageId",
            table: "CaseFacts");
    }
}
