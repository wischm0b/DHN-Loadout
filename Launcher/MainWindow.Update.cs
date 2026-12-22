using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;

namespace DHN.Launcher;

// Self-update. The admin publishes a new launcher as "DHN-Loadout-<version>-<sha256>.exe" in the games folder.
// Every launcher looks for a newer file after signing in, downloads it in the background, checks size,
// SHA-256 and assembly identity, and replaces its own EXE after the player agrees to restart.
public partial class MainWindow
{
    private static readonly Regex UpdateFilePattern = new(@"^DHN-Loadout-(\d+\.\d+\.\d+)-([0-9A-Fa-f]{64})\.exe$", RegexOptions.CultureInvariant);
    private bool updateChecked, updateOffered;
    private string? readyUpdatePath;
    private Version? readyUpdateVersion;

    internal static bool IsLauncherUpdateFile(string name) => UpdateFilePattern.IsMatch(name);

    private static string CurrentExecutable => Assembly.GetEntryAssembly()!.Location;

    // A previous update leaves the replaced EXE behind as "*.old"; it can be removed once the new one runs.
    private static void RemoveReplacedExecutable()
    {
        try { if (File.Exists(CurrentExecutable + ".old")) File.Delete(CurrentExecutable + ".old"); } catch { }
    }

    private async Task CheckForUpdateAsync(IReadOnlyList<SharePointFile> files)
    {
        if (updateChecked || !workspaceAuthenticated || Browser.CoreWebView2 == null) return;
        updateChecked = true;
        var current = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
        var newest = files.Select(file => (File: file, Match: UpdateFilePattern.Match(file.Name))).Where(entry => entry.Match.Success)
            .Select(entry => (entry.File, Version: Version.Parse(entry.Match.Groups[1].Value), Hash: entry.Match.Groups[2].Value.ToUpperInvariant()))
            .Where(entry => entry.Version > new Version(current.Major, current.Minor, Math.Max(current.Build, 0)))
            .OrderByDescending(entry => entry.Version).FirstOrDefault();
        if (newest.File == null) return;
        try
        {
            string folder = Path.Combine(settingsDirectory, "update");
            Directory.CreateDirectory(folder);
            string target = Path.Combine(folder, newest.File.Name);
            if (!File.Exists(target) || !await IsValidUpdateAsync(target, newest.File.Length, newest.Hash, newest.Version))
            {
                foreach (var stale in Directory.EnumerateFiles(folder)) { try { File.Delete(stale); } catch { } }
                Status.Text = L.T($"DHN Loadout {newest.Version.ToString(3)} wird im Hintergrund geladen …", $"Downloading DHN Loadout {newest.Version.ToString(3)} in the background …");
                await DownloadUpdateAsync(newest.File, target + ".part");
                if (!await IsValidUpdateAsync(target + ".part", newest.File.Length, newest.Hash, newest.Version))
                {
                    File.Delete(target + ".part");
                    throw new InvalidDataException(L.T("Das heruntergeladene Update ist beschädigt und wurde verworfen.", "The downloaded update is damaged and was discarded."));
                }
                File.Move(target + ".part", target);
            }
            readyUpdatePath = target; readyUpdateVersion = newest.Version;
            UpdateAccess.Content = L.T($"Update auf v{newest.Version.ToString(3)}", $"Update to v{newest.Version.ToString(3)}");
            UpdateAccess.Visibility = Visibility.Visible;
            Status.Text = L.T($"DHN Loadout {newest.Version.ToString(3)} ist bereit.", $"DHN Loadout {newest.Version.ToString(3)} is ready.");
            OfferUpdate();
        }
        catch (Exception ex)
        {
            // Try again at the next catalog sync and keep the problem visible instead of only flashing it in the status bar.
            updateChecked = false;
            UpdateAccess.Content = L.T($"Update v{newest.Version.ToString(3)} fehlgeschlagen", $"Update v{newest.Version.ToString(3)} failed");
            UpdateAccess.ToolTip = ex.Message; UpdateAccess.Visibility = Visibility.Visible;
            Status.Text = L.T("Update konnte nicht geladen werden: ", "Update could not be downloaded: ") + ex.Message;
        }
    }

