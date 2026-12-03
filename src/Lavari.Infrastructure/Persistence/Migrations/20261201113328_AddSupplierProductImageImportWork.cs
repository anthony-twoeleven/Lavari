using System;
using Lavari.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lavari.Infrastructure.Persistence.Migrations
{
    [DbContext(typeof(LavariDbContext))]
    [Migration("20261201113328_AddSupplierProductImageImportWork")]
    public partial class AddSupplierProductImageImportWork : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SupplierProductImageImportWork",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ProductId = table.Column<Guid>(type: "TEXT", nullable: false),
                    InitiatingUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CorrelationId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    ProductTitle = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    SourceImageUrlsJson = table.Column<string>(type: "TEXT", nullable: false),
                    ImportedResultsJson = table.Column<string>(type: "TEXT", nullable: false),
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
                constraints: table => table.PrimaryKey("PK_SupplierProductImageImportWork", x => x.Id));

            migrationBuilder.CreateIndex(
                name: "IX_SupplierProductImageImportWork_ProductId",
                table: "SupplierProductImageImportWork",
                column: "ProductId");

            migrationBuilder.CreateIndex(
                name: "IX_SupplierProductImageImportWork_State_NextAttemptAtUtc",
                table: "SupplierProductImageImportWork",
                columns: new[] { "State", "NextAttemptAtUtc" });
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "SupplierProductImageImportWork");
        }

        protected override void BuildTargetModel(Microsoft.EntityFrameworkCore.ModelBuilder modelBuilder)
        {
            modelBuilder.Entity("Lavari.Infrastructure.Persistence.Entities.SupplierProductImageImportWorkEntity", b =>
            {
                b.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("TEXT");
                b.Property<int>("AttemptCount").HasColumnType("INTEGER");
                b.Property<string>("ConcurrencyToken").IsConcurrencyToken().IsRequired().HasMaxLength(64).HasColumnType("TEXT");
                b.Property<string>("CorrelationId").IsRequired().HasMaxLength(128).HasColumnType("TEXT");
                b.Property<string>("CreatedAtUtc").IsRequired().HasColumnType("TEXT");
                b.Property<string>("CreatedBy").IsRequired().HasColumnType("TEXT");
                b.Property<string>("DeletedAtUtc").HasColumnType("TEXT");
                b.Property<string>("DeletedBy").HasColumnType("TEXT");
                b.Property<string>("ImportedResultsJson").IsRequired().HasColumnType("TEXT");
                b.Property<Guid>("InitiatingUserId").HasColumnType("TEXT");
                b.Property<string>("LastErrorSummary").HasMaxLength(500).HasColumnType("TEXT");
                b.Property<string>("LeaseExpiresAtUtc").HasColumnType("TEXT");
                b.Property<int>("MaxAttempts").HasColumnType("INTEGER");
                b.Property<string>("NextAttemptAtUtc").IsRequired().HasColumnType("TEXT");
                b.Property<Guid>("ProductId").HasColumnType("TEXT");
                b.Property<string>("ProductTitle").IsRequired().HasMaxLength(500).HasColumnType("TEXT");
                b.Property<string>("SourceImageUrlsJson").IsRequired().HasColumnType("TEXT");
                b.Property<string>("State").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
                b.Property<string>("UpdatedAtUtc").IsRequired().HasColumnType("TEXT");
                b.Property<string>("UpdatedBy").IsRequired().HasColumnType("TEXT");
                b.Property<string>("WorkerClaimId").HasMaxLength(64).HasColumnType("TEXT");
                b.HasKey("Id");
                b.HasIndex("ProductId");
                b.HasIndex("State", "NextAttemptAtUtc");
                b.ToTable("SupplierProductImageImportWork");
            });
        }
    }
}
