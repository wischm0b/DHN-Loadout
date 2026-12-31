using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using DHN.Launcher;
using Microsoft.Win32;

namespace DHN.Admin;

public partial class AdminWindow
{
    private sealed record PatchTarget(string Folder, string Label);

    // Publishes a ZIP with only the changed files. Everything is taken from the saved catalog entry,
    // not from the unsaved form above.
    private void AddPatchCard(SharePointList list, IReadOnlyList<SharePointFile> allFiles, ComboBox selected)
    {
        var card = Card(L.T("Patch verteilen", "Distribute a patch"), L.T("Ändere die Dateien in deinem installierten Spiel. Der Vergleich findet die Unterschiede zum verteilten Paket, und der Launcher bringt sie zu allen anderen.", "Change the files in your installed game. The comparison finds the differences from the published package, and the launcher brings them to everyone else."));
        var overview = Label("", 14, Accent); card.Children.Add(overview);
        var form = new StackPanel(); card.Children.Add(form);
        string archive = ""; var picks = new List<(CheckBox Box, ChangedFile File)>(); string[] files = Array.Empty<string>();
        InstalledGame? local = null;
        TextBox version = null!; ComboBox target = null!; StackPanel zipOptions = null!, changeList = null!; TextBlock preview = null!; StackPanel details = null!; Button remove = null!;

        SharePointItem? Game() => selected.SelectedItem as SharePointItem;
        string Checksum(SharePointItem item) => SharePointClient.Value(item, list, "SHA256");
        string StartExe(SharePointItem item) => SharePointClient.Metadata(item, list, "DhnStartExe");
        GamePatch[] Current(SharePointItem item) => GamePatch.Parse(SharePointClient.Metadata(item, list, "DhnPatches"), Checksum(item));
        string? Locate(string startExe, string folder, string file)
        {
            if (local == null) return null;
            try { return GamePatch.Locate(local.Executable, startExe, folder, file); } catch (InvalidDataException) { return null; }
        }
        int Hits(string startExe, string folder) => files.Count(file => Locate(startExe, folder, file) is { } path && File.Exists(path));

        void ShowPreview()
        {
            if (Game() is not { } item || files.Length == 0 || target.SelectedItem is not PatchTarget choice) { preview.Text = files.Length == 0 ? "" : L.T("Wähle, in welchen Ordner des Spiels die Dateien gehören.", "Choose which folder of the game the files belong to."); return; }
            string start = StartExe(item);
            var lines = files.Take(10).Select(file =>
            {
                string path = (choice.Folder.Length == 0 ? "" : choice.Folder + "/") + file.Replace('\\', '/');
                return "→ " + path + (local == null ? "" : Locate(start, choice.Folder, file) is { } full && File.Exists(full) ? L.T("  (ersetzt)", "  (replaces)") : L.T("  (neu)", "  (new)"));
            }).ToList();
            if (files.Length > 10) lines.Add(L.T($"… und {files.Length - 10} weitere", $"… and {files.Length - 10} more"));
            int hits = Hits(start, choice.Folder);
            lines.Add(local == null ? L.T("Das Spiel ist auf diesem PC nicht über den Launcher installiert. Prüfe die Pfade deshalb besonders genau.", "The game is not installed through the launcher on this PC, so check the paths carefully.")
                : hits == 0 ? L.T("ACHTUNG: Keine dieser Dateien gibt es in deinem installierten Spiel. Vermutlich stimmt der Ordner im ZIP nicht.", "WARNING: None of these files exist in your installed game. The folder inside the ZIP is probably wrong.")
                : L.T($"Verglichen mit deinem installierten Spiel: {hits} ersetzt, {files.Length - hits} neu.", $"Compared with your installed game: {hits} replaced, {files.Length - hits} new."));
            preview.Text = string.Join("\n", lines);
        }

        // One checkbox per file, grouped by folder. With very many files only the folders can be chosen.
        void ShowChanges(IReadOnlyList<ChangedFile> changes)
        {
            zipOptions.Visibility = Visibility.Collapsed; details.Visibility = Visibility.Visible;
            var total = Label("", 14, Accent);
            void Count()
            {
                var chosen = picks.Where(pick => pick.Box.IsChecked == true).ToArray();
                total.Text = L.T($"Ausgewählt: {chosen.Length} Datei(en), {MainWindow.FormatSize(chosen.Sum(pick => pick.File.Length))} vor dem Packen", $"Selected: {chosen.Length} file(s), {MainWindow.FormatSize(chosen.Sum(pick => pick.File.Length))} before packing");
            }
            void Group(string caption, IEnumerable<ChangedFile> files, bool selected)
            {
                var folders = files.GroupBy(file => file.Path.Contains('/') ? file.Path[..file.Path.LastIndexOf('/')] : "", StringComparer.OrdinalIgnoreCase).ToArray();
                if (folders.Length == 0) return;
                changeList.Children.Add(Label(caption, 15, null, true));
                foreach (var folder in folders)
                {
                    var members = folder.ToArray();
                    var all = new CheckBox { IsChecked = selected, Foreground = Accent, Margin = new Thickness(0, 4, 0, 4), Content = $"{(folder.Key.Length == 0 ? L.T("Spielordner", "Game folder") : folder.Key)}  ·  {members.Length} {L.T("Datei(en)", "file(s)")}  ·  {MainWindow.FormatSize(members.Sum(file => file.Length))}" };
                    changeList.Children.Add(all);
                    var boxes = members.Select(file => new CheckBox { IsChecked = selected, Foreground = System.Windows.Media.Brushes.WhiteSmoke, Margin = new Thickness(24, 2, 0, 2), Content = new TextBlock { Text = $"{file.Path[(file.Path.LastIndexOf('/') + 1)..]}  ·  {(file.IsNew ? L.T("neu", "new") : L.T("geändert", "changed"))}  ·  {MainWindow.FormatSize(file.Length)}" } }).ToArray();
                    for (int i = 0; i < members.Length; i++)
                    {
                        picks.Add((boxes[i], members[i]));
                        boxes[i].Click += (_, _) => { all.IsChecked = boxes.Any(box => box.IsChecked == true); Count(); };
                        if (changes.Count <= 300) changeList.Children.Add(boxes[i]);
                    }
                    all.Click += (_, _) => { foreach (var box in boxes) box.IsChecked = all.IsChecked; Count(); };
                }
            }
            Group(L.T("Diese Änderungen kommen in den Patch", "These changes go into the patch"), changes.Where(change => !change.Personal), true);
            Group(L.T("Persönlich oder vom Spiel erzeugt, deshalb nicht ausgewählt", "Personal or created by the game, so not selected"), changes.Where(change => change.Personal), false);
            changeList.Children.Add(total); Count();
        }

        void Reset()
        {
            archive = ""; files = Array.Empty<string>(); local = null; picks.Clear(); changeList.Children.Clear();
            version.Clear(); target.ItemsSource = null; preview.Text = ""; details.Visibility = Visibility.Collapsed;
            var item = Game();
            var patches = item == null ? Array.Empty<GamePatch>() : Current(item);
            form.Visibility = item != null && Checksum(item).Length == 64 ? Visibility.Visible : Visibility.Collapsed;
            remove.Visibility = patches.Length != 0 ? Visibility.Visible : Visibility.Collapsed;
            overview.Text = item == null ? L.T("Wähle oben zuerst ein vorhandenes Spiel aus.", "First choose an existing game above.")
                : Checksum(item).Length != 64 ? L.T("Dieses Spiel braucht zuerst ein gespeichertes Paket mit SHA-256.", "This game first needs a saved package with SHA-256.")
                : patches.Length == 0 ? L.T($"{item.Title}: Grundversion {SharePointClient.Value(item, list, "Version")}, noch keine Patches.", $"{item.Title}: base version {SharePointClient.Value(item, list, "Version")}, no patches yet.")
                : L.T($"{item.Title}: Grundversion {SharePointClient.Value(item, list, "Version")}, Patches: ", $"{item.Title}: base version {SharePointClient.Value(item, list, "Version")}, patches: ") + string.Join(", ", patches.Select(patch => patch.Version));
        }

        Button(form, L.T("ÄNDERUNGEN SUCHEN", "FIND CHANGES"), async (_, _) =>
        {
            if (Game() is not { } item) return;
            await RunAsync(async () =>
            {
                var installed = FindLocalInstallation(MainWindow.CatalogGameIdFor(list.Api, item.Id), Checksum(item)) ??
                    throw new InvalidDataException(L.T("Installiere das aktuelle Spielpaket zuerst über den Launcher auf diesem PC. Damit wird verglichen.", "First install the current game package on this PC with the launcher. It is used for the comparison."));
                string link = SharePointClient.DownloadLink(item, list); var patches = Current(item);
                var package = allFiles.FirstOrDefault(file => FileLinkOf(file) == link) ?? throw new InvalidDataException(L.T("Das Spielpaket fehlt im Spieleordner.", "The game package is missing in the games folder."));
                Status.Text = L.T("Vergleiche mit dem verteilten Paket …", "Comparing with the published package …");
                var contents = await ReadPublishedContentsAsync(package, Checksum(item));
                var published = new List<(GamePatch, PackageFile[])>();
                foreach (var patch in patches)
                    published.Add((patch, await ReadPublishedContentsAsync(allFiles.FirstOrDefault(file => file.Name == patch.FileName) ?? throw new InvalidDataException(L.T($"Die Datei zu Patch {patch.Version} fehlt im Spieleordner.", $"The file for patch {patch.Version} is missing in the games folder.")), patch.Checksum)));
                IProgress<string> progress = new Progress<string>(path => Status.Text = L.T("Prüfe ", "Checking ") + path);
                string start = StartExe(item);
                var result = await Task.Run(() => GamePatchDiff.Compare(installed.Executable, start, contents, published, progress.Report));
                if (!ReferenceEquals(Game(), item)) return;
                Reset();
                string behind = result.Outdated == 0 ? "" : L.T($" {result.Outdated} Datei(en) sind bei dir älter als der letzte Patch und wurden weggelassen. Klick im Launcher auf „Aktualisieren“.", $" {result.Outdated} file(s) on this PC are older than the last patch and were left out. Click “Update” in the launcher.");
                if (result.Changes.Count == 0) { Status.Text = L.T("Keine Änderungen: Dein installiertes Spiel entspricht dem verteilten Stand.", "No changes: your installed game matches the published state.") + behind; return; }
                ShowChanges(result.Changes);
                version.Text = GamePatchDiff.SuggestVersion(SharePointClient.Value(item, list, "Version"), patches);
                Status.Text = L.T($"{result.Changes.Count} geänderte oder neue Datei(en) gefunden.", $"{result.Changes.Count} changed or new file(s) found.") + behind;
            });
        });
        Button(form, L.T("FERTIGES PATCH-ZIP VERWENDEN", "USE A FINISHED PATCH ZIP"), async (_, _) =>
        {
            if (Game() is not { } item) return;
            var dialog = new OpenFileDialog { Filter = L.T("Patch-ZIP (*.zip)|*.zip", "Patch ZIP (*.zip)|*.zip"), CheckFileExists = true, Title = L.T("ZIP mit den geänderten Dateien auswählen", "Choose the ZIP with the changed files") };
            if (dialog.ShowDialog(this) != true) return;
            await RunAsync(async () =>
            {
                string[] found = await Task.Run(() => { using var zip = ZipFile.OpenRead(dialog.FileName); return GamePatch.ReadFiles(zip); });
                if (!ReferenceEquals(Game(), item)) return;
                Reset();
                archive = dialog.FileName; files = found; local = FindLocalInstallation(MainWindow.CatalogGameIdFor(list.Api, item.Id), Checksum(item));
                string start = StartExe(item); string[] folders = GamePatch.StartFolders(start);
                var choices = Enumerable.Range(0, folders.Length + 1).Select(count => string.Join("/", folders.Take(count)))
                    .Select(folder => new PatchTarget(folder, folder.Length == 0 ? L.T("Oberste Ebene des Spielpakets", "Top level of the game package") : folder)).ToArray();
                target.ItemsSource = choices;
                // Suggest the folder where most files already exist; otherwise recognise the outer folder or the start EXE.
                var best = choices.OrderByDescending(choice => Hits(start, choice.Folder)).First();
                string exeName = start.Split('\\', '/').Last();
                target.SelectedItem = choices.Length == 1 || Hits(start, best.Folder) > 0 ? best
                    : files.All(file => file.Replace('\\', '/').StartsWith(folders[0] + "/", StringComparison.OrdinalIgnoreCase)) ? choices[0]
                    : files.Contains(exeName, StringComparer.OrdinalIgnoreCase) ? choices[choices.Length - 1] : null;
                zipOptions.Visibility = details.Visibility = Visibility.Visible;
                version.Text = GamePatchDiff.SuggestVersion(SharePointClient.Value(item, list, "Version"), Current(item));
                ShowPreview();
                Status.Text = L.T($"Patch gelesen: {files.Length} Datei(en).", $"Patch read: {files.Length} file(s).");
            });
        }, true);
        details = new StackPanel { Visibility = Visibility.Collapsed }; form.Children.Add(details);
        changeList = new StackPanel(); details.Children.Add(changeList);
        zipOptions = new StackPanel(); details.Children.Add(zipOptions);
        target = Select(zipOptions, L.T("Wohin gehören die Dateien aus dem ZIP?", "Where do the files from the ZIP belong?"), Array.Empty<PatchTarget>(), "Label");
        target.SelectionChanged += (_, _) => ShowPreview();
        preview = Label("", 13, Muted); zipOptions.Children.Add(preview);
        version = Field(details, L.T("Neue Version nach dem Patch (z. B. 1.1)", "New version after the patch (e.g. 1.1)"));
        var bar = new ProgressBar { Height = 10, Minimum = 0, Maximum = 100, Foreground = Accent, Margin = new Thickness(0, 12, 0, 12) }; details.Children.Add(bar);
        Button(details, L.T("PATCH VERÖFFENTLICHEN", "PUBLISH PATCH"), async (_, _) =>
        {
            if (Game() is not { } item) return;
            var chosen = picks.Where(pick => pick.Box.IsChecked == true).Select(pick => pick.File).ToArray();
            if (archive.Length == 0 && chosen.Length == 0) { Status.Text = L.T("Wähle mindestens eine Datei aus.", "Select at least one file."); return; }
            string folder = "";
            if (archive.Length != 0 && target.SelectedItem is PatchTarget choice) folder = choice.Folder;
            else if (archive.Length != 0) { Status.Text = L.T("Wähle zuerst den Zielordner.", "Choose the target folder first."); return; }
            string name = version.Text.Trim(); var existing = Current(item);
            if (name.Length is 0 or > 40) { Status.Text = L.T("Gib die neue Version ein (höchstens 40 Zeichen).", "Enter the new version (at most 40 characters)."); return; }
            if (name.Equals(SharePointClient.Value(item, list, "Version"), StringComparison.OrdinalIgnoreCase) || existing.Any(patch => patch.Version.Equals(name, StringComparison.OrdinalIgnoreCase)))
            { Status.Text = L.T("Diese Version gibt es schon. Gib eine neue ein.", "This version already exists. Enter a new one."); return; }
            if (!Confirm(L.T($"Patch {name} für {item.Title} mit {(archive.Length != 0 ? files.Length : chosen.Length)} Datei(en) an alle verteilen?", $"Distribute patch {name} for {item.Title} with {(archive.Length != 0 ? files.Length : chosen.Length)} file(s) to everyone?"))) return;
            string source = archive;
            await RunAsync(async () =>
            {
                string scratchFolder = Path.Combine(Path.GetTempPath(), "dhn-patch-" + Guid.NewGuid().ToString("N"));
                using var cancellation = new CancellationTokenSource(); uploadCancellation = cancellation; CancelUploadButton.Visibility = Visibility.Visible;
                try
                {
                    Directory.CreateDirectory(scratchFolder);
                    if (source.Length == 0) Status.Text = L.T("Packe die geänderten Dateien …", "Packing the changed files …");
                    string copy = Path.Combine(scratchFolder, "patch.zip");
                    // Hash and upload the same private copy, so a change to the chosen file cannot slip in between.
                    string hash = await Task.Run(() => { if (source.Length != 0) File.Copy(source, copy); else GamePatchDiff.Pack(chosen, copy); using var stream = File.OpenRead(copy); return Compat.ToHex(Compat.Sha256(stream)); });
                    if (existing.Any(patch => patch.Checksum.Equals(hash, StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException(L.T("Genau dieses ZIP ist schon als Patch veröffentlicht.", "Exactly this ZIP is already published as a patch."));
                    string title = new((source.Length != 0 ? Path.GetFileNameWithoutExtension(source) : item.Title + " " + name).Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or ' ' ? c : '_').ToArray());
                    if (title.Length > 60) title = title[..60];
                    string upload = Path.Combine(scratchFolder, "DHN-Patch-" + hash[..12] + "-" + title.Trim() + ".zip");
                    File.Move(copy, upload);
                    // An earlier attempt may have uploaded the file without reaching the catalog. The name contains the
                    // checksum, so the same content can be written again.
                    var result = await client!.UploadPatchAsync(config.VotesUrl, config.LibraryUrl, upload, new Progress<double>(value => { bar.Value = value; Status.Text = $"Upload {value:F0} %"; }), cancellation.Token);
                    var patch = new GamePatch(name, result.Checksum, Checksum(item), folder, result.File.Name);
                    await client.SavePatchesAsync(list, item, existing.Append(patch).ToArray());
                    await LoadPageAsync("games"); Status.Text = L.T($"Patch {name} für {item.Title} ist veröffentlicht.", $"Patch {name} for {item.Title} is published.");
                }
                catch (OperationCanceledException) { Status.Text = L.T("Upload abgebrochen.", "Upload cancelled."); }
                finally
                {
                    uploadCancellation = null; CancelUploadButton.Visibility = Visibility.Collapsed;
                    try { if (Directory.Exists(scratchFolder)) Directory.Delete(scratchFolder, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            });
        });
        remove = Button(form, L.T("LETZTEN PATCH ZURÜCKZIEHEN", "WITHDRAW LAST PATCH"), async (_, _) =>
        {
            if (Game() is not { } item || Current(item) is not { Length: > 0 } patches) return;
            var last = patches[patches.Length - 1];
            if (!Confirm(L.T($"Patch {last.Version} für {item.Title} zurückziehen? Wer ihn schon installiert hat, behält ihn.", $"Withdraw patch {last.Version} for {item.Title}? Anyone who already installed it keeps it."))) return;
            await RunAsync(async () =>
            {
                await client!.SavePatchesAsync(list, item, patches.Take(patches.Length - 1).ToArray());
                if (allFiles.FirstOrDefault(file => file.Name == last.FileName) is { } file) await client.RecycleFileAsync(config.VotesUrl, config.LibraryUrl, file);
                await LoadPageAsync("games"); Status.Text = L.T($"Patch {last.Version} zurückgezogen.", $"Patch {last.Version} withdrawn.");
            });
        }, true);
        selected.SelectionChanged += (_, _) => Reset();
        Reset();
    }

    private string FileLinkOf(SharePointFile file) => SharePointClient.FileLink(config.LibraryUrl, file);

    // The table of contents of a published ZIP. Uses the copy the launcher downloaded on this PC if it is still there,
    // otherwise reads just the end of the file on OneDrive. If OneDrive only sends whole files, small ZIPs are loaded
    // completely and for large packages the admin picks the local copy.
    private async Task<PackageFile[]> ReadPublishedContentsAsync(SharePointFile file, string checksum)
    {
        if (!file.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(L.T("Der Vergleich geht nur mit ZIP-Paketen.", "The comparison only works with ZIP packages."));
        static PackageFile[] ReadLocal(string path) { using var stream = File.OpenRead(path); return GamePatchDiff.ReadContents(stream); }
        if (FindDownloadedPackage(checksum, file.Length) is { } downloaded) return await Task.Run(() => ReadLocal(downloaded));

        // The REST address (.../$value) ignores byte ranges and always sends the whole file; download.aspx supports them.
        var ranged = new[] { SharePointClient.DownloadUrl(config.VotesUrl, file), new Uri(FileLinkOf(file)) };
        var complete = SharePointClient.DownloadContentUrl(config.VotesUrl, file);
        if (ranged.Append(complete).Any(address => !trusted.AllowsDownload(address.AbsoluteUri) || address.IdnHost != new Uri(config.LibraryUrl).IdnHost))
            throw new InvalidDataException(L.T("Die Datei liegt außerhalb des DHN-Workspaces.", "The file is outside the DHN workspace."));
        var headers = new Dictionary<Uri, string>();
        foreach (var address in ranged.Append(complete))
            headers[address] = string.Join("; ", (await Browser.CoreWebView2.CookieManager.GetCookiesAsync(address.AbsoluteUri)).Select(cookie => cookie.Name + "=" + cookie.Value));
        var contents = await Task.Run(() =>
        {
            using var handler = new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
            using var http = new System.Net.Http.HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
            foreach (var address in ranged)
            {
                try
                {
                    using var stream = new BlockStream(file.Length, (offset, count) =>
                    {
                        using var response = MainWindow.OpenDownloadResponseAsync(http, address, headers[address], null, offset, CancellationToken.None, offset + count - 1).GetAwaiter().GetResult();
                        var range = response.Content.Headers.ContentRange;
                        if (response.StatusCode != System.Net.HttpStatusCode.PartialContent || range?.From != offset || range?.Length != file.Length)
                            throw new IOException("HTTP " + (int)response.StatusCode);
                        return response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                    });
                    return GamePatchDiff.ReadContents(stream);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Net.Http.HttpRequestException or OperationCanceledException) { /* Try the next way. */ }
            }
            if (file.Length > 500_000_000) return null;
            string copy = Path.Combine(Path.GetTempPath(), "dhn-compare-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                using (var response = MainWindow.OpenDownloadResponseAsync(http, complete, headers[complete], null, 0, CancellationToken.None).GetAwaiter().GetResult())
                {
                    if (response.StatusCode != System.Net.HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType == "text/html")
                        throw new IOException(L.T($"'{file.Name}' konnte nicht von OneDrive geladen werden (HTTP {(int)response.StatusCode}).", $"'{file.Name}' could not be loaded from OneDrive (HTTP {(int)response.StatusCode})."));
                    using var input = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
                    using var output = File.Create(copy);
                    input.CopyTo(output);
                }
                return ReadLocal(copy);
            }
            finally { try { File.Delete(copy); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
        });
        if (contents != null) return contents;

        if (!Confirm(L.T($"OneDrive liefert '{file.Name}' nur am Stück ({MainWindow.FormatSize(file.Length)}). Hast du dieses ZIP noch auf dem PC? Dann wähle es jetzt aus, es wird nur zum Vergleichen gelesen.", $"OneDrive only delivers '{file.Name}' as a whole ({MainWindow.FormatSize(file.Length)}). Do you still have this ZIP on your PC? Then choose it now; it is only read for the comparison.")))
            throw new OperationCanceledException(L.T("Vergleich abgebrochen.", "Comparison cancelled."));
        var dialog = new OpenFileDialog { Filter = L.T("Spielpaket (*.zip)|*.zip", "Game package (*.zip)|*.zip"), FileName = file.Name, CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) throw new OperationCanceledException(L.T("Vergleich abgebrochen.", "Comparison cancelled."));
        if (new FileInfo(dialog.FileName).Length != file.Length) throw new InvalidDataException(L.T("Dieses ZIP ist nicht das verteilte Paket: Die Größe stimmt nicht überein.", "This ZIP is not the published package: the size does not match."));
        return await Task.Run(() => ReadLocal(dialog.FileName));
    }

    // Finished launcher downloads were checked against this SHA-256 before they were installed.
    private string? FindDownloadedPackage(string checksum, long length)
    {
        try
        {
            string path = Path.Combine(root, "downloads.json");
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<List<DownloadRecord>>(File.ReadAllText(path), WorkspaceConfiguration.Json)?
                .Where(record => record.State == "Installiert" && record.Package.Checksum.Equals(checksum, StringComparison.OrdinalIgnoreCase))
                .Select(record => record.FilePath).FirstOrDefault(file => File.Exists(file) && new FileInfo(file).Length == length);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    private InstalledGame? FindLocalInstallation(string gameId, string checksum)
    {
        try
        {
            string path = Path.Combine(root, "installed-games.json");
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<List<InstalledGame>>(File.ReadAllText(path), WorkspaceConfiguration.Json)?
                .FirstOrDefault(game => game.Id == gameId && game.Checksum.Equals(checksum, StringComparison.OrdinalIgnoreCase) && File.Exists(game.Executable));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }
}
