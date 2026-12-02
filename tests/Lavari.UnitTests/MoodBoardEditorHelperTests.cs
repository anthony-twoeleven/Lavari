using Lavari.Components.State;
using Lavari.Contracts.Business;
using Lavari.Contracts.Common;
using Xunit;

namespace Lavari.UnitTests;

public sealed class MoodBoardEditorHelperTests
{
    [Fact]
    public void CalculateInitialImagePlacement_UsesNaturalSizeWhenWithinCanvasWorkspace()
    {
        var placement = MoodBoardEditorHelper.CalculateInitialImagePlacement(
            imageWidth: 800,
            imageHeight: 600,
            canvasWidth: 1600,
            canvasHeight: 900,
            existingElementCount: 0);

        Assert.Equal(800.0, placement.Width);
        Assert.Equal(600.0, placement.Height);
    }

    [Fact]
    public void CalculateInitialImagePlacement_PreservesAspectRatioForLarge1080pImages()
    {
        var landscape = MoodBoardEditorHelper.CalculateInitialImagePlacement(1920, 1080, 1600, 900, 0);
        Assert.Equal(16.0 / 9.0, landscape.Width / landscape.Height, precision: 2);
        Assert.True(landscape.Width > 1000, "Full-size image should fill generous canvas area rather than thumbnail box.");

        var portrait = MoodBoardEditorHelper.CalculateInitialImagePlacement(1080, 1440, 1600, 900, 1);
        Assert.Equal(3.0 / 4.0, portrait.Width / portrait.Height, precision: 2);
        Assert.True(portrait.Height > 650);
    }

    [Fact]
    public void LayerOrderingOperations_MoveElementsDeterministically()
    {
        var a = MakeElement(Guid.NewGuid(), z: 1);
        var b = MakeElement(Guid.NewGuid(), z: 1); // intentional tie
        var c = MakeElement(Guid.NewGuid(), z: 5);
        List<MoodBoardElementDto> list = [a, b, c];

        var front = MoodBoardEditorHelper.BringToFront(list, a.Id);
        Assert.Equal(3, front.Single(x => x.Id == a.Id).ZIndex);
        Assert.Equal(1, front.Single(x => x.Id == b.Id).ZIndex);
        Assert.Equal(2, front.Single(x => x.Id == c.Id).ZIndex);

        var back = MoodBoardEditorHelper.SendToBack(front, a.Id);
        Assert.Equal(1, back.Single(x => x.Id == a.Id).ZIndex);

        var forward = MoodBoardEditorHelper.BringForward(back, a.Id);
        Assert.Equal(2, forward.Single(x => x.Id == a.Id).ZIndex);

        var backward = MoodBoardEditorHelper.SendBackward(forward, a.Id);
        Assert.Equal(1, backward.Single(x => x.Id == a.Id).ZIndex);
    }

    [Fact]
    public void ApplyCropAndResetCrop_PreserveVisualAnchorForUnrotatedAndRotatedImages()
    {
        var unrotated = MakeElement(Guid.NewGuid(), z: 1) with
        {
            X = 100,
            Y = 200,
            Width = 400,
            Height = 200,
            RotationDeg = 0
        };

        // Crop middle half horizontally and bottom half vertically
        var cropped = MoodBoardEditorHelper.ApplyCrop(unrotated, 0.25, 0.5, 0.5, 0.5);
        Assert.Equal(200.0, cropped.X, precision: 1);
        Assert.Equal(300.0, cropped.Y, precision: 1);
        Assert.Equal(200.0, cropped.Width, precision: 1);
        Assert.Equal(100.0, cropped.Height, precision: 1);
        Assert.True(MoodBoardEditorHelper.IsCropped(cropped));

        // Reset restores full uncropped image bounds
        var restored = MoodBoardEditorHelper.ResetCrop(cropped);
        Assert.Equal(100.0, restored.X, precision: 1);
        Assert.Equal(200.0, restored.Y, precision: 1);
        Assert.Equal(400.0, restored.Width, precision: 1);
        Assert.Equal(200.0, restored.Height, precision: 1);
        Assert.False(MoodBoardEditorHelper.IsCropped(restored));

        // Rotated 90 degrees clockwise: local +X maps to world +Y
        var rotated = unrotated with { RotationDeg = 90 };
        var rotCropped = MoodBoardEditorHelper.ApplyCrop(rotated, 0.5, 0.0, 0.5, 1.0);
        // Old center was (300, 300); local center shifted +100 along local X -> +100 along world Y => (300, 400)
        var newCenterX = rotCropped.X + rotCropped.Width / 2.0;
        var newCenterY = rotCropped.Y + rotCropped.Height / 2.0;
        Assert.Equal(300.0, newCenterX, precision: 1);
        Assert.Equal(400.0, newCenterY, precision: 1);
    }

