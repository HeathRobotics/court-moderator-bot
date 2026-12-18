using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CourtModerator.Api.Migrations;

/// <inheritdoc />
public partial class _20261218031257_AddCaseFacts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "AutoAnswerFactIds",
            table: "Messages",
            type: "nvarchar(max)",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "AutoAnswerText",
            table: "Messages",
            type: "nvarchar(max)",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "FactsAttempts",
            table: "Messages",
            type: "int",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "FactsExtractedAt",
            table: "Messages",
            type: "datetimeoffset",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "TimeZone",
            table: "Cases",
            type: "nvarchar(max)",
            nullable: false,
            defaultValue: "America/New_York");

        migrationBuilder.CreateTable(
            name: "CaseFacts",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                CaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Topic = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                SubjectPartyId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Kind = table.Column<string>(type: "nvarchar(max)", nullable: false),
                From = table.Column<DateOnly>(type: "date", nullable: true),
                To = table.Column<DateOnly>(type: "date", nullable: true),
                Recurrence = table.Column<string>(type: "nvarchar(max)", nullable: true),
                TimeRange = table.Column<string>(type: "nvarchar(max)", nullable: true),
                Details = table.Column<string>(type: "nvarchar(max)", nullable: false),
                Amount = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: true),
                Currency = table.Column<string>(type: "nvarchar(max)", nullable: true),
                State = table.Column<string>(type: "nvarchar(450)", nullable: false),
                SupersededByFactId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                SourceMessageId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                SourceSentAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                ModelId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                ExtractedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CaseFacts", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_CaseFacts_CaseId_Topic_SubjectPartyId_State",
            table: "CaseFacts",
            columns: new[] { "CaseId", "Topic", "SubjectPartyId", "State" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "CaseFacts");

        migrationBuilder.DropColumn(
            name: "AutoAnswerFactIds",
            table: "Messages");

        migrationBuilder.DropColumn(
            name: "AutoAnswerText",
            table: "Messages");

        migrationBuilder.DropColumn(
            name: "FactsAttempts",
            table: "Messages");

        migrationBuilder.DropColumn(
            name: "FactsExtractedAt",
            table: "Messages");

        migrationBuilder.DropColumn(
            name: "TimeZone",
            table: "Cases");
    }
}
