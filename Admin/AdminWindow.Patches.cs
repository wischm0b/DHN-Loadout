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
        var card = Card(L.T("Patch verteilen", "Distribute a patch"), L.T("ZIP nur mit den geänderten Dateien. Der Launcher kopiert sie in das installierte Spiel und sichert ersetzte Dateien.", "A ZIP with only the changed files. The launcher copies them into the installed game and keeps replaced files."));
        var overview = Label("", 14, Accent); card.Children.Add(overview);
        var form = new StackPanel(); card.Children.Add(form);
        string archive = ""; string[] files = Array.Empty<string>();
        InstalledGame? local = null;
        TextBox version = null!; ComboBox target = null!; TextBlock preview = null!; StackPanel details = null!; Button remove = null!;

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

        void Reset()
        {
            archive = ""; files = Array.Empty<string>(); local = null;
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

        Button(form, L.T("PATCH-ZIP AUSWÄHLEN", "CHOOSE PATCH ZIP"), async (_, _) =>
        {
            if (Game() is not { } item) return;
            var dialog = new OpenFileDialog { Filter = L.T("Patch-ZIP (*.zip)|*.zip", "Patch ZIP (*.zip)|*.zip"), CheckFileExists = true, Title = L.T("ZIP mit den geänderten Dateien auswählen", "Choose the ZIP with the changed files") };
            if (dialog.ShowDialog(this) != true) return;
            await RunAsync(async () =>
            {
                string[] found = await Task.Run(() => { using var zip = ZipFile.OpenRead(dialog.FileName); return GamePatch.ReadFiles(zip); });
                if (!ReferenceEquals(Game(), item)) return;
                archive = dialog.FileName; files = found; local = FindLocalInstallation(SharePointClientGameId(list, item), Checksum(item));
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
                details.Visibility = Visibility.Visible;
                ShowPreview();
                Status.Text = L.T($"Patch gelesen: {files.Length} Datei(en).", $"Patch read: {files.Length} file(s).");
            });
        }, true);
        details = new StackPanel { Visibility = Visibility.Collapsed }; form.Children.Add(details);
        target = Select(details, L.T("Wohin gehören die Dateien aus dem ZIP?", "Where do the files from the ZIP belong?"), Array.Empty<PatchTarget>(), "Label");
        target.SelectionChanged += (_, _) => ShowPreview();
        preview = Label("", 13, Muted); details.Children.Add(preview);
        version = Field(details, L.T("Neue Version nach dem Patch (z. B. 1.1)", "New version after the patch (e.g. 1.1)"));
        var bar = new ProgressBar { Height = 10, Minimum = 0, Maximum = 100, Foreground = Accent, Margin = new Thickness(0, 12, 0, 12) }; details.Children.Add(bar);
        Button(details, L.T("PATCH VERÖFFENTLICHEN", "PUBLISH PATCH"), async (_, _) =>
        {
            if (Game() is not { } item || archive.Length == 0) return;
            if (target.SelectedItem is not PatchTarget choice) { Status.Text = L.T("Wähle zuerst den Zielordner.", "Choose the target folder first."); return; }
            string name = version.Text.Trim(); var existing = Current(item);
            if (name.Length is 0 or > 40) { Status.Text = L.T("Gib die neue Version ein (höchstens 40 Zeichen).", "Enter the new version (at most 40 characters)."); return; }
            if (name.Equals(SharePointClient.Value(item, list, "Version"), StringComparison.OrdinalIgnoreCase) || existing.Any(patch => patch.Version.Equals(name, StringComparison.OrdinalIgnoreCase)))
            { Status.Text = L.T("Diese Version gibt es schon. Gib eine neue ein.", "This version already exists. Enter a new one."); return; }
            if (!Confirm(L.T($"Patch {name} für {item.Title} mit {files.Length} Datei(en) an alle verteilen?", $"Distribute patch {name} for {item.Title} with {files.Length} file(s) to everyone?"))) return;
            string source = archive;
            await RunAsync(async () =>
            {
                string scratchFolder = Path.Combine(Path.GetTempPath(), "dhn-patch-" + Guid.NewGuid().ToString("N"));
                using var cancellation = new CancellationTokenSource(); uploadCancellation = cancellation; CancelUploadButton.Visibility = Visibility.Visible;
                try
                {
                    Directory.CreateDirectory(scratchFolder);
                    string copy = Path.Combine(scratchFolder, "patch.zip");
                    // Hash and upload the same private copy, so a change to the chosen file cannot slip in between.
                    string hash = await Task.Run(() => { File.Copy(source, copy); using var stream = File.OpenRead(copy); return Compat.ToHex(Compat.Sha256(stream)); });
                    if (existing.Any(patch => patch.Checksum.Equals(hash, StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException(L.T("Genau dieses ZIP ist schon als Patch veröffentlicht.", "Exactly this ZIP is already published as a patch."));
                    string title = new(Path.GetFileNameWithoutExtension(source).Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or ' ' ? c : '_').ToArray());
                    if (title.Length > 60) title = title[..60];
                    string upload = Path.Combine(scratchFolder, "DHN-Patch-" + hash[..12] + "-" + title.Trim() + ".zip");
                    File.Move(copy, upload);
                    // An earlier attempt may have uploaded the file without reaching the catalog. The name contains the
                    // checksum, so the same content can be written again.
                    var result = await client!.UploadPatchAsync(config.VotesUrl, config.LibraryUrl, upload, new Progress<double>(value => { bar.Value = value; Status.Text = $"Upload {value:F0} %"; }), cancellation.Token);
                    var patch = new GamePatch(name, result.Checksum, Checksum(item), choice.Folder, result.File.Name);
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

    private static string SharePointClientGameId(SharePointList list, SharePointItem item) => MainWindow.CatalogGameIdFor(list.Api, item.Id);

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
