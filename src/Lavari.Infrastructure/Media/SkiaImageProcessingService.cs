using Lavari.Application.Services;
using Lavari.Domain.Errors;
using Lavari.Domain.Images;
using SkiaSharp;

namespace Lavari.Infrastructure.Media;

/// <summary>
/// Open-source MIT-licensed SkiaSharp image processor that retains full-size oriented images
/// with metadata stripped and generates crisp, cleanly downsized thumbnails.
/// </summary>
public sealed class SkiaImageProcessingService : IImageProcessingService
{
    public const int MaxRawUploadBytes = 25 * 1024 * 1024; // 25 MB input guard

    public ProcessedImageResult ProcessForStorage(ReadOnlySpan<byte> rawBytes, string? declaredContentType = null)
    {
        if (rawBytes.IsEmpty || rawBytes.Length > MaxRawUploadBytes)
        {
            throw new ValidationServiceException(
                "Image file is empty or exceeds the 25 MB upload limit.",
                ErrorCodes.InvalidImageUpload);
        }

        using var data = SKData.CreateCopy(rawBytes);
        using var codec = SKCodec.Create(data);
        if (codec is null)
        {
            throw new ValidationServiceException(
                "The uploaded file is not a valid supported image.",
                ErrorCodes.InvalidImageUpload,
                "Upload a valid JPEG, PNG or WebP image.");
        }

        if (codec.FrameCount > 1)
        {
            throw new ValidationServiceException(
                "Animated images are not supported.",
                ErrorCodes.InvalidImageUpload,
                "Upload a static JPEG, PNG or WebP image.");
        }

        var encodedFormat = codec.EncodedFormat;
        if (encodedFormat is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png or SKEncodedImageFormat.Webp))
        {
            throw new ValidationServiceException(
                $"Image format '{encodedFormat}' is not supported. Only static JPEG, PNG and WebP images are allowed.",
                ErrorCodes.InvalidImageUpload);
        }

        var info = codec.Info;
        var origin = codec.EncodedOrigin;
        var swapAxes = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;

        var orientedW = swapAxes ? info.Height : info.Width;
        var orientedH = swapAxes ? info.Width : info.Height;

        ImageResizePolicy.ValidateDimensions(orientedW, orientedH);
        var thumbTarget = ImageResizePolicy.CalculateThumbnailSize(orientedW, orientedH);

        using var decoded = SKBitmap.Decode(codec);
        if (decoded is null)
        {
            throw new ValidationServiceException(
                "The uploaded image could not be decoded.",
                ErrorCodes.InvalidImageUpload);
        }

        decoded.SetImmutable();
        using var orientation = origin is SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default
            ? null
            : ApplyOrientation(decoded, origin);
        var fullSize = orientation ?? decoded;
        var thumbNeedsResize = thumbTarget.Width != fullSize.Width || thumbTarget.Height != fullSize.Height;
        using var scaledThumbnail = thumbNeedsResize
            ? ResizeBitmapCleanly(fullSize, thumbTarget.Width, thumbTarget.Height)
            : null;
        var thumbnail = scaledThumbnail ?? fullSize;

        var (outFormat, contentType, extension, quality) = encodedFormat == SKEncodedImageFormat.Png
            ? (SKEncodedImageFormat.Png, "image/png", ".png", 100)
            : encodedFormat == SKEncodedImageFormat.Webp
                ? (SKEncodedImageFormat.Webp, "image/webp", ".webp", 92)
                : (SKEncodedImageFormat.Jpeg, "image/jpeg", ".jpg", 92);

        var (thumbFormat, thumbContentType, thumbExtension, thumbQuality) = encodedFormat == SKEncodedImageFormat.Jpeg
            ? (SKEncodedImageFormat.Jpeg, "image/jpeg", ".jpg", 92)
            : (SKEncodedImageFormat.Webp, "image/webp", ".webp", 92);

        var processedBytes = EncodeBitmap(fullSize, outFormat, quality);
        var thumbBytes = EncodeBitmap(thumbnail, thumbFormat, thumbQuality);

