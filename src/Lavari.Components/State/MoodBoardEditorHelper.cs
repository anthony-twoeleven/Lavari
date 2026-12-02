using Lavari.Contracts.Business;
using Lavari.Contracts.Common;

namespace Lavari.Components.State;

public static class MoodBoardEditorHelper
{
    public const double MinElementSize = 24.0;
    public const double MinCropFraction = 0.05;

    public readonly record struct ElementPlacement(double X, double Y, double Width, double Height);

    /// <summary>
    /// Calculates initial canvas placement using the full stored image dimensions (up to 78% of canvas workspace)
    /// while preserving the image's exact natural aspect ratio.
    /// </summary>
    public static ElementPlacement CalculateInitialImagePlacement(
        int imageWidth,
        int imageHeight,
        int canvasWidth,
        int canvasHeight,
        int existingElementCount)
    {
        var safeCanvasW = Math.Max(400, canvasWidth);
        var safeCanvasH = Math.Max(300, canvasHeight);
        var srcW = imageWidth > 0 ? imageWidth : 800;
        var srcH = imageHeight > 0 ? imageHeight : 600;

        var maxW = safeCanvasW * 0.78;
        var maxH = safeCanvasH * 0.78;

        double targetW = srcW;
        double targetH = srcH;
        if (targetW > maxW || targetH > maxH)
        {
            var scale = Math.Min(maxW / targetW, maxH / targetH);
            targetW = Math.Round(targetW * scale, 1);
            targetH = Math.Round(targetH * scale, 1);
        }

        targetW = Math.Max(MinElementSize, targetW);
        targetH = Math.Max(MinElementSize, targetH);

        var offsetStep = (existingElementCount % 6) * 28.0;
        var baseX = Math.Max(24.0, (safeCanvasW - targetW) / 2.0 - 40.0 + offsetStep);
        var baseY = Math.Max(24.0, (safeCanvasH - targetH) / 2.0 - 30.0 + offsetStep);

        var x = Math.Clamp(Math.Round(baseX, 1), 0.0, Math.Max(0.0, safeCanvasW - targetW));
        var y = Math.Clamp(Math.Round(baseY, 1), 0.0, Math.Max(0.0, safeCanvasH - targetH));

        return new ElementPlacement(x, y, Math.Round(targetW, 1), Math.Round(targetH, 1));
    }

    public static MoodBoardElementDto CreateImageElement(
        ImageAssetDto image,
        int canvasWidth,
        int canvasHeight,
        IReadOnlyList<MoodBoardElementDto> existingElements,
        Guid? sourceJobLineItemId = null)
    {
        var placement = CalculateInitialImagePlacement(
            image.Width,
            image.Height,
            canvasWidth,
            canvasHeight,
            existingElements.Count);
        var nextZ = existingElements.Count == 0 ? 1 : existingElements.Max(e => e.ZIndex) + 1;

        return new MoodBoardElementDto
        {
            Id = Guid.NewGuid(),
            ElementType = MoodBoardElementType.Image,
            ImageAssetId = image.Id,
            Caption = image.Title,
            FontSizePx = 16,
            TextColorHex = "#1F1B16",
            X = placement.X,
            Y = placement.Y,
            Width = placement.Width,
            Height = placement.Height,
            ZIndex = nextZ,
            SourceJobLineItemId = sourceJobLineItemId,
            RotationDeg = 0,
            CropX = 0,
            CropY = 0,
            CropWidth = 1.0,
            CropHeight = 1.0
        };
    }

