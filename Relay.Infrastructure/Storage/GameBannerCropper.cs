using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.Versioning;

namespace Relay.Infrastructure.Storage;

// Kadruje poziomą grafikę do pasa karty gry i wybiera pas z największą ilością detali.
[SupportedOSPlatform("windows")]
public static class GameBannerCropper
{
    public const int OutputWidth = 1920;
    public const int OutputHeight = 282;
    private const int AnalysisWidth = 160;

    public static double Score(byte[] imageBytes)
    {
        using var image = Decode(imageBytes);
        return BestBand(image, out _);
    }

    public static byte[] Crop(byte[] imageBytes)
    {
        using var image = Decode(imageBytes);
        BestBand(image, out var top);
        using var output = new Bitmap(OutputWidth, OutputHeight);
        using (var graphics = Graphics.FromImage(output))
        {
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.SmoothingMode = SmoothingMode.HighQuality;
            var bandHeight = Math.Min(image.Height, image.Width * OutputHeight / (double)OutputWidth);
            var bandWidth = bandHeight * OutputWidth / OutputHeight;
            var sourceTop = Math.Clamp(top * image.Height, 0, image.Height - bandHeight);
            graphics.DrawImage(
                image,
                new Rectangle(0, 0, OutputWidth, OutputHeight),
                (float)((image.Width - bandWidth) / 2), (float)sourceTop, (float)bandWidth, (float)bandHeight,
                GraphicsUnit.Pixel);
        }

        using var stream = new MemoryStream();
        var encoder = ImageCodecInfo.GetImageEncoders().First(codec => codec.FormatID == ImageFormat.Jpeg.Guid);
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 92L);
        output.Save(stream, encoder, parameters);
        return stream.ToArray();
    }

    private static Bitmap Decode(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        using var decoded = Image.FromStream(stream);
        return new Bitmap(decoded);
    }

    // Zwraca wynik najlepszego pasa i jego górną krawędź jako ułamek wysokości obrazu.
    private static double BestBand(Bitmap image, out double top)
    {
        var height = Math.Max(2, (int)Math.Round(AnalysisWidth * image.Height / (double)image.Width));
        using var small = new Bitmap(image, new Size(AnalysisWidth, height));
        var bandRows = Math.Max(1, Math.Min(height, (int)Math.Round(AnalysisWidth * OutputHeight / (double)OutputWidth)));

        var rowScore = new double[height];
        for (var y = 1; y < height; y++)
        {
            for (var x = 1; x < AnalysisWidth; x++)
            {
                var pixel = small.GetPixel(x, y);
                var left = small.GetPixel(x - 1, y);
                var up = small.GetPixel(x, y - 1);
                var edge = Math.Abs(Luma(pixel) - Luma(left)) + Math.Abs(Luma(pixel) - Luma(up));
                var saturation = Math.Max(pixel.R, Math.Max(pixel.G, pixel.B)) - Math.Min(pixel.R, Math.Min(pixel.G, pixel.B));
                // Środek poziomo liczy się bardziej, bo krawędzie karty zanikają.
                var weight = 1.2 - Math.Abs(x - AnalysisWidth / 2.0) / AnalysisWidth;
                rowScore[y] += (edge + saturation * 0.15) * weight;
            }
        }

        var best = double.MinValue;
        var bestStart = 0;
        for (var start = 0; start + bandRows <= height; start++)
        {
            var sum = 0d;
            for (var row = start; row < start + bandRows; row++)
            {
                sum += rowScore[row];
            }

            // Delikatna preferencja środka kadru.
            var centerOffset = Math.Abs(start + bandRows / 2.0 - height / 2.0) / height;
            sum *= 1 - centerOffset * 0.25;
            if (sum > best)
            {
                best = sum;
                bestStart = start;
            }
        }

        top = bestStart / (double)height;
        return best / bandRows;
    }

    private static double Luma(Color color) => 0.299 * color.R + 0.587 * color.G + 0.114 * color.B;
}