        return new ProcessedImageResult(
            processedBytes,
            contentType,
            extension,
            fullSize.Width,
            fullSize.Height,
            thumbBytes,
            thumbnail.Width,
            thumbnail.Height,
            WasDownscaled: false,
            ThumbnailContentType: thumbContentType,
            ThumbnailExtension: thumbExtension);
    }

    private static SKBitmap ApplyOrientation(SKBitmap source, SKEncodedOrigin origin)
    {
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var w = swap ? source.Height : source.Width;
        var h = swap ? source.Width : source.Height;

        var rotated = new SKBitmap(new SKImageInfo(w, h, source.ColorType, source.AlphaType, source.ColorSpace ?? SKColorSpace.CreateSrgb()));
        using var canvas = new SKCanvas(rotated);
        switch (origin)
        {
            case SKEncodedOrigin.RightTop:
                canvas.Translate(w, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.BottomRight:
                canvas.Translate(w, h);
                canvas.RotateDegrees(180);
                break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, h);
                canvas.RotateDegrees(270);
                break;
            case SKEncodedOrigin.TopRight:
                canvas.Scale(-1, 1, w / 2f, 0);
                break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Scale(1, -1, 0, h / 2f);
                break;
            case SKEncodedOrigin.LeftTop:
                canvas.Translate(0, h);
                canvas.RotateDegrees(270);
                canvas.Scale(-1, 1, source.Width / 2f, 0);
                break;
            case SKEncodedOrigin.RightBottom:
                canvas.Translate(w, 0);
                canvas.RotateDegrees(90);
                canvas.Scale(-1, 1, source.Width / 2f, 0);
                break;
        }
        using var srcImg = SKImage.FromBitmap(source);
        canvas.DrawImage(srcImg, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest));
        canvas.Flush();
        rotated.SetImmutable();
        return rotated;
    }

    /// <summary>
    /// Downscales progressively in linear-light RGBA16F (at most 2x per step using Mitchell resampling)
    /// to avoid both mipmap blur and cubic aliasing, finishing in linear light with Catmull-Rom before
    /// converting back to sRGB for crisp, gamma-correct thumbnails.
    /// </summary>
    private static SKBitmap ResizeBitmapCleanly(SKBitmap source, int targetW, int targetH)
    {
        var srgb = SKColorSpace.CreateSrgb();
        var linearSrgb = SKColorSpace.CreateSrgbLinear();
        var mitchell = new SKSamplingOptions(SKCubicResampler.Mitchell);
        var catmullRom = new SKSamplingOptions(SKCubicResampler.CatmullRom);

        using var sourceImage = CreateTaggedImage(source, srgb);
        SKImage current = sourceImage;
        var ownsCurrent = false;

        try
        {
            var curW = source.Width;
            var curH = source.Height;

            while (curW > targetW * 2 || curH > targetH * 2)
            {
                var nextW = curW > targetW * 2 ? Math.Max(targetW, (curW + 1) / 2) : curW;
                var nextH = curH > targetH * 2 ? Math.Max(targetH, (curH + 1) / 2) : curH;

                var stepInfo = new SKImageInfo(nextW, nextH, SKColorType.RgbaF16, SKAlphaType.Premul, linearSrgb);
                using var stepSurface = SKSurface.Create(stepInfo)
                    ?? throw new ValidationServiceException("Failed to allocate image resizing buffer.", ErrorCodes.InvalidImageUpload);
                stepSurface.Canvas.Clear(SKColors.Transparent);
                stepSurface.Canvas.DrawImage(current, new SKRect(0, 0, nextW, nextH), mitchell);
                stepSurface.Canvas.Flush();

                var nextImage = stepSurface.Snapshot();
                if (ownsCurrent)
                {
                    current.Dispose();
                }
                current = nextImage;
                ownsCurrent = true;
                curW = nextW;
                curH = nextH;
            }

            var finalLinearInfo = new SKImageInfo(targetW, targetH, SKColorType.RgbaF16, SKAlphaType.Premul, linearSrgb);
            using var finalLinearSurface = SKSurface.Create(finalLinearInfo)
                ?? throw new ValidationServiceException("Failed to allocate image resizing buffer.", ErrorCodes.InvalidImageUpload);
            finalLinearSurface.Canvas.Clear(SKColors.Transparent);
            finalLinearSurface.Canvas.DrawImage(current, new SKRect(0, 0, targetW, targetH), catmullRom);
            finalLinearSurface.Canvas.Flush();
            using var finalLinearImage = finalLinearSurface.Snapshot();

            var finalAlpha = source.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul;
            var finalInfo = new SKImageInfo(targetW, targetH, SKColorType.Rgba8888, finalAlpha, srgb);
            var result = new SKBitmap(finalInfo);
            using (var canvas = new SKCanvas(result))
            {
                canvas.Clear(SKColors.Transparent);
                canvas.DrawImage(finalLinearImage, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest));
                canvas.Flush();
            }

            result.SetImmutable();
            return result;
        }
        finally
        {
            if (ownsCurrent)
            {
                current.Dispose();
            }
        }
    }

    private static SKImage CreateTaggedImage(SKBitmap source, SKColorSpace fallbackColorSpace)
    {
        if (source.ColorSpace is not null)
        {
            return SKImage.FromBitmap(source);
        }

        var taggedInfo = new SKImageInfo(source.Width, source.Height, source.ColorType, source.AlphaType, fallbackColorSpace);
        using var pixmap = new SKPixmap(taggedInfo, source.GetPixels(), source.RowBytes);
        return SKImage.FromPixels(pixmap) ?? SKImage.FromBitmap(source);
    }

    private static byte[] EncodeBitmap(SKBitmap bitmap, SKEncodedImageFormat format, int quality)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(format, quality);
        if (encoded is null)
        {
            throw new ValidationServiceException("Failed to encode processed image.", ErrorCodes.InvalidImageUpload);
        }
        return encoded.ToArray();
    }
}
