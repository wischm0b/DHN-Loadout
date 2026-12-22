using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Rectangle = System.Windows.Shapes.Rectangle;
using Path = System.IO.Path;
using Microsoft.Win32;

namespace DHN.Launcher;

// Game suggestions with comments, and the upload for accepted suggestions. The admin grants the chosen
// person write access to one personal inbox folder; the launcher uploads into it with the person's own
// Microsoft session, so there is no link anybody could see or pass on.
public partial class MainWindow
{
    private IReadOnlyList<CommunityEntry> suggestionComments = Array.Empty<CommunityEntry>();
    private IReadOnlyList<CommunityEntry> uploadRequests = Array.Empty<CommunityEntry>();
    private Dictionary<int, CommunityEntry> suggestionAuthors = new();
    private CancellationTokenSource? requestUpload;
    private static string CommentKey(int suggestionId) => "s:" + suggestionId;

    private async Task LoadSuggestionExtrasAsync(SharePointClient client)
    {
        try { myAccountId ??= await client.ReadCurrentUserIdAsync(configuration.VotesUrl); } catch { }
        await LoadCrewNamesAsync(client);
        try { suggestionComments = await client.ReadEntriesAsync(CommunityUrl(CommunityKind.Comments), CommunityKind.Comments, 500); }
        catch { suggestionComments = Array.Empty<CommunityEntry>(); }
        // Who suggested what: SharePoint stamps the author, so nobody can suggest in someone else's name.
        try { suggestionAuthors = (await client.ReadEntriesAsync(CommunityUrl(CommunityKind.Suggestions), CommunityKind.Suggestions, 500)).ToDictionary(entry => entry.Id); }
        catch { suggestionAuthors = new(); }
        try { uploadRequests = await client.ReadEntriesAsync(CommunityUrl(CommunityKind.Requests), CommunityKind.Requests, 200); }
        catch { uploadRequests = Array.Empty<CommunityEntry>(); }
        UpdateRequestBadge();
    }