    public static MoodBoardElementDto CreateTextElement(
        int canvasWidth,
        int canvasHeight,
        string defaultTextColorHex,
        IReadOnlyList<MoodBoardElementDto> existingElements)
    {
        var nextZ = existingElements.Count == 0 ? 1 : existingElements.Max(e => e.ZIndex) + 1;
        var step = (existingElements.Count % 6) * 28.0;
        var width = Math.Min(520.0, Math.Max(240.0, canvasWidth * 0.34));
        var height = 120.0;
        var x = Math.Clamp(80.0 + step, 0.0, Math.Max(0.0, canvasWidth - width));
        var y = Math.Clamp(80.0 + step, 0.0, Math.Max(0.0, canvasHeight - height));
        var safeColor = MoodBoardTypography.IsValidHexColor(defaultTextColorHex) ? defaultTextColorHex : "#1F1B16";

        return new MoodBoardElementDto
        {
            Id = Guid.NewGuid(),
            ElementType = MoodBoardElementType.Text,
            TextContent = "Double-click to edit text",
            FontSizePx = 32,
            TextColorHex = safeColor,
            FontFamily = MoodBoardTypography.Sans,
            TextAlign = MoodBoardTypography.AlignLeft,
            LineHeight = 1.35,
            X = Math.Round(x, 1),
            Y = Math.Round(y, 1),
            Width = Math.Round(width, 1),
            Height = height,
            ZIndex = nextZ,
            RotationDeg = 0
        };
    }

    public static double NormalizeRotation(double degrees)
    {
        if (!double.IsFinite(degrees))
        {
            return 0.0;
        }

        var normalized = ((degrees % 360.0) + 360.0) % 360.0;
        if (Math.Abs(normalized - 360.0) < 0.001)
        {
            normalized = 0.0;
        }

        return Math.Round(normalized, 1);
    }

    /// <summary>
    /// Updates an image element's normalized crop rectangle while keeping the cropped visual region
    /// anchored in place on the canvas (even when rotated) without distorting aspect ratio.
    /// </summary>
    public static MoodBoardElementDto ApplyCrop(
        MoodBoardElementDto element,
        double newCropX,
        double newCropY,
        double newCropWidth,
        double newCropHeight)
    {
        var oldCw = Math.Clamp(element.CropWidth <= 0 ? 1.0 : element.CropWidth, MinCropFraction, 1.0);
        var oldCh = Math.Clamp(element.CropHeight <= 0 ? 1.0 : element.CropHeight, MinCropFraction, 1.0);
        var oldCx = Math.Clamp(element.CropX, 0.0, 1.0 - oldCw);
        var oldCy = Math.Clamp(element.CropY, 0.0, 1.0 - oldCh);

        var clampedCx = Math.Clamp(newCropX, 0.0, 1.0 - MinCropFraction);
        var clampedCy = Math.Clamp(newCropY, 0.0, 1.0 - MinCropFraction);
        var clampedCw = Math.Clamp(newCropWidth, MinCropFraction, 1.0 - clampedCx);
        var clampedCh = Math.Clamp(newCropHeight, MinCropFraction, 1.0 - clampedCy);

        var fullW = element.Width / oldCw;
        var fullH = element.Height / oldCh;

        var oldLocalCenterX = (oldCx + oldCw / 2.0) * fullW;
        var oldLocalCenterY = (oldCy + oldCh / 2.0) * fullH;
        var newLocalCenterX = (clampedCx + clampedCw / 2.0) * fullW;
        var newLocalCenterY = (clampedCy + clampedCh / 2.0) * fullH;

        var dLocalX = newLocalCenterX - oldLocalCenterX;
        var dLocalY = newLocalCenterY - oldLocalCenterY;

        var rad = element.RotationDeg * (Math.PI / 180.0);
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        var dWorldX = (dLocalX * cos) - (dLocalY * sin);
        var dWorldY = (dLocalX * sin) + (dLocalY * cos);

        var oldWorldCenterX = element.X + (element.Width / 2.0);
        var oldWorldCenterY = element.Y + (element.Height / 2.0);
        var newWorldCenterX = oldWorldCenterX + dWorldX;
        var newWorldCenterY = oldWorldCenterY + dWorldY;

        var newW = Math.Max(MinElementSize, Math.Round(clampedCw * fullW, 1));
        var newH = Math.Max(MinElementSize, Math.Round(clampedCh * fullH, 1));
        var newX = Math.Round(newWorldCenterX - (newW / 2.0), 1);
        var newY = Math.Round(newWorldCenterY - (newH / 2.0), 1);

        return element with
        {
            X = newX,
            Y = newY,
            Width = newW,
            Height = newH,
            CropX = Math.Round(clampedCx, 5),
            CropY = Math.Round(clampedCy, 5),
            CropWidth = Math.Round(clampedCw, 5),
            CropHeight = Math.Round(clampedCh, 5)
        };
    }

