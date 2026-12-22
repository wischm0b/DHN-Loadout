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
        if (IsComplete && !File.Exists(FilePath)) state = "Pausiert";
    }
    public string Name => Package.Title;
    public double Progress => Package.File.Length > 0 ? Compat.Clamp(100d * received / Package.File.Length, 0, 100) : 0;
    public string Size => $"{received / 1e6:F1} / {Package.File.Length / 1e6:F1} MB";
    public string State => state;
    public string StateText => L.State(state);
    public bool IsComplete => state is "Abgeschlossen" or "Installiert" or "Setup bereit";
    public bool IsActive => Cancellation != null;
    public bool CanResume => !IsActive && !IsComplete && state != "Abgebrochen";
    public void Update(long bytes, string status) { received = bytes; state = status; Changed(); }
    public void SetState(string status) { state = status; Changed(); }
    public DownloadRecord Record => new(Package, FilePath, InstallRoot, state, ETag);
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    private void Changed()
    {
        Notify(nameof(Progress)); Notify(nameof(Size)); Notify(nameof(State)); Notify(nameof(StateText)); Notify(nameof(FilePath));
        Notify(nameof(IsComplete)); Notify(nameof(IsActive)); Notify(nameof(CanResume));
    }
}
internal sealed record DownloadRecord(GamePackage Package, string FilePath, string InstallRoot, string State = "Pausiert", string? ETag = null);
internal sealed record InstalledGame(string Id, string Title, string Executable, string Version = "", string Checksum = "");
internal sealed record GamePackage(string Id, string Title, string Version, string Checksum, string StartExe, string Mode, SharePointFile File);

// The only place that defines the version is <Version> in DHN.Launcher.csproj.
internal static class AppVersion
{
    public static string Text { get; } = (System.Reflection.Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0)).ToString(3);
}