    private bool IsMine(CommunityEntry request)
    {
        if (myAccountId is not int me || request.Target != me.ToString(System.Globalization.CultureInfo.InvariantCulture)) return false;
        try { return request.Folder.StartsWith(SharePointClient.InboxRoot(configuration) + "/", StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    private void UpdateRequestBadge()
    {
        int open = uploadRequests.Count(IsMine);
        SuggestionBadge.Visibility = open > 0 ? Visibility.Visible : Visibility.Collapsed;
        SuggestionBadgeText.Text = open.ToString();
    }

    // Runs with the unread-chat poll: tells the chosen person that files are wanted from them.
    private async Task CheckUploadRequestsAsync()
    {
        if (!workspaceAuthenticated || workspaceClient == null || activePage == "suggestions") return;
        try
        {
            myAccountId ??= await workspaceClient.ReadCurrentUserIdAsync(configuration.VotesUrl);
            bool hadRequests = uploadRequests.Any(IsMine);
            uploadRequests = await workspaceClient.ReadEntriesAsync(CommunityUrl(CommunityKind.Requests), CommunityKind.Requests, 200);
            UpdateRequestBadge();
            if (!hadRequests && uploadRequests.FirstOrDefault(IsMine) is { } request)
                Status.Text = L.T($"Du wurdest gebeten, die Dateien für „{request.Title}“ bereitzustellen. Siehe Spielvorschläge.", $"You were asked to provide the files for “{request.Title}”. See Game suggestions.");
        }
        catch { /* Optional until the admin has set up the list. */ }
    }

    private void ShowSuggestions(SharePointList list)
    {
        NativeContent.Children.Clear();
        var card = AddCard(L.T("Spiel vorschlagen", "Suggest a game")); var title = new TextBox(); card.Children.Add(WithPlaceholder(title, L.T("Name", "Name"), new Thickness(0, 8, 0, 0)));
        var description = new TextBox { AcceptsReturn = true, MinHeight = 64, TextWrapping = TextWrapping.Wrap }; card.Children.Add(WithPlaceholder(description, L.T("Infos", "Details"), new Thickness(0, 8, 0, 0)));
        var add = Action(L.T("VORSCHLAG SENDEN", "SEND SUGGESTION")); card.Children.Add(add);
        add.Click += async (_, _) => { try { await workspaceClient!.AddSuggestionAsync(list, title.Text.Trim(), description.Text.Trim()); await ShowPageAsync("suggestions"); } catch (Exception ex) { Status.Text = ex.Message; } };
        if (list.Items.Count == 0) { AddCard(L.T("Noch keine Vorschläge", "No suggestions yet")); return; }
        // Accepted suggestions first, then the newest.
        foreach (var entry in list.Items.OrderByDescending(item => uploadRequests.Any(request => request.GameId == item.Id.ToString())).ThenByDescending(item => item.Id))
            AddSuggestionCard(list, entry);
    }

    private void AddSuggestionCard(SharePointList list, SharePointItem entry)
    {
        var request = uploadRequests.Where(candidate => candidate.GameId == entry.Id.ToString()).OrderByDescending(candidate => candidate.Id).FirstOrDefault();
        var card = new StackPanel();
        var head = new DockPanel { LastChildFill = true };
        if (request != null)
        {
            var badge = new Border { Background = new SolidColorBrush(Color.FromArgb(60, 86, 233, 255)), CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 4, 10, 4), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(12, 2, 0, 0), Child = Label(L.T("✓ ANGENOMMEN", "✓ ACCEPTED"), 11, Accent, true) };
            DockPanel.SetDock(badge, Dock.Right); head.Children.Add(badge);
        }
        head.Children.Add(Label(entry.Title, 21, null, true));
        card.Children.Add(head);
        if (suggestionAuthors.TryGetValue(entry.Id, out var origin) && origin.AuthorId != 0)
        {
            var by = Label(L.T($"Vorgeschlagen von {Who(origin)}  ·  {origin.CreatedUtc.ToLocalTime():dd.MM.yyyy}", $"Suggested by {Who(origin)}  ·  {origin.CreatedUtc.ToLocalTime():dd.MM.yyyy}"), 12, Accent, true);
            by.Margin = new Thickness(0, 3, 0, 0); card.Children.Add(by);
        }
        string text = SharePointClient.Value(entry, list, "Beschreibung");
        if (text.Length != 0) { var detail = Label(text, 13, Muted); detail.Margin = new Thickness(0, 7, 0, 0); card.Children.Add(detail); }
        if (request != null)
        {
            var who = Label(IsMine(request) ? L.T("Der Vorschlag wurde angenommen. Du wurdest gebeten, die Spieldateien bereitzustellen.", "The suggestion was accepted. You were asked to provide the game files.") : L.T($"Die Dateien kommen von {request.Text}.", $"The files come from {request.Text}."), 13, Accent);
            who.Margin = new Thickness(0, 10, 0, 0); card.Children.Add(who);
            if (IsMine(request)) card.Children.Add(UploadZone(request));
        }
        AddComments(card, entry.Id);
        NativeContent.Children.Add(new Border { Background = CardBackground, CornerRadius = new CornerRadius(22), Padding = new Thickness(20), Margin = new Thickness(0, 0, 0, 12), Child = card });
    }

    private void AddComments(Panel card, int suggestionId)
    {
        var comments = suggestionComments.Where(comment => comment.GameId == CommentKey(suggestionId)).OrderBy(comment => comment.Id).ToArray();
        var box = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        box.Children.Add(Label(comments.Length == 0 ? L.T("Kommentare", "Comments") : L.T($"Kommentare ({comments.Length})", $"Comments ({comments.Length})"), 12, Muted, true));
        foreach (var comment in comments)
        {
            var line = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
            line.Children.Add(Label($"{Who(comment)}  ·  {comment.CreatedUtc.ToLocalTime():dd.MM. HH:mm}", 11, Accent, true));
            var body = Label(comment.Text, 14); body.Margin = new Thickness(0, 2, 0, 0); line.Children.Add(body);
            box.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(28, 29, 52)), CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 6, 0, 0), Child = line });
        }
        var input = new TextBox { MaxLength = 1000, ToolTip = L.T("Enter sendet den Kommentar.", "Enter sends the comment.") };
        var row = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 8, 0, 0) };
        var send = new Button { Content = L.T("Senden", "Send"), Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 8, 14, 8) };
        DockPanel.SetDock(send, Dock.Right); row.Children.Add(send); row.Children.Add(WithPlaceholder(input, L.T("Kommentar schreiben …", "Write a comment …"), new Thickness(0)));
        box.Children.Add(row);
        async Task SendAsync()
        {
            string text = input.Text.Trim();
            if (text.Length == 0 || workspaceClient == null) return;
            send.IsEnabled = input.IsEnabled = false;
            try
            {
                await workspaceClient.AddEntryAsync(CommunityUrl(CommunityKind.Comments), CommunityKind.Comments, "Kommentar", new Dictionary<string, string> { ["DhnGameId"] = CommentKey(suggestionId), ["DhnDescription"] = text });
                await ShowPageAsync("suggestions");
            }
            catch (UnauthorizedAccessException) { Status.Text = L.T("Kommentare sind für dich noch nicht freigeschaltet. Der Admin muss den Zugriff synchronisieren.", "Comments are not enabled for you yet. The admin needs to sync access."); }
            catch (SharePointRequestException ex) when (ex.StatusCode is 400 or 404) { Status.Text = L.T("Kommentare sind noch nicht eingerichtet. Der Admin muss den Zugriff synchronisieren.", "Comments are not set up yet. The admin needs to sync access."); }
            catch (Exception ex) { Status.Text = L.T("Kommentar konnte nicht gesendet werden: ", "Comment could not be sent: ") + ex.Message; }
            finally { send.IsEnabled = input.IsEnabled = true; }
        }
        send.Click += async (_, _) => await SendAsync();
        input.KeyDown += async (_, args) => { if (args.Key == Key.Enter) { args.Handled = true; await SendAsync(); } };
        card.Children.Add(box);
    }

    private FrameworkElement UploadZone(CommunityEntry request)
    {
        var zone = new Grid { Margin = new Thickness(0, 12, 0, 0), Background = new SolidColorBrush(Color.FromArgb(30, 105, 69, 212)), AllowDrop = true, MinHeight = 120 };
        var outline = new Rectangle { RadiusX = 16, RadiusY = 16, StrokeThickness = 1.5, StrokeDashArray = new DoubleCollection { 5, 3 }, Stroke = new SolidColorBrush(Color.FromRgb(155, 128, 248)) };
        zone.Children.Add(outline);
        zone.SizeChanged += (_, _) => zone.Clip = new RectangleGeometry(new Rect(0, 0, zone.ActualWidth, zone.ActualHeight), 16, 16);
        var content = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16) };
        content.Children.Add(new TextBlock { Text = "\uE898", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 26, Foreground = Accent, HorizontalAlignment = HorizontalAlignment.Center });
        var hint = Label(L.T("Spieldateien oder einen ganzen Ordner hierher ziehen", "Drag game files or a whole folder here"), 14, null, true); hint.TextAlignment = TextAlignment.Center; hint.Margin = new Thickness(0, 6, 0, 0); content.Children.Add(hint);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        var pickFiles = Action(L.T("Dateien wählen", "Choose files")); pickFiles.Style = (Style)FindResource("Secondary"); pickFiles.HorizontalAlignment = HorizontalAlignment.Center;
        var pickFolder = Action(L.T("Ordner wählen", "Choose folder")); pickFolder.Style = (Style)FindResource("Secondary");
        var cancel = Action(L.T("Abbrechen", "Cancel")); cancel.Style = (Style)FindResource("Secondary"); cancel.Visibility = Visibility.Collapsed;
        buttons.Children.Add(pickFiles); buttons.Children.Add(pickFolder); buttons.Children.Add(cancel); content.Children.Add(buttons);
        var progress = new ProgressBar { Height = 8, Minimum = 0, Maximum = 100, Margin = new Thickness(0, 12, 0, 0), Visibility = Visibility.Collapsed, MinWidth = 320 };
        var state = Label("", 12, Muted); state.TextAlignment = TextAlignment.Center; state.Margin = new Thickness(0, 6, 0, 0); state.Visibility = Visibility.Collapsed;
        content.Children.Add(progress); content.Children.Add(state);
        zone.Children.Add(content);

        async Task StartAsync(string[] paths)
        {
            if (paths.Length == 0) return;
            if (requestUpload != null) { Status.Text = L.T("Es läuft bereits ein Upload.", "An upload is already running."); return; }
            using var cancellation = new CancellationTokenSource();
            requestUpload = cancellation;
            void Guard(object? sender, CancelEventArgs args)
            {
                if (MessageBox.Show(L.T("Der Upload läuft noch. Trotzdem beenden? Bereits fertige Dateien bleiben erhalten.", "The upload is still running. Quit anyway? Finished files are kept."), "DHN Loadout", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) args.Cancel = true;
                else cancellation.Cancel();
            }
            Closing += Guard;
            pickFiles.IsEnabled = pickFolder.IsEnabled = zone.AllowDrop = false; cancel.Visibility = progress.Visibility = state.Visibility = Visibility.Visible;
            cancel.Click += (_, _) => cancellation.Cancel();
            try
            {
                var (count, bytes) = await UploadForRequestAsync(request, paths, (value, text) => { progress.Value = value; state.Text = text; Status.Text = "Upload: " + text; }, cancellation.Token);
                state.Text = L.T($"Fertig: {count} Datei(en), {FormatSize(bytes)} hochgeladen.", $"Done: {count} file(s), {FormatSize(bytes)} uploaded.");
                Status.Text = L.T("Upload abgeschlossen. Danke!", "Upload finished. Thanks!");
                try
                {
                    await workspaceClient!.AddEntryAsync(CommunityUrl(CommunityKind.Comments), CommunityKind.Comments, "Kommentar", new Dictionary<string, string>
                    { ["DhnGameId"] = CommentKey(int.Parse(request.GameId)), ["DhnDescription"] = L.T($"📦 Dateien hochgeladen: {count} Datei(en), {FormatSize(bytes)}.", $"📦 Files uploaded: {count} file(s), {FormatSize(bytes)}.") });
                }
                catch { /* The upload itself succeeded; the note is a courtesy. */ }
            }
            catch (OperationCanceledException) { state.Text = L.T("Upload abgebrochen. Bereits fertige Dateien bleiben erhalten; ein erneuter Upload überspringt sie.", "Upload cancelled. Finished files are kept and skipped by the next upload."); Status.Text = L.T("Upload abgebrochen.", "Upload cancelled."); }
            catch (UnauthorizedAccessException) { state.Text = L.T("Microsoft verweigert den Upload. Der Admin muss den Auftrag prüfen.", "Microsoft refuses the upload. The admin needs to check the request."); }
            catch (Exception ex) { state.Text = L.T("Upload fehlgeschlagen: ", "Upload failed: ") + ex.Message; Status.Text = state.Text; }
            finally
            {
                Closing -= Guard; requestUpload = null;
                pickFiles.IsEnabled = pickFolder.IsEnabled = zone.AllowDrop = true; cancel.Visibility = Visibility.Collapsed;
            }
        }

        zone.DragOver += (_, args) => { args.Effects = args.Data.GetDataPresent(DataFormats.FileDrop) && requestUpload == null ? DragDropEffects.Copy : DragDropEffects.None; args.Handled = true; };
        zone.Drop += async (_, args) => { if (args.Data.GetData(DataFormats.FileDrop) is string[] paths) await StartAsync(paths); };
        pickFiles.Click += async (_, _) =>
        {
            var dialog = new OpenFileDialog { Multiselect = true, Title = L.T("Spieldateien auswählen", "Choose game files"), CheckFileExists = true };
            if (dialog.ShowDialog(this) == true) await StartAsync(dialog.FileNames);
        };
        pickFolder.Click += async (_, _) =>
        {
            var dialog = new OpenFolderDialog { Title = L.T("Spielordner auswählen", "Choose game folder") };
            if (dialog.ShowDialog(this) == true) await StartAsync(new[] { dialog.FolderName });
        };
        return zone;
    }

    private async Task<(int Count, long Bytes)> UploadForRequestAsync(CommunityEntry request, string[] paths, Action<double, string> report, CancellationToken cancellationToken)
    {
        if (!IsMine(request) || workspaceClient == null) throw new UnauthorizedAccessException();
        string listUrl = configuration.VotesUrl;
        // Collect (local file, folder relative to the inbox) pairs; dropped folders keep their structure.
        var files = new List<(string Local, string Relative)>();
        foreach (string path in paths)
        {
            if (Directory.Exists(path))
            {
                string root = Path.GetFullPath(path).TrimEnd('\\', '/');
                string name = Path.GetFileName(root);
                foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    string relative = Path.GetDirectoryName(Compat.GetRelativePath(root, file)) ?? "";
                    files.Add((file, (name + "/" + relative.Replace('\\', '/')).TrimEnd('/')));
                }
            }
            else if (File.Exists(path)) files.Add((path, ""));
        }
        if (files.Count == 0) throw new InvalidDataException(L.T("Keine Dateien gefunden.", "No files found."));
        if (files.Any(file => Path.GetFileName(file.Local).StartsWith(".dhn-upload-", StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException(L.T("Ungültiger Dateiname.", "Invalid file name."));
        long total = Math.Max(1, files.Sum(file => new FileInfo(file.Local).Length)), done = 0;
        var created = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int index = 0;
        foreach (var (local, relative) in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            index++;
            string folder = request.Folder;
            foreach (string part in relative.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                folder += "/" + part;
                if (created.Add(folder)) await workspaceClient.EnsureFolderAsync(listUrl, folder);
            }
            long length = new FileInfo(local).Length;
            string name = Path.GetFileName(local);
            string label = $"{index}/{files.Count} · {name}";
            if (await workspaceClient.RemoteFileLengthAsync(listUrl, folder + "/" + name) == length) { done += length; report(100d * done / total, label + L.T(" (schon vorhanden)", " (already there)")); continue; }
            long before = done;
            await workspaceClient.UploadToFolderAsync(listUrl, folder, local, new Progress<double>(percent =>
                report(100d * (before + length * percent / 100d) / total, $"{label} · {100d * (before + length * percent / 100d) / total:F0} %")), cancellationToken, overwrite: true);
            done += length;
        }
        report(100, L.T("Fertig", "Done"));
        return (files.Count, done);
    }
}