    public static MoodBoardElementDto ResetCrop(MoodBoardElementDto element)
        => ApplyCrop(element, 0.0, 0.0, 1.0, 1.0);

    public static bool IsCropped(MoodBoardElementDto element)
        => element.CropX > 0.001 || element.CropY > 0.001 || element.CropWidth < 0.999 || element.CropHeight < 0.999;

    public static List<MoodBoardElementDto> BringToFront(IReadOnlyList<MoodBoardElementDto> elements, Guid id)
        => ReorderLayer(elements, id, LayerMove.Front);

    public static List<MoodBoardElementDto> SendToBack(IReadOnlyList<MoodBoardElementDto> elements, Guid id)
        => ReorderLayer(elements, id, LayerMove.Back);

    public static List<MoodBoardElementDto> BringForward(IReadOnlyList<MoodBoardElementDto> elements, Guid id)
        => ReorderLayer(elements, id, LayerMove.Forward);

    public static List<MoodBoardElementDto> SendBackward(IReadOnlyList<MoodBoardElementDto> elements, Guid id)
        => ReorderLayer(elements, id, LayerMove.Backward);

    private enum LayerMove { Front, Back, Forward, Backward }

    private static List<MoodBoardElementDto> ReorderLayer(IReadOnlyList<MoodBoardElementDto> elements, Guid id, LayerMove move)
    {
        if (elements.Count <= 1)
        {
            return elements.ToList();
        }

        var ordered = elements
            .Select((el, idx) => (Element: el, OriginalIndex: idx))
            .OrderBy(x => x.Element.ZIndex)
            .ThenBy(x => x.OriginalIndex)
            .Select(x => x.Element)
            .ToList();

        var currentIdx = ordered.FindIndex(e => e.Id == id);
        if (currentIdx < 0)
        {
            return elements.ToList();
        }

        var target = ordered[currentIdx];
        ordered.RemoveAt(currentIdx);

        var nextIdx = move switch
        {
            LayerMove.Front => ordered.Count,
            LayerMove.Back => 0,
            LayerMove.Forward => Math.Min(ordered.Count, currentIdx + 1),
            LayerMove.Backward => Math.Max(0, currentIdx - 1),
            _ => currentIdx
        };
        ordered.Insert(nextIdx, target);

        var updatedZ = new Dictionary<Guid, int>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            updatedZ[ordered[i].Id] = i + 1;
        }

