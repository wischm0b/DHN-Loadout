using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace DHN.Launcher;

internal sealed class DownloadEntry : INotifyPropertyChanged
{
    public GamePackage Package { get; }
    public string FilePath { get; }
    public string InstallRoot { get; }
    public string PartialPath => FilePath + ".part";
    public string? ETag { get; set; }
    public CancellationTokenSource? Cancellation { get; set; }
    private long received;
    private string state;
    public DownloadEntry(DownloadRecord record)
    {
        Package = record.Package; FilePath = record.FilePath; InstallRoot = record.InstallRoot; ETag = record.ETag;
        state = record.State is "Abgeschlossen" or "Installiert" or "Setup bereit" or "Abgebrochen" ? record.State : "Pausiert";
        received = File.Exists(FilePath) ? new FileInfo(FilePath).Length : File.Exists(PartialPath) ? new FileInfo(PartialPath).Length : 0;
        // An installed game does not need its package any more, so deleting the ZIP must not offer the download again.
        if (state == "Installiert") received = Package.File.Length;
        else if (IsComplete && !File.Exists(FilePath)) state = "Pausiert";
    }
    public string Name => Package.Title;
    public double Progress => Package.File.Length > 0 ? Compat.Clamp(100d * received / Package.File.Length, 0, 100) : 0;
    public string Size => $"{received / 1e6:F1} / {Package.File.Length / 1e6:F1} MB";
    public string State => state;
    public string StateText => L.State(state);
    public bool IsComplete => state is "Abgeschlossen" or "Installiert" or "Setup bereit";
    public bool IsActive => Cancellation != null;
    public bool CanResume => !IsActive && !IsComplete && state != "Abgebrochen";
    // Speed over the last few seconds, so short stalls or bursts don't make the estimate jump around.
    private readonly Queue<(DateTime At, long Bytes)> samples = new();
    private double bytesPerSecond;
    public string Speed => state == "Lädt …" && bytesPerSecond > 0 ? $"{bytesPerSecond / 1e6:F1} MB/s" : "";
    public string Remaining
    {
        get
        {
            if (state != "Lädt …" || bytesPerSecond < 1 || Package.File.Length <= received) return "";
            var left = TimeSpan.FromSeconds((Package.File.Length - received) / bytesPerSecond);
            return left.TotalHours >= 1 ? $"{(int)left.TotalHours} h {left.Minutes:D2} min" : left.TotalMinutes >= 1 ? $"{left.Minutes} min {left.Seconds:D2} s" : $"{Math.Max(1, left.Seconds)} s";
        }
    }
    public void Update(long bytes, string status)
    {
        var now = DateTime.UtcNow;
        if (status != "Lädt …" || bytes < received) { samples.Clear(); bytesPerSecond = 0; }
        samples.Enqueue((now, bytes));
        while (samples.Count > 2 && now - samples.Peek().At > TimeSpan.FromSeconds(5)) samples.Dequeue();
        var first = samples.Peek(); double seconds = (now - first.At).TotalSeconds;
        if (seconds >= 1) bytesPerSecond = (bytes - first.Bytes) / seconds;
        received = bytes; state = status; Changed();
    }
    public void SetState(string status) { if (status != "Lädt …") { samples.Clear(); bytesPerSecond = 0; } state = status; Changed(); }
    public DownloadRecord Record => new(Package, FilePath, InstallRoot, state, ETag);
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    private void Changed()
    {
        Notify(nameof(Progress)); Notify(nameof(Size)); Notify(nameof(State)); Notify(nameof(StateText)); Notify(nameof(FilePath)); Notify(nameof(Speed)); Notify(nameof(Remaining));
        Notify(nameof(IsComplete)); Notify(nameof(IsActive)); Notify(nameof(CanResume));
    }
}
internal sealed record DownloadRecord(GamePackage Package, string FilePath, string InstallRoot, string State = "Pausiert", string? ETag = null);
internal sealed record InstalledGame(string Id, string Title, string Executable, string Version = "", string Checksum = "", string[]? Patches = null);
internal sealed record GamePackage(string Id, string Title, string Version, string Checksum, string StartExe, string Mode, SharePointFile File, string Folder = "");

// The only place that defines the version is <Version> in DHN.Launcher.csproj.
internal static class AppVersion
{
    public static string Text { get; } = (System.Reflection.Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0)).ToString(3);
}
