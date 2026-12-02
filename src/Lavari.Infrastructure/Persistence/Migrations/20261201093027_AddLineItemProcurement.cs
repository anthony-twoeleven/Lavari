using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lavari.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddLineItemProcurement : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "LineItemProcurements",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    JobLineItemId = table.Column<Guid>(type: "TEXT", nullable: false),
                    IsProcured = table.Column<bool>(type: "INTEGER", nullable: false),
                    ProcurementNotes = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    IsUnavailable = table.Column<bool>(type: "INTEGER", nullable: false),
                    UnavailableReason = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    EstimatedArrivalDate = table.Column<DateOnly>(type: "TEXT", nullable: true),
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
                    table.PrimaryKey("PK_LineItemProcurements", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LineItemProcurements_JobLineItems_JobLineItemId",
                        column: x => x.JobLineItemId,
                        principalTable: "JobLineItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_LineItemProcurements_JobLineItemId",
                table: "LineItemProcurements",
                column: "JobLineItemId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("Rolling back this migration would delete procurement history.");
        }
    }
}