        return elements.Select(e => e with { ZIndex = updatedZ[e.Id] }).ToList();
    }

    public static MoodBoardElementDto ApplyWholeTextStyle(
        MoodBoardElementDto element,
        Func<MoodBoardElementDto, MoodBoardElementDto> updateElement,
        Func<MoodBoardTextRunDto, MoodBoardTextRunDto> updateRun)
    {
        var updated = updateElement(element);
        if (updated.RichTextRuns is { Count: > 0 } runs)
        {
            var updatedRuns = runs.Select(updateRun).ToArray();
            return updated with { RichTextRuns = updatedRuns };
        }

        return updated;
    }

    public static IReadOnlyList<MoodBoardTextRunDto> GetEffectiveRuns(MoodBoardElementDto element)
    {
        if (element.RichTextRuns is { Count: > 0 } runs)
        {
            return runs;
        }

        return
        [
            new MoodBoardTextRunDto
            {
                Text = element.TextContent ?? string.Empty,
                Bold = element.IsBold,
                Italic = element.IsItalic,
                Underline = element.IsUnderline,
                Strikethrough = element.IsStrikethrough,
                FontSizePx = element.FontSizePx,
                FontFamily = element.FontFamily,
                TextColorHex = element.TextColorHex,
                HighlightColorHex = element.HighlightColorHex
            }
        ];
    }

    public static bool AreElementListsEqual(
        IReadOnlyList<MoodBoardElementDto> left,
        IReadOnlyList<MoodBoardElementDto> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        var rightById = right.ToDictionary(e => e.Id);
        foreach (var a in left)
        {
            if (!rightById.TryGetValue(a.Id, out var b))
            {
                return false;
            }

            if (a.ElementType != b.ElementType ||
                a.ImageAssetId != b.ImageAssetId ||
                !string.Equals(a.TextContent, b.TextContent, StringComparison.Ordinal) ||
                a.FontSizePx != b.FontSizePx ||
                !string.Equals(a.TextColorHex, b.TextColorHex, StringComparison.OrdinalIgnoreCase) ||
                Math.Abs(a.X - b.X) > 0.05 ||
                Math.Abs(a.Y - b.Y) > 0.05 ||
                Math.Abs(a.Width - b.Width) > 0.05 ||
                Math.Abs(a.Height - b.Height) > 0.05 ||
                a.ZIndex != b.ZIndex ||
                !string.Equals(a.Caption, b.Caption, StringComparison.Ordinal) ||
                a.SourceJobLineItemId != b.SourceJobLineItemId ||
                Math.Abs(a.RotationDeg - b.RotationDeg) > 0.05 ||
                Math.Abs(a.CropX - b.CropX) > 0.0001 ||
                Math.Abs(a.CropY - b.CropY) > 0.0001 ||
                Math.Abs(a.CropWidth - b.CropWidth) > 0.0001 ||
                Math.Abs(a.CropHeight - b.CropHeight) > 0.0001 ||
                !string.Equals(a.FontFamily, b.FontFamily, StringComparison.Ordinal) ||
                a.IsBold != b.IsBold ||
                a.IsItalic != b.IsItalic ||
                a.IsUnderline != b.IsUnderline ||
                a.IsStrikethrough != b.IsStrikethrough ||
                !string.Equals(a.HighlightColorHex, b.HighlightColorHex, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(a.BackgroundColorHex, b.BackgroundColorHex, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(a.TextAlign, b.TextAlign, StringComparison.OrdinalIgnoreCase) ||
                Math.Abs(a.LineHeight - b.LineHeight) > 0.005 ||
                !AreRunsEqual(a.RichTextRuns, b.RichTextRuns))
            {
                return false;
            }
        }

        return true;
    }

    private static bool AreRunsEqual(
        IReadOnlyList<MoodBoardTextRunDto>? left,
        IReadOnlyList<MoodBoardTextRunDto>? right)
    {
        var lCount = left?.Count ?? 0;
        var rCount = right?.Count ?? 0;
        if (lCount != rCount)
        {
            return false;
        }

        if (lCount == 0)
        {
            return true;
        }

        for (var i = 0; i < lCount; i++)
        {
            var a = left![i];
            var b = right![i];
            if (!string.Equals(a.Text, b.Text, StringComparison.Ordinal) ||
                a.Bold != b.Bold ||
                a.Italic != b.Italic ||
                a.Underline != b.Underline ||
                a.Strikethrough != b.Strikethrough ||
                a.FontSizePx != b.FontSizePx ||
                !string.Equals(a.FontFamily, b.FontFamily, StringComparison.Ordinal) ||
                !string.Equals(a.TextColorHex, b.TextColorHex, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(a.HighlightColorHex, b.HighlightColorHex, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }
}
