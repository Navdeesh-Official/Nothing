using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using D = DocumentFormat.OpenXml.Drawing;

namespace Nothing;

internal readonly record struct OfficeBox(double X, double Y, double Width, double Height)
{
    public OfficeBox Inset(double horizontal, double vertical) =>
        new(X + horizontal, Y + vertical, Width - 2 * horizontal, Height - 2 * vertical);

    public OfficeBox Fit(OfficeImage image)
    {
        double scale = Math.Min(Width / image.Width, Height / image.Height);
        double width = image.Width * scale, height = image.Height * scale;
        return new(X + (Width - width) / 2, Y + (Height - height) / 2, width, height);
    }
}

internal static class OfficeDrawing
{
    public static D.SolidFill Fill(string color) => new(new D.RgbColorModelHex { Val = color });
    public static string MimeType(OfficeImage image) => image.Encoding == ImageEncoding.Png ? "image/png" : "image/jpeg";
    public static void Embed(ImagePart part, OfficeImage image)
    {
        using var stream = File.OpenRead(image.Path);
        part.FeedData(stream);
    }

    public static D.BlipFill ImageFill(string relationship) => new(new D.Blip { Embed = relationship },
        new D.Stretch(new D.FillRectangle()));
    public static D.PresetGeometry Rectangle() => new(new D.AdjustValueList()) { Preset = D.ShapeTypeValues.Rectangle };
}
