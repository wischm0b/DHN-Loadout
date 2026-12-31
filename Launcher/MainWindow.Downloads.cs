using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;

namespace DHN.Launcher;

// Microsoft wants a new sign-in. Plain UnauthorizedAccessExceptions also come from write-protected folders on this PC.
internal sealed class SessionExpiredException(string message) : UnauthorizedAccessException(message);

public partial class MainWindow
{
    private string DownloadStatePath => Path.Combine(settingsDirectory, "downloads.json");

    private void LoadDownloads()
    {
        try
        {
            if (!File.Exists(DownloadStatePath)) return;
            foreach (var record in JsonSerializer.Deserialize<List<DownloadRecord>>(File.ReadAllText(DownloadStatePath), WorkspaceConfiguration.Json) ?? new())
            {
                if (!Path.GetFullPath(record.FilePath).StartsWith(Path.GetFullPath(downloadDirectory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                downloads.Add(new DownloadEntry(record));
            }
        }
        catch (Exception ex) { Status.Text = L.T("Downloads können nicht geladen werden: ", "Downloads could not be loaded: ") + ex.Message; }
    }

    private void SaveDownloads()
    {
        Directory.CreateDirectory(settingsDirectory);
        File.WriteAllText(DownloadStatePath + ".tmp", JsonSerializer.Serialize(downloads.Select(entry => entry.Record), WorkspaceConfiguration.Json));
        Compat.MoveOverwrite(DownloadStatePath + ".tmp", DownloadStatePath);
    }

    private async void BeginPackageInstall(GamePackage package)
    {
        try
        {
            var old = downloads.FirstOrDefault(entry => entry.Package.Id == package.Id && entry.Package.Checksum == package.Checksum && !entry.IsComplete && entry.State != "Abgebrochen");
            if (old != null) { if (old.CanResume) await TransferAsync(old); else Status.Text = L.T("Dieses Spiel lädt bereits.", "This game is already downloading."); return; }
            if (package.Mode == "zip")
            {
                if (!SelectInstallDirectory()) return;
            }
            EnsureFreeSpace(package);
            string directory = Path.Combine(downloadDirectory, "DHN-Pakete", Guid.NewGuid().ToString("N"));
            string fileName = Path.GetFileName(package.File.Name);
            if (fileName.Length == 0 || !fileName.Equals(package.File.Name, StringComparison.Ordinal) || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidDataException(L.T("Ungültiger Paketdateiname.", "Invalid package file name."));
            Directory.CreateDirectory(directory);
            var entry = new DownloadEntry(new DownloadRecord(package, Path.Combine(directory, fileName), package.Mode == "zip" ? installDirectory! : ""));
            downloads.Insert(0, entry);
            SaveDownloads();
            if (activePage == "catalog") RefreshCatalogFromCache();
            await TransferAsync(entry);
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    // Checks before downloading that the package fits. For ZIPs the install drive needs at least the package size
    // again; the exact unpacked size is checked once more right before extracting.
    private void EnsureFreeSpace(GamePackage package)
    {
        static long Free(string path) => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace;
        const long reserve = 200_000_000;
        string downloadRoot = Path.GetPathRoot(Path.GetFullPath(downloadDirectory))!;
        long needDownload = package.File.Length + reserve;
        if (package.Mode == "zip" && installDirectory != null)
        {
            string installRoot = Path.GetPathRoot(Path.GetFullPath(installDirectory))!;
            if (installRoot.Equals(downloadRoot, StringComparison.OrdinalIgnoreCase)) needDownload += package.File.Length;
            else if (Free(installDirectory) < package.File.Length + reserve)
                throw new IOException(L.T($"Auf Laufwerk {installRoot} ist zu wenig Platz. Benötigt werden mindestens {FormatSize(package.File.Length + reserve)}.", $"Not enough space on drive {installRoot}. At least {FormatSize(package.File.Length + reserve)} is needed."));
        }
        if (Free(downloadDirectory) < needDownload)
            throw new IOException(L.T($"Auf Laufwerk {downloadRoot} ist zu wenig Platz. Benötigt werden mindestens {FormatSize(needDownload)}, frei sind {FormatSize(Free(downloadDirectory))}.", $"Not enough space on drive {downloadRoot}. At least {FormatSize(needDownload)} is needed, {FormatSize(Free(downloadDirectory))} is free."));
    }

    private bool SelectInstallDirectory()
    {
        string setting = Path.Combine(settingsDirectory, "installation-directory.txt");
        installDirectory ??= File.Exists(setting) ? File.ReadAllText(setting).Trim() : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DHN Games");
        if (!Directory.Exists(installDirectory))
        {
            var dialog = new OpenFolderDialog { Title = L.T("Spieleordner auswählen", "Choose games folder"), InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
            if (dialog.ShowDialog(this) != true) return false;
            installDirectory = Path.GetFullPath(dialog.FolderName);
        }
        Directory.CreateDirectory(settingsDirectory); File.WriteAllText(setting, installDirectory); return true;
    }

    private async Task InstallExistingZipAsync(GamePackage package)
    {
        if (package.Mode != "zip" || package.Checksum.Length != 64) return;
        if (!extractionGate.Wait(0)) { Status.Text = L.T("Es wird gerade ein Spiel entpackt. Bitte kurz warten.", "A game is being unpacked. Please wait a moment."); return; }
        bool installed = false;
        try
        {
            var dialog = new OpenFileDialog { Filter = L.T("ZIP-Spielpaket (*.zip)|*.zip", "ZIP game package (*.zip)|*.zip"), Title = L.T("Bereits heruntergeladenes Spielpaket auswählen", "Choose an already downloaded game package"), InitialDirectory = downloadDirectory, CheckFileExists = true };
            if (dialog.ShowDialog(this) != true || !SelectInstallDirectory()) return;
            installingPackage = true;
            Status.Text = L.T("Vorhandenes Paket wird geprüft …", "Checking existing package …");
            using (var stream = File.OpenRead(dialog.FileName))
            {
                if (stream.Length != package.File.Length || !(await HashFileAsync(stream, CancellationToken.None)).Equals(package.Checksum, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(L.T("Die vorhandene Datei stimmt nicht mit dem Katalogpaket überein.", "The existing file does not match the catalog package."));
            }
            Status.Text = L.T("Entpacke vorhandenes Spielpaket …", "Unpacking existing game package …");
            string executable = await Task.Run(() => ExtractGame(dialog.FileName, installDirectory!, package));
            RegisterInstalledPackage(package, executable);
            ReportInstallation(package.Id, package.Title, package.Version, "Vorhandenes ZIP");
            Status.Text = L.T("Spiel installiert. Ein erneuter Download war nicht nötig.", "Game installed. No new download was needed.");
            installed = true;
            if (activePage == "catalog") RefreshCatalogFromCache();
        }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally { installingPackage = false; extractionGate.Release(); }
        if (installed) BeginNextPatch(package.Id);
    }

    private void RegisterInstalledPackage(GamePackage package, string executable)
    {
        var previous = installedGames.FirstOrDefault(game => game.Id == package.Id);
        var game = new InstalledGame(package.Id, package.Title, executable, package.Version, package.Checksum);
        if (previous != null) installedGames.Remove(previous);
        installedGames.Add(game);
        try { SaveInstalledGames(); }
        catch { installedGames.Remove(game); if (previous != null) installedGames.Add(previous); throw; }
    }

    private void UpdateDownloadBar()
    {
        var active = downloads.Where(entry => entry.IsActive).ToArray();
        StatusProgress.Visibility = active.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (active.Length > 0) { StatusProgress.Value = active.Average(entry => entry.Progress); StatusProgressText.Text = active.Length == 1 ? $"{active[0].Name} · {active[0].Progress:F0}%" : $"{active.Length} Downloads · {StatusProgress.Value:F0}%"; }
        else { StatusProgressText.Text = ""; if (readyUpdatePath != null && !installingPackage) Dispatcher.BeginInvoke(new Action(OfferUpdate)); }
    }

    private async Task TransferAsync(DownloadEntry entry)
    {
        if (!entry.CanResume) return;
        if (Browser.CoreWebView2 == null || workspaceClient == null || !workspaceAuthenticated)
        {
            Status.Text = L.T("Melde dich zuerst beim DHN-Workspace an und setze den Download danach fort.", "Sign in to the DHN workspace first, then resume the download.");
            return;
        }
        var package = entry.Package;
        if (package.Mode == "patch" && !IsNextPatch(package))
        {
            // Withdrawn, already installed or made for another package: nothing to load any more.
            entry.SetState("Abgebrochen");
            Status.Text = L.T("Dieser Patch wird nicht mehr gebraucht.", "This patch is no longer needed.");
            try { SaveDownloads(); } catch (Exception ex) { Status.Text = ex.Message; }
            if (activePage == "catalog") RefreshCatalogFromCache();
            return;
        }
        bool extracting = false;
        using var cancellation = new CancellationTokenSource();
        entry.Cancellation = cancellation;
        entry.SetState("Lädt …");
        UpdateDownloadBar();
        try
        {
            if (!File.Exists(entry.FilePath))
            {
                var endpoint = SharePointClient.DownloadContentUrl(configuration.VotesUrl, package.File);
                if (!TrustedNavigation.TryHttps(endpoint.AbsoluteUri, out var trustedEndpoint) || !trustedNavigation.AllowsDownload(endpoint.AbsoluteUri) ||
                    trustedEndpoint.IdnHost != new Uri(configuration.LibraryUrl).IdnHost) throw new InvalidDataException(L.T("Der Download liegt außerhalb des DHN-Workspaces.", "The download is outside the DHN workspace."));
                // Reuse only cookies applicable to the exact SharePoint URL. They remain in process memory;
                // the HTTP client never writes them to disk or forwards them to other hosts.
                var cookies = await Browser.CoreWebView2.CookieManager.GetCookiesAsync(endpoint.AbsoluteUri);
                string cookieHeader = string.Join("; ", cookies.Select(cookie => cookie.Name + "=" + cookie.Value));
                if (cookieHeader.Length == 0) throw new SessionExpiredException(L.T("Microsoft-Anmeldung fehlt. Bitte beim Workspace anmelden.", "Microsoft sign-in missing. Please sign in to the workspace."));
                var resume = SharePointClient.DownloadUrl(configuration.VotesUrl, package.File);
                var progress = new Progress<long>(received => { if (entry.State != "Lädt …") return; entry.Update(received, "Lädt …"); UpdateDownloadBar(); });
                // Gives up after three attempts in a row without new data, not after three interruptions of a long download.
                long PartialSize() => File.Exists(entry.PartialPath) ? new FileInfo(entry.PartialPath).Length : 0;
                int failures = 0; long best = PartialSize();
                while (true)
                {
                    // The transfer loop runs on the thread pool; progress is marshalled back to the window by Progress<T>.
                    try { await Task.Run(() => DownloadFileAsync(endpoint, resume, cookieHeader, entry, progress, cancellation.Token)); break; }
                    catch (Exception ex) when (!cancellation.IsCancellationRequested && ex is IOException or HttpRequestException or OperationCanceledException)
                    {
                        if (PartialSize() is var size && size > best) { best = size; failures = 0; }
                        if (++failures > 2) throw;
                        Status.Text = L.T("Verbindung unterbrochen. Der Download wird automatisch fortgesetzt …", "Connection lost. The download resumes automatically …"); await Task.Delay(TimeSpan.FromSeconds(2 * failures), cancellation.Token);
                    }
                }
            }
            cancellation.Token.ThrowIfCancellationRequested();
            entry.SetState("Prüfe Datei …");
            string source = File.Exists(entry.FilePath) ? entry.FilePath : entry.PartialPath;
            if (new FileInfo(source).Length != package.File.Length) throw new InvalidDataException(L.T("Dateigröße stimmt nicht mit OneDrive überein.", "File size does not match OneDrive."));
            if (package.Checksum.Length != 0)
            {
                using var stream = File.OpenRead(source);
                string hash = await HashFileAsync(stream, cancellation.Token);
                if (!hash.Equals(package.Checksum, StringComparison.OrdinalIgnoreCase))
                {
                    if (source == entry.PartialPath) File.Delete(source); else File.Move(source, source + ".invalid-" + Guid.NewGuid().ToString("N"));
                    entry.ETag = null; entry.Update(0, "Prüfsumme fehlerhaft");
                    throw new InvalidDataException(L.T("Die Paket-Prüfsumme stimmt nicht überein. Das Spiel wurde nicht installiert.", "The package checksum does not match. The game was not installed."));
                }
            }
            if (source == entry.PartialPath) File.Move(source, entry.FilePath);
            if (package.Mode is "zip" or "patch")
            {
                if (package.Checksum.Length != 64) throw new InvalidDataException(L.T("Für die automatische Installation fehlt die Prüfsumme.", "The checksum for automatic installation is missing."));
                // Only one archive is extracted at a time; further finished downloads wait their turn.
                if (!extractionGate.Wait(0)) { entry.SetState("Wartet auf Entpacken …"); await extractionGate.WaitAsync(cancellation.Token); }
                installingPackage = extracting = true;
                cancellation.Token.ThrowIfCancellationRequested();
                entry.SetState("Entpacke …");
                if (package.Mode == "patch") await InstallPatchAsync(entry);
                else
                {
                    string executable = await Task.Run(() => ExtractGame(entry.FilePath, entry.InstallRoot, package));
                    RegisterInstalledPackage(package, executable);
                    ReportInstallation(package.Id, package.Title, package.Version, "DHN-Download");
                    Status.Text = L.T($"{package.Title} wurde installiert.", $"{package.Title} has been installed.");
                }
                entry.SetState("Installiert");
            }
            else if (package.Mode == "setup" && package.Checksum.Length == 64)
            {
                entry.SetState("Setup bereit");
                Status.Text = L.T("Setup geprüft und bereit. Öffne es im Spielekatalog.", "Setup checked and ready. Open it in the game catalog.");
            }
            else { entry.SetState("Abgeschlossen"); Status.Text = L.T("Download abgeschlossen.", "Download finished."); }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { if (entry.State != "Abgebrochen") entry.SetState("Pausiert"); }
        catch (Exception ex) { entry.SetState("Unterbrochen"); if (ex is SessionExpiredException) ShowLoginGate(); Status.Text = ex.Message; }
        finally
        {
            entry.Cancellation = null; entry.SetState(entry.State); if (extracting) { installingPackage = false; extractionGate.Release(); } UpdateDownloadBar();
            try { SaveDownloads(); } catch (Exception ex) { Status.Text = ex.Message; }
            if (activePage == "catalog") RefreshCatalogFromCache();
        }
        if (entry.State == "Installiert") BeginNextPatch(package.Id);
    }

    private static Task<string> HashFileAsync(Stream stream, CancellationToken cancellationToken) =>
        Task.Run(async () => Compat.ToHex(await Compat.Sha256Async(stream, cancellationToken)), cancellationToken);

    private static async Task DownloadFileAsync(Uri endpoint, Uri resume, string cookieHeader, DownloadEntry entry, IProgress<long> progress, CancellationToken cancellationToken)
    {
        long offset = File.Exists(entry.PartialPath) ? new FileInfo(entry.PartialPath).Length : 0;
        long expected = entry.Package.File.Length;
        if (expected > 0 && offset == expected) return;
        if (offset > expected || (offset > 0 && entry.ETag == null && entry.Package.Checksum.Length == 0)) offset = 0;
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        // The REST address ignores byte ranges, so continue through download.aspx. Only with a checksum, because the
        // two addresses report different ETags; without a proper partial answer the download starts over as before.
        HttpResponseMessage? partial = null;
        if (offset > 0 && entry.Package.Checksum.Length == 64)
        {
            try { partial = await OpenDownloadResponseAsync(http, resume, cookieHeader, null, offset, timeout.Token); }
            catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException) { }
            if (partial != null && (partial.StatusCode != HttpStatusCode.PartialContent || partial.Content.Headers.ContentRange?.From != offset || partial.Content.Headers.ContentRange?.Length != expected)) { partial.Dispose(); partial = null; }
        }
        using var response = partial ?? await OpenDownloadResponseAsync(http, endpoint, cookieHeader, entry.ETag, offset, timeout.Token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden || (int)response.StatusCode is >= 300 and < 400)
            throw new SessionExpiredException(L.T("Microsoft-Sitzung abgelaufen oder Download nicht freigegeben. Melde dich erneut an und setze den Download fort.", "Microsoft session expired or download not allowed. Sign in again and resume the download."));
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType == "text/html") throw new IOException(L.T("Microsoft hat eine Anmeldeseite statt der Datei geliefert.", "Microsoft returned a sign-in page instead of the file."));
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            if (response.Content.Headers.ContentRange?.From != offset || response.Content.Headers.ContentRange?.Length != expected)
                throw new IOException(L.T("Microsoft hat einen unerwarteten Dateibereich geliefert.", "Microsoft returned an unexpected file range."));
        }
        else offset = 0; // A server without range support restarts the same partial file, never creates a duplicate.
        entry.ETag = response.Headers.ETag?.ToString();
        using var output = new FileStream(entry.PartialPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 256 * 1024, FileOptions.Asynchronous);
        output.SetLength(offset); output.Position = offset;
        using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        var buffer = new byte[256 * 1024];
        var watch = Stopwatch.StartNew();
        while (true)
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            int count;
            // .NET Framework's network stream ignores the token while waiting for data. Aborting the response
            // unblocks the read on pause or after 60 seconds without data.
            using (timeout.Token.Register(response.Dispose))
            {
                try { count = await input.ReadAsync(buffer, 0, buffer.Length, timeout.Token); }
                catch (Exception) when (timeout.Token.IsCancellationRequested) { throw new OperationCanceledException(timeout.Token); }
            }
            if (count == 0) break;
            if (offset + count > expected) throw new IOException(L.T("Der Download überschreitet die erwartete Dateigröße.", "The download exceeds the expected file size."));
            await output.WriteAsync(buffer, 0, count, cancellationToken);
            offset += count;
            if (watch.ElapsedMilliseconds >= 250) { progress.Report(offset); watch.Restart(); }
        }
        await output.FlushAsync(cancellationToken);
        progress.Report(offset);
        if (offset != expected) throw new IOException(L.T("Der Download wurde vorzeitig unterbrochen. Du kannst ihn fortsetzen.", "The download stopped early. You can resume it."));
    }

    internal static async Task<HttpResponseMessage> OpenDownloadResponseAsync(HttpClient client, Uri endpoint, string cookies, string? etag, long offset, CancellationToken token, long? end = null)
    {
        Uri current = endpoint;
        for (int hop = 0; hop < 5; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            if (current.IdnHost.Equals(endpoint.IdnHost, StringComparison.OrdinalIgnoreCase)) request.Headers.TryAddWithoutValidation("Cookie", cookies);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
            if (offset > 0 || end != null)
            {
                request.Headers.Range = new RangeHeaderValue(offset, end);
                if (EntityTagHeaderValue.TryParse(etag, out var tag) && !tag.IsWeak) request.Headers.IfRange = new RangeConditionHeaderValue(tag);
            }
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is < 300 or >= 400) return response;
            var location = response.Headers.Location;
            response.Dispose();
            if (location == null) break;
            Uri next = location.IsAbsoluteUri ? location : new Uri(current, location);
            // Only Microsoft's same-tenant or download CDN destinations; authentication cookies stay on the original origin.
            if (!TrustedNavigation.TryHttps(next.AbsoluteUri, out var secure) ||
                !(secure.IdnHost.Equals(endpoint.IdnHost, StringComparison.OrdinalIgnoreCase) || secure.IdnHost.EndsWith(".sharepointonline.com", StringComparison.OrdinalIgnoreCase) || secure.IdnHost.EndsWith(".1drv.com", StringComparison.OrdinalIgnoreCase)))
                throw new SessionExpiredException(L.T("Microsoft verlangt eine neue Anmeldung für den Download.", "Microsoft wants a new sign-in for the download."));
            current = secure;
        }
        throw new IOException(L.T("Microsoft hat den Download nicht eindeutig bestätigt.", "Microsoft did not clearly confirm the download."));
    }

    private void DeleteDownload_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedDownload is not { } entry) { Status.Text = L.T("Wähle einen Download.", "Select a download."); return; }
        if (entry.IsActive) { Status.Text = L.T("Pausiere den Download, bevor du den Listeneintrag entfernst.", "Pause the download before removing it from the list."); return; }
        downloads.Remove(entry);
        try { SaveDownloads(); Status.Text = L.T("Download aus der Liste entfernt.", "Download removed from the list."); }
        catch (Exception ex) { Status.Text = ex.Message; }
    }
}
