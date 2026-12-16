using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CourtModerator.Api.Migrations;

/// <inheritdoc />
public partial class _20261216142812_AddCarrierStatus : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "CarrierErrorCode",
            table: "Messages",
            type: "int",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "CarrierStatus",
            table: "Messages",
            type: "nvarchar(max)",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "CarrierStatusAt",
            table: "Messages",
            type: "datetimeoffset",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "RelayMessageSid",
            table: "Messages",
            type: "nvarchar(450)",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_Messages_RelayMessageSid",
            table: "Messages",
            column: "RelayMessageSid",
            unique: true,
            filter: "[RelayMessageSid] IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Messages_RelayMessageSid",
            table: "Messages");

        migrationBuilder.DropColumn(
            name: "CarrierErrorCode",
            table: "Messages");

        migrationBuilder.DropColumn(
            name: "CarrierStatus",
            table: "Messages");

        migrationBuilder.DropColumn(
            name: "CarrierStatusAt",
            table: "Messages");

        migrationBuilder.DropColumn(
            name: "RelayMessageSid",
            table: "Messages");
    }
}
