using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lavari.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddLineItemImageImportWork : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "JobLineItemId",
                table: "ImageAssociations",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "LineItemImageImportWork",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    JobLineItemId = table.Column<Guid>(type: "TEXT", nullable: false),
                    JobId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ClientId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ProductId = table.Column<Guid>(type: "TEXT", nullable: true),
                    InitiatingUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CorrelationId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    LineItemTitle = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    SourceImageUrlsJson = table.Column<string>(type: "TEXT", nullable: false),
                    ImportedResultsJson = table.Column<string>(type: "TEXT", nullable: false),
                    PrimaryImageLinked = table.Column<bool>(type: "INTEGER", nullable: false),
                    State = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    AttemptCount = table.Column<int>(type: "INTEGER", nullable: false),
                    MaxAttempts = table.Column<int>(type: "INTEGER", nullable: false),
                    NextAttemptAtUtc = table.Column<string>(type: "TEXT", nullable: false),
                    LeaseExpiresAtUtc = table.Column<string>(type: "TEXT", nullable: true),
                    WorkerClaimId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    LastErrorSummary = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    CreatedAtUtc = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAtUtc = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    DeletedAtUtc = table.Column<string>(type: "TEXT", nullable: true),
                    DeletedBy = table.Column<string>(type: "TEXT", nullable: true),
                    ConcurrencyToken = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LineItemImageImportWork", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ImageAssociations_JobLineItemId",
                table: "ImageAssociations",
                column: "JobLineItemId");

            migrationBuilder.CreateIndex(
                name: "IX_LineItemImageImportWork_JobLineItemId",
                table: "LineItemImageImportWork",
                column: "JobLineItemId");

            migrationBuilder.CreateIndex(
                name: "IX_LineItemImageImportWork_State_NextAttemptAtUtc",
                table: "LineItemImageImportWork",
                columns: new[] { "State", "NextAttemptAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LineItemImageImportWork");

            migrationBuilder.DropIndex(
                name: "IX_ImageAssociations_JobLineItemId",
                table: "ImageAssociations");

            migrationBuilder.DropColumn(
                name: "JobLineItemId",
                table: "ImageAssociations");
        }
    }
}
