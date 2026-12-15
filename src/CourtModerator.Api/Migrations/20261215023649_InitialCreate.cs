using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CourtModerator.Api.Migrations;

/// <inheritdoc />
public partial class _20261215023649_InitialCreate : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Cases",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                Status = table.Column<string>(type: "nvarchar(max)", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Cases", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "CaseNumbers",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                CaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                TwilioNumberE164 = table.Column<string>(type: "nvarchar(450)", nullable: false),
                MessagingServiceSid = table.Column<string>(type: "nvarchar(max)", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CaseNumbers", x => x.Id);
                table.ForeignKey(
                    name: "FK_CaseNumbers_Cases_CaseId",
                    column: x => x.CaseId,
                    principalTable: "Cases",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Parties",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                CaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                DisplayName = table.Column<string>(type: "nvarchar(max)", nullable: false),
                PhoneE164 = table.Column<string>(type: "nvarchar(max)", nullable: false),
                Role = table.Column<string>(type: "nvarchar(max)", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Parties", x => x.Id);
                table.ForeignKey(
                    name: "FK_Parties_Cases_CaseId",
                    column: x => x.CaseId,
                    principalTable: "Cases",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Messages",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                CaseId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                FromPartyId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                ToPartyId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                ProviderMessageSid = table.Column<string>(type: "nvarchar(450)", nullable: true),
                OriginalText = table.Column<string>(type: "nvarchar(max)", nullable: false),
                FinalText = table.Column<string>(type: "nvarchar(max)", nullable: true),
                Authorship = table.Column<string>(type: "nvarchar(max)", nullable: false),
                Tier = table.Column<string>(type: "nvarchar(max)", nullable: true),
                DeliveryState = table.Column<string>(type: "nvarchar(max)", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                DeliveredAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Messages", x => x.Id);
                table.ForeignKey(
                    name: "FK_Messages_Cases_CaseId",
                    column: x => x.CaseId,
                    principalTable: "Cases",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_Messages_Parties_FromPartyId",
                    column: x => x.FromPartyId,
                    principalTable: "Parties",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_Messages_Parties_ToPartyId",
                    column: x => x.ToPartyId,
                    principalTable: "Parties",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "ModerationDecisions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                MessageId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Tier = table.Column<string>(type: "nvarchar(max)", nullable: false),
                Relevant = table.Column<bool>(type: "bit", nullable: false),
                Rationale = table.Column<string>(type: "nvarchar(max)", nullable: false),
                SuggestedRewrite = table.Column<string>(type: "nvarchar(max)", nullable: true),
                ModelId = table.Column<string>(type: "nvarchar(max)", nullable: false),
                RawJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ModerationDecisions", x => x.Id);
                table.ForeignKey(
                    name: "FK_ModerationDecisions_Messages_MessageId",
                    column: x => x.MessageId,
                    principalTable: "Messages",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_CaseNumbers_CaseId",
            table: "CaseNumbers",
            column: "CaseId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_CaseNumbers_TwilioNumberE164",
            table: "CaseNumbers",
            column: "TwilioNumberE164",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Messages_CaseId",
            table: "Messages",
            column: "CaseId");

        migrationBuilder.CreateIndex(
            name: "IX_Messages_FromPartyId",
            table: "Messages",
            column: "FromPartyId");

        migrationBuilder.CreateIndex(
            name: "IX_Messages_ProviderMessageSid",
            table: "Messages",
            column: "ProviderMessageSid",
            unique: true,
            filter: "[ProviderMessageSid] IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Messages_ToPartyId",
            table: "Messages",
            column: "ToPartyId");

        migrationBuilder.CreateIndex(
            name: "IX_ModerationDecisions_MessageId",
            table: "ModerationDecisions",
            column: "MessageId");

        migrationBuilder.CreateIndex(
            name: "IX_Parties_CaseId",
            table: "Parties",
            column: "CaseId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "CaseNumbers");

        migrationBuilder.DropTable(
            name: "ModerationDecisions");

        migrationBuilder.DropTable(
            name: "Messages");

        migrationBuilder.DropTable(
            name: "Parties");

        migrationBuilder.DropTable(
            name: "Cases");
    }
}
