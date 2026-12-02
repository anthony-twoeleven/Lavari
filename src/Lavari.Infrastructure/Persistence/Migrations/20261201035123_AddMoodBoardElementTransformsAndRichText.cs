using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lavari.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMoodBoardElementTransformsAndRichText : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BackgroundColorHex",
                table: "MoodBoardElements",
                type: "TEXT",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "CropHeight",
                table: "MoodBoardElements",
                type: "REAL",
                nullable: false,
                defaultValue: 1.0);

            migrationBuilder.AddColumn<double>(
                name: "CropWidth",
                table: "MoodBoardElements",
                type: "REAL",
                nullable: false,
                defaultValue: 1.0);

            migrationBuilder.AddColumn<double>(
                name: "CropX",
                table: "MoodBoardElements",
                type: "REAL",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<double>(
                name: "CropY",
                table: "MoodBoardElements",
                type: "REAL",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<string>(
                name: "FontFamily",
                table: "MoodBoardElements",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                defaultValue: "Sans");

            migrationBuilder.AddColumn<string>(
                name: "HighlightColorHex",
                table: "MoodBoardElements",
                type: "TEXT",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsBold",
                table: "MoodBoardElements",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IsItalic",
                table: "MoodBoardElements",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IsStrikethrough",
                table: "MoodBoardElements",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IsUnderline",
                table: "MoodBoardElements",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<double>(
                name: "LineHeight",
                table: "MoodBoardElements",
                type: "REAL",
                nullable: false,
                defaultValue: 1.3500000000000001);

            migrationBuilder.AddColumn<string>(
                name: "RichTextJson",
                table: "MoodBoardElements",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "RotationDeg",
                table: "MoodBoardElements",
                type: "REAL",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<string>(
                name: "TextAlign",
                table: "MoodBoardElements",
                type: "TEXT",
                maxLength: 16,
                nullable: false,
                defaultValue: "left");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BackgroundColorHex",
                table: "MoodBoardElements");

            migrationBuilder.DropColumn(
                name: "CropHeight",
                table: "MoodBoardElements");

            migrationBuilder.DropColumn(
                name: "CropWidth",
                table: "MoodBoardElements");

            migrationBuilder.DropColumn(
                name: "CropX",
                table: "MoodBoardElements");

            migrationBuilder.DropColumn(
                name: "CropY",
                table: "MoodBoardElements");

            migrationBuilder.DropColumn(
                name: "FontFamily",
                table: "MoodBoardElements");

            migrationBuilder.DropColumn(
                name: "HighlightColorHex",
                table: "MoodBoardElements");

            migrationBuilder.DropColumn(
                name: "IsBold",
                table: "MoodBoardElements");

            migrationBuilder.DropColumn(
                name: "IsItalic",
                table: "MoodBoardElements");

            migrationBuilder.DropColumn(
                name: "IsStrikethrough",
                table: "MoodBoardElements");

            migrationBuilder.DropColumn(
                name: "IsUnderline",
                table: "MoodBoardElements");

            migrationBuilder.DropColumn(
                name: "LineHeight",
                table: "MoodBoardElements");

            migrationBuilder.DropColumn(
                name: "RichTextJson",
                table: "MoodBoardElements");

            migrationBuilder.DropColumn(
                name: "RotationDeg",
                table: "MoodBoardElements");

            migrationBuilder.DropColumn(
                name: "TextAlign",
                table: "MoodBoardElements");
        }
    }
}