    [Fact]
    public void ApplyWholeTextStyle_UpdatesElementAndExistingRuns()
    {
        var el = new MoodBoardElementDto
        {
            Id = Guid.NewGuid(),
            ElementType = MoodBoardElementType.Text,
            TextContent = "Hello World",
            FontSizePx = 24,
            TextColorHex = "#1F1B16",
            X = 10,
            Y = 10,
            Width = 300,
            Height = 100,
            ZIndex = 1,
            RichTextRuns =
            [
                new MoodBoardTextRunDto { Text = "Hello ", Bold = false },
                new MoodBoardTextRunDto { Text = "World", Bold = true }
            ]
        };

        var styled = MoodBoardEditorHelper.ApplyWholeTextStyle(
            el,
            e => e with { IsItalic = true, HighlightColorHex = "#FFF176" },
            r => r with { Italic = true, HighlightColorHex = "#FFF176" });

        Assert.True(styled.IsItalic);
        Assert.Equal("#FFF176", styled.HighlightColorHex);
        Assert.NotNull(styled.RichTextRuns);
        Assert.All(styled.RichTextRuns!, r =>
        {
            Assert.True(r.Italic);
            Assert.Equal("#FFF176", r.HighlightColorHex);
        });
    }

    [Fact]
    public void AreElementListsEqual_DetectsTransformCropAndRichTextChanges()
    {
        var el = MakeElement(Guid.NewGuid(), z: 1);
        List<MoodBoardElementDto> baseline = [el];

        Assert.True(MoodBoardEditorHelper.AreElementListsEqual(baseline, [el with { }]));
        Assert.False(MoodBoardEditorHelper.AreElementListsEqual(baseline, [el with { RotationDeg = 15 }]));
        Assert.False(MoodBoardEditorHelper.AreElementListsEqual(baseline, [el with { CropWidth = 0.8 }]));
        Assert.False(MoodBoardEditorHelper.AreElementListsEqual(baseline, [el with { IsUnderline = true }]));
        Assert.False(MoodBoardEditorHelper.AreElementListsEqual(baseline, [el with
        {
            RichTextRuns = [new MoodBoardTextRunDto { Text = "Accent", HighlightColorHex = "#FFF176" }]
        }]));
    }

    [Theory]
    [InlineData("#1F1B16", true)]
    [InlineData("#FFF176AA", true)]
    [InlineData("red", false)]
    [InlineData("#123", false)]
    [InlineData("#1F1B16;background:url(x)", false)]
    public void MoodBoardTypography_ValidatesHexColorsStrictly(string candidate, bool expected)
    {
        Assert.Equal(expected, MoodBoardTypography.IsValidHexColor(candidate));
    }

    private static MoodBoardElementDto MakeElement(Guid id, int z) => new()
    {
        Id = id,
        ElementType = MoodBoardElementType.Image,
        ImageAssetId = Guid.NewGuid(),
        FontSizePx = 16,
        TextColorHex = "#1F1B16",
        X = 40,
        Y = 40,
        Width = 400,
        Height = 300,
        ZIndex = z
    };
}
