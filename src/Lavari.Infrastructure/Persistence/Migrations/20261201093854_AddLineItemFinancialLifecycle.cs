using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lavari.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddLineItemFinancialLifecycle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "InvoicePayments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    FinancialDocumentId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PaidAtUtc = table.Column<string>(type: "TEXT", nullable: false),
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
                    table.PrimaryKey("PK_InvoicePayments", x => x.Id);
                    table.ForeignKey(
                        name: "FK_InvoicePayments_FinancialDocuments_FinancialDocumentId",
                        column: x => x.FinancialDocumentId,
                        principalTable: "FinancialDocuments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "LineItemFinancialLinks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    JobLineItemId = table.Column<Guid>(type: "TEXT", nullable: false),
                    FinancialDocumentId = table.Column<Guid>(type: "TEXT", nullable: false),
                    SourceEntityVersion = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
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
                    table.PrimaryKey("PK_LineItemFinancialLinks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LineItemFinancialLinks_FinancialDocuments_FinancialDocumentId",
                        column: x => x.FinancialDocumentId,
                        principalTable: "FinancialDocuments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_LineItemFinancialLinks_JobLineItems_JobLineItemId",
                        column: x => x.JobLineItemId,
                        principalTable: "JobLineItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "LineItemQuoteSettings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    JobLineItemId = table.Column<Guid>(type: "TEXT", nullable: false),
                    DoNotQuote = table.Column<bool>(type: "INTEGER", nullable: false),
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
                    table.PrimaryKey("PK_LineItemQuoteSettings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LineItemQuoteSettings_JobLineItems_JobLineItemId",
                        column: x => x.JobLineItemId,
                        principalTable: "JobLineItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_InvoicePayments_FinancialDocumentId",
                table: "InvoicePayments",
                column: "FinancialDocumentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LineItemFinancialLinks_FinancialDocumentId_JobLineItemId",
                table: "LineItemFinancialLinks",
                columns: new[] { "FinancialDocumentId", "JobLineItemId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LineItemFinancialLinks_JobLineItemId",
                table: "LineItemFinancialLinks",
                column: "JobLineItemId");

            migrationBuilder.CreateIndex(
                name: "IX_LineItemQuoteSettings_JobLineItemId",
                table: "LineItemQuoteSettings",
                column: "JobLineItemId",
                unique: true);

            migrationBuilder.Sql("""
                INSERT INTO "LineItemFinancialLinks"
                    ("Id", "JobLineItemId", "FinancialDocumentId", "SourceEntityVersion", "CreatedAtUtc", "CreatedBy",
                     "UpdatedAtUtc", "UpdatedBy", "DeletedAtUtc", "DeletedBy", "ConcurrencyToken")
                SELECT upper(hex(randomblob(4)) || '-' || hex(randomblob(2)) || '-' || hex(randomblob(2)) || '-' ||
                             hex(randomblob(2)) || '-' || hex(randomblob(6))),
                       i."Id", d."Id",
                       CASE WHEN count(DISTINCT coalesce(l."SourceEntityVersion", '')) = 1
                            THEN min(coalesce(l."SourceEntityVersion", '')) ELSE '' END,
                       strftime('%Y-%m-%dT%H:%M:%fZ', 'now'), 'system:financial-link-migration',
                       strftime('%Y-%m-%dT%H:%M:%fZ', 'now'), 'system:financial-link-migration',
                       NULL, NULL, lower(hex(randomblob(16)))
                FROM "FinancialDocumentLines" l
                JOIN "FinancialDocuments" d ON d."Id" = l."FinancialDocumentId"
                JOIN "JobLineItems" i ON i."Id" = l."SourceEntityId" AND i."JobId" = d."JobId"
                WHERE d."Status" = 'Issued' AND l."DeletedAtUtc" IS NULL AND l."LineSourceType" = 'JobLineItem'
                GROUP BY i."Id", d."Id";
                """);
            migrationBuilder.Sql("""
                INSERT INTO "AuditEntries"
                    ("Id", "EntityType", "EntityId", "Operation", "OccurredAtUtc", "ActorId", "ActorDisplayName",
                     "CorrelationId", "TransactionId", "SchemaVersion", "BeforeJson", "AfterJson")
                SELECT upper(hex(randomblob(4)) || '-' || hex(randomblob(2)) || '-' || hex(randomblob(2)) || '-' ||
                             hex(randomblob(2)) || '-' || hex(randomblob(6))),
                       'LineItemFinancialLinkEntity', lower("Id"), 'Insert', "CreatedAtUtc",
                       'system:financial-link-migration', 'Financial link migration',
                       'financial-link-migration', lower(hex(randomblob(16))), 1, NULL,
                       json_object('Id', lower("Id"), 'JobLineItemId', lower("JobLineItemId"),
                                   'FinancialDocumentId', lower("FinancialDocumentId"), 'SourceEntityVersion', "SourceEntityVersion",
                                   'CreatedAtUtc', "CreatedAtUtc", 'CreatedBy', "CreatedBy", 'UpdatedAtUtc', "UpdatedAtUtc",
                                   'UpdatedBy', "UpdatedBy", 'DeletedAtUtc', NULL, 'DeletedBy', NULL,
                                   'ConcurrencyToken', "ConcurrencyToken")
                FROM "LineItemFinancialLinks"
                WHERE "CreatedBy" = 'system:financial-link-migration';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("Rolling back this migration would delete financial lifecycle history.");
        }
    }
}
