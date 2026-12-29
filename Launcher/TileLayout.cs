namespace DHN.Launcher;

// Game tiles grow with the window until another column fits, then start again at their normal width.
internal static class TileLayout
{
    public const double MinWidth = 365, Gap = 12, MaxSingleWidth = 560;
    // Padding and border of a tile, and the cover format used by the framing editor in the admin area (339 x 175).
    private const double Frame = 26, CoverRatio = 175d / 339d;

    public static (int Columns, double Width) Fit(double available)
    {
        int columns = Math.Max(1, (int)((available + Gap) / (MinWidth + Gap)));
        // One spare pixel, so rounding on scaled displays never pushes the last tile into the next row.
        double width = Math.Max(MinWidth, Math.Floor((available + Gap - 1) / columns) - Gap);
        return (columns, columns == 1 ? Math.Min(width, MaxSingleWidth) : width);
    }

    public static double CoverHeight(double tileWidth) => Math.Round((tileWidth - Frame) * CoverRatio);
}