    private static Task<bool> IsValidUpdateAsync(string path, long length, string hash, Version version) => Task.Run(() =>
    {
        try
        {
            if (new FileInfo(path).Length != length) return false;
            using (var stream = File.OpenRead(path))
                if (Compat.ToHex(Compat.Sha256(stream)) != hash) return false;
            var name = AssemblyName.GetAssemblyName(path);
            return name.Name == "DHN.Launcher" && name.Version != null && new Version(name.Version.Major, name.Version.Minor, name.Version.Build) == version;
        }
        catch { return false; }
    });

    private async Task DownloadUpdateAsync(SharePointFile file, string partialPath)
    {
        var endpoint = SharePointClient.DownloadContentUrl(configuration.VotesUrl, file);
        if (!trustedNavigation.AllowsDownload(endpoint.AbsoluteUri) || endpoint.IdnHost != new Uri(configuration.LibraryUrl).IdnHost)
            throw new InvalidDataException(L.T("Das Update liegt außerhalb des DHN-Workspaces.", "The update is outside the DHN workspace."));
        var cookies = await Browser.CoreWebView2.CookieManager.GetCookiesAsync(endpoint.AbsoluteUri);
        string cookieHeader = string.Join("; ", cookies.Select(cookie => cookie.Name + "=" + cookie.Value));
        await Task.Run(async () =>
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
            using var response = await OpenDownloadResponseAsync(http, endpoint, cookieHeader, null, 0, CancellationToken.None);
            if ((int)response.StatusCode is < 200 or >= 300 || response.Content.Headers.ContentType?.MediaType == "text/html")
                throw new IOException(L.T("Microsoft hat das Update nicht ausgeliefert.", "Microsoft did not deliver the update."));
            using var input = await response.Content.ReadAsStreamAsync();
            using var output = File.Create(partialPath);
            await input.CopyToAsync(output);
        });
    }

    private void OfferUpdate()
    {
        if (updateOffered || readyUpdatePath == null || HasRunningDownloads()) return;
        updateOffered = true;
        if (MessageBox.Show(L.T($"DHN Loadout {readyUpdateVersion!.ToString(3)} ist bereit. Jetzt neu starten und aktualisieren?", $"DHN Loadout {readyUpdateVersion!.ToString(3)} is ready. Restart and update now?"), "DHN Loadout",
            MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes) ApplyUpdate();
    }

    private void UpdateAccess_Click(object sender, RoutedEventArgs e)
    {
        if (readyUpdatePath == null) { Status.Text = UpdateAccess.ToolTip as string ?? ""; return; }
        if (HasRunningDownloads()) { Status.Text = L.T("Pausiere zuerst die laufenden Downloads, dann wird aktualisiert.", "Pause the running downloads first, then the update installs."); return; }
        ApplyUpdate();
    }

    // Windows allows renaming a running EXE: the current file becomes "*.old", the update takes its place,
    // the new version starts and the old one exits. On any error the original file is restored.
    private void ApplyUpdate()
    {
        if (readyUpdatePath == null || !File.Exists(readyUpdatePath)) return;
        string current = CurrentExecutable, old = current + ".old";
        try
        {
            if (File.Exists(old)) File.Delete(old);
            File.Move(current, old);
            try { File.Copy(readyUpdatePath, current); }
            catch { File.Move(old, current); throw; }
            Process.Start(new ProcessStartInfo(current) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(current)! });
            UpdatePlaytime(); SavePlaytime();
            Closing -= Window_Closing;
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            MessageBox.Show(L.T("Das Update konnte nicht installiert werden: ", "The update could not be installed: ") + ex.Message +
                L.T("\n\nLiegt DHN Loadout in einem geschützten Ordner? Dann die EXE z. B. auf den Desktop verschieben.", "\n\nIs DHN Loadout in a protected folder? Then move the EXE, for example to the desktop."), "DHN Loadout", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
