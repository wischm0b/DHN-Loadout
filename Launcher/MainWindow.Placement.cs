using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace DHN.Launcher;

// Remembers size, position and maximized state of the window. Windows itself restores the placement: it works in real
// pixels, so it also fits screens with different scaling, and it moves the window back if a screen is missing.
public partial class MainWindow
{
    private string PlacementPath => Path.Combine(settingsDirectory, "window.txt");

    private void RememberPlacement()
    {
        SourceInitialized += (_, _) => RestorePlacement();
        Closing += (_, _) => SavePlacement();
    }

    private void RestorePlacement()
    {
        try
        {
            if (!File.Exists(PlacementPath)) return;
            int[] values = File.ReadAllText(PlacementPath).Split(';').Select(int.Parse).ToArray();
            if (values.Length != 5 || values[2] - values[0] < 200 || values[3] - values[1] < 200) return;
            var placement = new WindowPlacement { Length = Marshal.SizeOf(typeof(WindowPlacement)), ShowCommand = values[4] == 1 ? ShowMaximized : ShowNormal,
                MinX = -1, MinY = -1, MaxX = -1, MaxY = -1, Left = values[0], Top = values[1], Right = values[2], Bottom = values[3] };
            IntPtr handle = new WindowInteropHelper(this).Handle;
            SetWindowPlacement(handle, ref placement);
            // Moving to a screen with another scaling resizes the window once; the second call sets the saved size there.
            SetWindowPlacement(handle, ref placement);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or OverflowException) { /* Start with the default size. */ }
    }

    private void SavePlacement()
    {
        try
        {
            IntPtr handle = new WindowInteropHelper(this).Handle;
            var placement = new WindowPlacement { Length = Marshal.SizeOf(typeof(WindowPlacement)) };
            if (handle == IntPtr.Zero || !GetWindowPlacement(handle, ref placement)) return;
            bool maximized = placement.ShowCommand == ShowMaximized || (placement.ShowCommand == ShowMinimized && (placement.Flags & RestoreToMaximized) != 0);
            // A window snapped to a screen edge still reports its earlier size; keep the size that is visible.
            if (placement.ShowCommand == ShowNormal && GetWindowRect(handle, out var visible) &&
                (visible.Right - visible.Left != placement.Right - placement.Left || visible.Bottom - visible.Top != placement.Bottom - placement.Top))
                (placement.Left, placement.Top, placement.Right, placement.Bottom) = (visible.Left, visible.Top, visible.Right, visible.Bottom);
            Directory.CreateDirectory(settingsDirectory);
            File.WriteAllText(PlacementPath, string.Join(";", placement.Left, placement.Top, placement.Right, placement.Bottom, maximized ? 1 : 0));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Never block closing. */ }
    }

    private const int ShowNormal = 1, ShowMinimized = 2, ShowMaximized = 3, RestoreToMaximized = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement { public int Length, Flags, ShowCommand, MinX, MinY, MaxX, MaxY, Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowPlacement(IntPtr window, ref WindowPlacement placement);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPlacement(IntPtr window, ref WindowPlacement placement);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(IntPtr window, out WindowRect rect);
}
