using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CourtModerator.Api.Migrations;

/// <inheritdoc />
public partial class _20261218030716_AddJoinAttemptUser : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "UserId",
            table: "JoinAttempts",
            type: "uniqueidentifier",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_JoinAttempts_UserId_At",
            table: "JoinAttempts",
            columns: new[] { "UserId", "At" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_JoinAttempts_UserId_At",
            table: "JoinAttempts");

        migrationBuilder.DropColumn(
            name: "UserId",
            table: "JoinAttempts");
    }
}
