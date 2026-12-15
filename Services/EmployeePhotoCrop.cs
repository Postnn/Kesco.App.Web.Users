using System.Buffers.Binary;
using SkiaSharp;

namespace Kesco.App.Web.Users.Services;

/// <summary>Квадратная область в координатах отображаемого оригинала.</summary>
public sealed record EmployeePhotoCrop(double Width, double Height, double X, double Y, double Side)
{
    /// <summary>Вырезает область из исходного JPEG и формирует миниатюру 128×128, 300 dpi.</summary>
    public byte[] Create(byte[] bytes)
    {
        if (!double.IsFinite(Width + Height + X + Y + Side) || Width <= 0 || Height <= 0 ||
            Side <= 0 || X < 0 || Y < 0 || X + Side > Width || Y + Side > Height)
            throw new InvalidDataException("Выделите квадрат внутри изображения.");

        using var codec = SKCodec.Create(new SKMemoryStream(bytes));
        if (codec == null || !EmployeePhotoEndpoint.Fits(codec.Info.Width, codec.Info.Height))
            throw new InvalidDataException("Не удалось прочитать оригинал.");
        var sx = codec.Info.Width / Width;
        var sy = codec.Info.Height / Height;
        if (Math.Abs(Height - codec.Info.Height / sx) > 1)
            throw new InvalidDataException("Размеры кадра не соответствуют оригиналу.");
        var x = (int)Math.Round(X * sx);
        var y = (int)Math.Round(Y * sy);
        var width = Math.Min((int)Math.Round(Side * sx), codec.Info.Width - x);
        var height = Math.Min((int)Math.Round(Side * sy), codec.Info.Height - y);
        if (width <= 0 || height <= 0) throw new InvalidDataException("Выделенная область слишком мала.");

        using var source = new SKBitmap(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        if (codec.GetPixels(source.Info, source.GetPixels()) != SKCodecResult.Success)
            throw new InvalidDataException("Оригинал повреждён.");
        using var result = new SKBitmap(128, 128, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(result);
        using var image = SKImage.FromBitmap(source);
        canvas.DrawImage(image, SKRect.Create(x, y, width, height), SKRect.Create(128, 128),
            new SKSamplingOptions(SKCubicResampler.Mitchell));
        using var encoded = result.Encode(SKEncodedImageFormat.Jpeg, 95);
        var jpeg = encoded.ToArray();
        // В заголовке APP0 JFIF плотность задаётся двумя 16-битными числами big-endian.
        if (jpeg.Length < 18 || !jpeg.AsSpan(6, 5).SequenceEqual("JFIF\0"u8))
            throw new InvalidDataException("Кодировщик не сформировал заголовок JFIF.");
        jpeg[13] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(jpeg.AsSpan(14), 300);
        BinaryPrimitives.WriteUInt16BigEndian(jpeg.AsSpan(16), 300);
        return jpeg;
    }
}
