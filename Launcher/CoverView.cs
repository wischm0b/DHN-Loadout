using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DHN.Launcher;

// Image section of a cover: Zoom 1 fills the area exactly, below 1 the whole picture gets smaller and the
// background colour shows around it. X and Y (-1 … 1) choose the position (-1 = left/top, 0 = centre,
// 1 = right/bottom). Background is "#RRGGBB" or empty. Stored in the catalog as "zoom;x;y;#RRGGBB".
internal readonly record struct CoverFit(double Zoom, double X, double Y, string Background = "")
{
    public const double MinZoom = 0.2, MaxZoom = 4;
    public static readonly CoverFit Default = new(1, 0, 0);

    public static CoverFit Parse(string? value)
    {
        var parts = (value ?? "").Split(';');
        if (parts.Length is not (3 or 4)) return Default;
        double Read(string text, double min, double max, double fallback) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && !double.IsNaN(number) ? Compat.Clamp(number, min, max) : fallback;
        string background = parts.Length == 4 && IsColor(parts[3]) ? parts[3].ToUpperInvariant() : "";
        return new CoverFit(Read(parts[0], MinZoom, MaxZoom, 1), Read(parts[1], -1, 1, 0), Read(parts[2], -1, 1, 0), background);
    }

    public static bool IsColor(string text) => text.Length == 7 && text[0] == '#' && text.Skip(1).All(Uri.IsHexDigit);

    public Brush? BackgroundBrush => IsColor(Background) ? new SolidColorBrush((Color)ColorConverter.ConvertFromString(Background)) : null;

    public string Serialize() => Math.Abs(Zoom - 1) < 0.005 && Math.Abs(X) < 0.005 && Math.Abs(Y) < 0.005 && Background.Length == 0 ? "" :
        string.Format(CultureInfo.InvariantCulture, "{0:0.###};{1:0.###};{2:0.###}", Zoom, X, Y) + (Background.Length != 0 ? ";" + Background : "");
}

internal sealed class CoverView : Canvas
{
    private readonly Image image = new() { Stretch = Stretch.Fill };
    private CoverFit fit = CoverFit.Default;

    public CoverView()
    {
        ClipToBounds = true;
        Children.Add(image);
        SizeChanged += (_, _) => Layout();
    }

    public ImageSource? Source { get => image.Source; set { image.Source = value; Layout(); } }
    public CoverFit Fit { get => fit; set { fit = value; Background = value.BackgroundBrush ?? baseBackground; Layout(); } }
    private Brush? baseBackground;
    public Brush? BaseBackground { get => baseBackground; set { baseBackground = value; Background = fit.BackgroundBrush ?? value; } }
    public Size DrawnSize => new(image.Width, image.Height);

    private void Layout()
    {
        double width = ActualWidth, height = ActualHeight;
        if (image.Source is not BitmapSource bitmap || bitmap.PixelWidth == 0 || bitmap.PixelHeight == 0 || width <= 0 || height <= 0) return;
        double scale = Math.Max(width / bitmap.PixelWidth, height / bitmap.PixelHeight) * fit.Zoom;
        double drawnWidth = bitmap.PixelWidth * scale, drawnHeight = bitmap.PixelHeight * scale;
        image.Width = drawnWidth; image.Height = drawnHeight;
        SetLeft(image, (width - drawnWidth) * (0.5 + fit.X / 2));
        SetTop(image, (height - drawnHeight) * (0.5 + fit.Y / 2));
    }

    // Colour of the picture under a point of this view (for the eyedropper); null outside the picture.
    public Color? SampleAt(Point point)
    {
        if (image.Source is not BitmapSource bitmap || image.Width <= 0 || image.Height <= 0) return null;
        double x = (point.X - GetLeft(image)) / image.Width * bitmap.PixelWidth, y = (point.Y - GetTop(image)) / image.Height * bitmap.PixelHeight;
        if (x < 0 || y < 0 || x >= bitmap.PixelWidth || y >= bitmap.PixelHeight) return null;
        var pixel = new byte[4];
        new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0).CopyPixels(new Int32Rect((int)x, (int)y, 1, 1), pixel, 4, 0);
        return Color.FromRgb(pixel[2], pixel[1], pixel[0]);
    }
}
