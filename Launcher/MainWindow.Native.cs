using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace DHN.Launcher;

public partial class MainWindow
{
    private string? pendingNativeResource;
    private int nativeVersion;
    private ulong nativeNavigationId;
    private SharePointClient? workspaceClient;
    private SharePointList? cachedCatalog;
    private IReadOnlyList<SharePointFile> cachedFiles = Array.Empty<SharePointFile>();
    private IReadOnlyDictionary<int, CommunityEntry> currentVotes = new Dictionary<int, CommunityEntry>();
    private bool votesAvailable;
    private int? myAccountId;
    private bool votePending, onlyInstalled;
    private Task<AdminIdentity?>? adminIdentityTask;
    private string catalogSearch = "";
    private int catalogRender;
    private static readonly Brush CardBackground = new SolidColorBrush(Color.FromRgb(22, 23, 42));
    private static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(86, 233, 255));
    private static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(154, 173, 193));
    private static readonly Lazy<BitmapImage> TileLogo = new(() =>
    {
        var image = new BitmapImage(); image.BeginInit(); image.UriSource = new Uri("pack://application:,,,/DHN-Logo-C-Transparent.png");
        image.DecodePixelWidth = 256; image.CacheOption = BitmapCacheOption.OnLoad; image.EndInit(); image.Freeze(); return image;
    });
    private sealed record CatalogCache(string Library, SharePointList Catalog, SharePointFile[] Files);
    private string CachePath => Path.Combine(settingsDirectory, "catalog-cache.json");

    private bool TryLoadCatalogCache()
    {
        try
        {
            if (!File.Exists(CachePath)) return false;
            var cache = JsonSerializer.Deserialize<CatalogCache>(File.ReadAllText(CachePath), WorkspaceConfiguration.Json);
            if (cache == null || cache.Library != configuration.LibraryUrl || cache.Catalog.Api != configuration.CatalogUrl) return false;
            cachedCatalog = cache.Catalog; cachedFiles = cache.Files; return true;
        }
        catch { return false; }
    }

    private void SaveCatalogCache()
    {
        if (cachedCatalog == null) return;
        Directory.CreateDirectory(settingsDirectory);
        File.WriteAllText(CachePath + ".tmp", JsonSerializer.Serialize(new CatalogCache(configuration.LibraryUrl, cachedCatalog, cachedFiles.ToArray()), WorkspaceConfiguration.Json));
        Compat.MoveOverwrite(CachePath + ".tmp", CachePath);
    }

    private void ClearCatalogCache() { if (File.Exists(CachePath)) File.Delete(CachePath); currentVotes = new Dictionary<int, CommunityEntry>(); votesAvailable = false; }

    private void UpdateAccountControls(bool online)
    {
        workspaceAuthenticated = online;
        Connection.Text = online ? "ONLINE" : "OFFLINE";
        ConnectionIndicator.Fill = online ? Accent : Brushes.SlateGray;
        AccountAction.Visibility = Connection.Visibility = ConnectionIndicator.Visibility = RefreshAccess.Visibility = online ? Visibility.Visible : Visibility.Collapsed;
        Sidebar.Visibility = PageHeading.Visibility = online ? Visibility.Visible : Visibility.Collapsed;
        SidebarColumn.Width = online ? new GridLength(207) : new GridLength(0);
        if (online)
        {
            LoginPanel.Visibility = LoginBack.Visibility = Visibility.Collapsed;
            try { Directory.CreateDirectory(settingsDirectory); File.WriteAllText(Path.Combine(settingsDirectory, "registration-visited"), "1"); } catch { }
        }
        if (!online) { AdminAccess.Visibility = Visibility.Collapsed; adminIdentityTask = null; myAccountId = null; }
    }

    private async void LoginAccess_Click(object sender, RoutedEventArgs e) { LoginNotice.Visibility = Visibility.Collapsed; initialSync = false; await ShowPageAsync("catalog"); }
    private async void AccountAction_Click(object sender, RoutedEventArgs e)
    {
        if (workspaceAuthenticated) Logout_Click(sender, e);
        else await ShowPageAsync("registration");
    }

    private async Task CheckAdminAsync(SharePointClient client)
    {
        adminIdentityTask ??= ReadAdminAsync(client);
        var administrator = await adminIdentityTask;
        if (administrator != null && workspaceAuthenticated && ReferenceEquals(client, workspaceClient)) AdminAccess.Visibility = Visibility.Visible;
    }

    private async Task<AdminIdentity?> ReadAdminAsync(SharePointClient client)
    {
        try { return await client.ReadAdminIdentityAsync(configuration.VotesUrl); }
        catch { return null; }
    }

    private async void OpenAdmin_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (workspaceClient == null || !workspaceAuthenticated) return;
            await workspaceClient.ReadAdminIdentityAsync(configuration.VotesUrl);
            var existing = Application.Current.Windows.OfType<DHN.Admin.AdminWindow>().FirstOrDefault();
            if (existing != null) existing.Activate();
            else
            {
                // No owner: whichever window was clicked last comes to the front. Its own taskbar button keeps it findable.
                var popup = new DHN.Admin.AdminWindow { ShowInTaskbar = true, WindowStartupLocation = WindowStartupLocation.Manual };
                popup.Left = Left + Math.Max(0, (ActualWidth - popup.Width) / 2); popup.Top = Top + Math.Max(0, (ActualHeight - popup.Height) / 2);
                if (WindowState == WindowState.Maximized) popup.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                Closed += (_, _) => { if (popup.IsLoaded) popup.Close(); };
                popup.Closed += async (_, _) => { if (workspaceAuthenticated && workspaceClient != null && activePage is "catalog" or "votes") await ShowPageAsync(activePage); };
                popup.Show();
            }
        }
        catch (Exception ex) { AdminAccess.Visibility = Visibility.Collapsed; Status.Text = ex.Message; }
    }

    private async Task NativeNavigationCompletedAsync(CoreWebView2NavigationCompletedEventArgs navigation)
    {
        string? resource = pendingNativeResource;
        if (resource == null || navigation.NavigationId != nativeNavigationId || navigation.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled ||
            !TrustedNavigation.TryHttps(resource, out Uri target) || !TrustedNavigation.TryHttps(Browser.CoreWebView2.Source, out Uri source) || source.IdnHost != target.IdnHost) return;
        pendingNativeResource = null;
        Browser.Visibility = Visibility.Collapsed;
        if (!navigation.IsSuccess) { if (!workspaceAuthenticated) ShowLoginGate(); Status.Text = L.T("Die Verbindung wurde unterbrochen.", "The connection was interrupted."); return; }
        workspaceClient ??= new SharePointClient(Browser.CoreWebView2);
        await LoadNativePageAsync(resource, activePage, nativeVersion);
    }

    private async Task LoadNativePageAsync(string resource, string page, int version)
    {
        var client = workspaceClient!;
        Status.Text = L.T("DHN-Daten werden synchronisiert …", "Syncing DHN data …");
        try
        {
            if (page == "catalog" || page == "library")
            {
                var list = await client.ReadListAsync(configuration.CatalogUrl);
                if (version != nativeVersion) return;
                var files = await client.ReadFilesAsync(configuration.LibraryUrl, configuration.VotesUrl);
                if (version != nativeVersion) return;
                cachedCatalog = list; cachedFiles = files;
                try { SaveCatalogCache(); } catch { }
                UpdateAccountControls(true); initialSync = false;
                StartPresence();
                // Also only now: the first check needs workspaceAuthenticated.
                StartUnreadPolling();
                ConfirmFirstAccess();
                // Only after UpdateAccountControls: the update check needs workspaceAuthenticated, which is set there.
                // Called earlier, the first sync of every session skipped the check.
                _ = CheckForUpdateAsync(files);
                RefreshCatalogFromCache();
                Browser.Visibility = WebPanel.Visibility = Visibility.Collapsed; NativePanel.Visibility = Visibility.Visible;
                Status.Text = L.T("Spielekatalog synchronisiert.", "Game catalog synced.");
                _ = CheckAdminAsync(client);
                try { await LoadVotesAsync(client, version); if (version == nativeVersion) RefreshCatalogFromCache(); }
                catch (Exception ex) { if (version == nativeVersion) Status.Text = L.T("Stimmen konnten nicht geladen werden: ", "Votes could not be loaded: ") + ex.Message; }
                await LoadCrewNamesAsync(client);
                await LoadInstallationsAsync(client);
                if (version == nativeVersion) RefreshCatalogFromCache();
                return;
            }
            if (page == "votes")
            {
                if (cachedCatalog == null) { cachedCatalog = await client.ReadListAsync(configuration.CatalogUrl); if (version != nativeVersion) return; }
                await LoadVotesAsync(client, version); if (version != nativeVersion) return; ShowVotes();
            }
            else if (page == "crew")
            {
                await LoadCrewAsync(client, version);
                if (version != nativeVersion) return;
            }
            else if (page == "chat")
            {
                adminIdentityTask ??= ReadAdminAsync(client);
                await adminIdentityTask;
                if (version != nativeVersion) return;
                await LoadChatAsync(client, version);
                if (version != nativeVersion) return;
            }
            else
            {
                var list = await client.ReadListAsync(resource);
                if (version != nativeVersion) return;
                if (page == "suggestions") { await LoadSuggestionExtrasAsync(client); if (version != nativeVersion) return; ShowSuggestions(list); }
                else ShowCommunity(list, false);
            }
            UpdateAccountControls(true); initialSync = false; _ = CheckAdminAsync(client); StartPresence();
            Browser.Visibility = WebPanel.Visibility = Visibility.Collapsed; NativePanel.Visibility = Visibility.Visible;
            Status.Text = L.T("DHN-Workspace synchronisiert.", "DHN workspace synced.");
        }
        catch (Exception ex)
        {
            if (version != nativeVersion) return;
            initialSync = false;
            if (!workspaceAuthenticated && ex is UnauthorizedAccessException && ex.Message.Contains("HTTP 403", StringComparison.Ordinal))
            {
                // Signed in with Microsoft and the invitation accepted, but no DHN slot assigned yet.
                ShowLoginGate();
                ShowLoginNotice(L.T("Du bist bei Microsoft angemeldet und hast die Einladung angenommen. Der Admin muss dir jetzt noch deinen DHN-Platz zuweisen; das passiert meist automatisch innerhalb weniger Minuten. Versuch die Anmeldung danach noch einmal.",
                    "You are signed in with Microsoft and accepted the invitation. The admin still needs to assign your DHN slot; this usually happens automatically within a few minutes. Then try signing in again."), false);
                Status.Text = L.T("Zugang noch nicht zugewiesen.", "Access not assigned yet.");
                return;
            }
            if (!workspaceAuthenticated || (ex is UnauthorizedAccessException && ex.Message.Contains("HTTP 401", StringComparison.Ordinal)))
            { ShowLoginGate(); Status.Text = ex.Message; return; }
            if (page == "catalog" && cachedCatalog != null) { RefreshCatalogFromCache(); WebPanel.Visibility = Visibility.Collapsed; NativePanel.Visibility = Visibility.Visible; }
            else { WebPanel.Visibility = Visibility.Collapsed; NativePanel.Visibility = Visibility.Visible; NativeContent.Children.Clear(); AddCard(L.T("Daten nicht verfügbar", "Data not available"), ex.Message); }
            Status.Text = ex.Message;
        }
    }

    private async Task LoadVotesAsync(SharePointClient client, int version)
    {
        myAccountId ??= await client.ReadCurrentUserIdAsync(configuration.VotesUrl);
        try
        {
            var entries = await client.ReadEntriesAsync(CommunityUrl(CommunityKind.Votes), CommunityKind.Votes, 500);
            if (version != nativeVersion) return;
            currentVotes = SharePointClient.CurrentVotes(entries); votesAvailable = true;
        }
        catch (SharePointRequestException ex) when (ex.StatusCode is 400 or 404)
        {
            // The admin has not set up the vote list yet.
            currentVotes = new Dictionary<int, CommunityEntry>(); votesAvailable = false;
        }
    }

    private static TextBlock Label(string text, double size = 14, Brush? foreground = null, bool bold = false) => new()
    { Text = text, FontSize = size, Foreground = foreground ?? Brushes.WhiteSmoke, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, TextWrapping = TextWrapping.Wrap };

    private StackPanel AddCard(string title, string? subtitle = null)
    {
        var card = new StackPanel(); card.Children.Add(Label(title, 21, null, true));
        if (!string.IsNullOrWhiteSpace(subtitle)) { var detail = Label(subtitle!, 13, Muted); detail.Margin = new Thickness(0, 7, 0, 0); card.Children.Add(detail); }
        NativeContent.Children.Add(new Border { Background = CardBackground, CornerRadius = new CornerRadius(22), Padding = new Thickness(20), Margin = new Thickness(0, 0, 0, 12), Child = card });
        return card;
    }

    // Grey hint text inside an empty input box; it disappears as soon as something is typed.
    private static Grid WithPlaceholder(TextBox box, string hint, Thickness margin)
    {
        var placeholder = new TextBlock { Text = hint, Foreground = Muted, FontSize = 14, Margin = new Thickness(13, 11, 13, 0), IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Top };
        void Update() => placeholder.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        box.TextChanged += (_, _) => Update(); Update();
        var grid = new Grid { Margin = margin }; grid.Children.Add(box); grid.Children.Add(placeholder);
        return grid;
    }

    internal static string FormatSize(long bytes) => bytes >= 1_000_000_000 ? $"{bytes / 1e9:0.0} GB" : $"{Math.Max(1, bytes / 1_000_000)} MB";

    private static Button Action(string caption) => new() { Content = caption, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 8, 0) };

    private void RefreshCatalogFromCache()
    {
        if (activePage is not ("catalog" or "library")) return;
        NativeContent.Children.Clear(); NativePanel.Visibility = Visibility.Visible;
        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 18), HorizontalAlignment = HorizontalAlignment.Left };
        var installedOnly = new CheckBox { Content = L.T("Nur installierte Spiele", "Installed games only"), IsChecked = onlyInstalled, Foreground = Accent, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0) };
        DockPanel.SetDock(installedOnly, Dock.Right); header.Children.Add(installedOnly);
        var search = new TextBox { Text = catalogSearch, ToolTip = L.T("Spiele suchen", "Search games") }; header.Children.Add(WithPlaceholder(search, L.T("Spiele suchen", "Search games"), new Thickness(0))); NativeContent.Children.Add(header);
        var tiles = new WrapPanel { Margin = new Thickness(0, 0, -TileLayout.Gap, 0) }; NativeContent.Children.Add(tiles);
        // Tiles fill the row; the search row ends exactly at the right edge of the rightmost tile.
        void FitTiles()
        {
            // Panel width without border, padding and margin, and always without the scroll bar (62 in total). Measuring the
            // tile area itself could flicker: larger tiles show the scroll bar, which would make them smaller again.
            var (columns, width) = TileLayout.Fit(NativePanel.ActualWidth > 0 ? NativePanel.ActualWidth - 62 : 0);
            var shown = tiles.Children.OfType<Border>().ToArray();
            foreach (var tile in shown)
            {
                tile.Width = width;
                if (tile.Child is StackPanel { Children: { Count: > 0 } parts } && parts[0] is Grid hero) hero.Height = TileLayout.CoverHeight(width);
            }
            int used = shown.Length == 0 ? columns : Math.Min(columns, shown.Length);
            header.Width = used * (width + TileLayout.Gap) - TileLayout.Gap;
        }
        tiles.SizeChanged += (_, _) => FitTiles();
        void Render() { catalogSearch = search.Text; onlyInstalled = installedOnly.IsChecked == true; RenderCatalogTiles(tiles); FitTiles(); }
        search.TextChanged += (_, _) => Render(); installedOnly.Checked += (_, _) => Render(); installedOnly.Unchecked += (_, _) => Render(); Render();
    }

    private void RenderCatalogTiles(Panel tiles)
    {
        int render = ++catalogRender;
        tiles.Children.Clear();
        var linked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var represented = new HashSet<string>();
        foreach (var item in cachedCatalog?.Items ?? Array.Empty<SharePointItem>())
        {
            var list = cachedCatalog!;
            string id = CatalogGameId(list.Api, item.Id);
            var installed = installedGames.FirstOrDefault(game => game.Id == id && File.Exists(game.Executable));
            represented.Add(id);
            string link = SharePointClient.DownloadLink(item, list);
            var package = cachedFiles.FirstOrDefault(file => !SharePointClient.IsCover(file.Name) && SharePointClient.FileLink(list.Api, file) == link);
            if (package != null) linked.Add(package.ServerPath);
            if (!item.Title.Contains(catalogSearch, StringComparison.OrdinalIgnoreCase) || (onlyInstalled && installed == null)) continue;
            string version = SharePointClient.Value(item, list, "Version"), checksum = SharePointClient.Value(item, list, "SHA256");
            string mode = SharePointClient.Metadata(item, list, "DhnInstallMode"), startExe = SharePointClient.Metadata(item, list, "DhnStartExe");
            // The catalog version belongs to the full package; the last patch defines the version players end up with.
            var patches = CatalogPatches(item, list);
            string current = patches.Length == 0 ? version : patches[patches.Length - 1].Version;
            var card = GameTile(tiles, item.Title, installed != null ? L.T("INSTALLIERT", "INSTALLED") : L.T("VERFÜGBAR", "AVAILABLE"), current);
            var image = (CoverView)card.Tag;
            image.Fit = CoverFit.Parse(SharePointClient.Metadata(item, list, "DhnCoverFit"));
            var cover = cachedFiles.FirstOrDefault(file => SharePointClient.IsCover(file.Name) && file.Name == SharePointClient.Metadata(item, list, "DhnCover"));
            if (cover != null) _ = LoadCoverAsync(image, list.Api, cover, render);
            var description = SharePointClient.Value(item, list, "Beschreibung");
            if (description.Length != 0) { var detail = Label(description, 13, Muted); detail.MaxHeight = 38; detail.Margin = new Thickness(0, 2, 0, 0); detail.TextTrimming = TextTrimming.CharacterEllipsis; detail.ToolTip = description; card.Children.Add(detail); }
            AddInstallationSummary(card, id, current);
            // One compact row: play/install on the left, the vote button on the right.
            var actions = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 10, 0, 0) }; card.Children.Add(actions);
            var left = new StackPanel { Orientation = Orientation.Horizontal }; DockPanel.SetDock(left, Dock.Left);
            bool updated = installed != null && installed.Version == version && installed.Checksum.Equals(checksum, StringComparison.OrdinalIgnoreCase);
            var readySetup = downloads.FirstOrDefault(entry => entry.Package.Id == id && entry.Package.Checksum == checksum && entry.State == "Setup bereit" && File.Exists(entry.FilePath));
            var running = downloads.FirstOrDefault(entry => entry.Package.Id == id && !entry.IsComplete && entry.State != "Abgebrochen" &&
                (entry.Package.Mode == "patch" ? IsNextPatch(entry.Package) : entry.IsActive || (!updated && entry.Package.Checksum.Equals(checksum, StringComparison.OrdinalIgnoreCase))));
            var missingPatches = installed == null || installed.Checksum.Equals(checksum, StringComparison.OrdinalIgnoreCase) ? GamePatch.Missing(patches, installed?.Patches) : patches;
            long patchSize = missingPatches.Sum(patch => cachedFiles.FirstOrDefault(file => file.Name == patch.FileName)?.Length ?? 0);
            var gamePackage = package == null ? null : new GamePackage(id, item.Title, version, checksum, startExe, mode, package);
            if (installed != null && (updated || running == null))
            {
                var play = Action(L.T("Spielen", "Play")); play.Margin = new Thickness(0, 0, 8, 0); play.Click += (_, _) => LaunchGame(installed); left.Children.Add(play);
            }
            if (running != null)
            {
                var progress = ProgressButton(running); progress.Click += (_, _) => { if (running.CanResume) BeginPackageInstall(running.Package); else _ = ShowPageAsync("downloads"); };
                left.Children.Add(progress);
            }
            else if (!updated || installed == null)
            {
                string label = readySetup != null ? L.T("Setup starten", "Start setup") : mode == "zip" ? installed != null ? L.T("Aktualisieren", "Update") : L.T("Installieren", "Install") : L.T("Herunterladen", "Download");
                if (readySetup == null && package != null && package.Length > 0) label += "  ·  " + FormatSize(package.Length + (mode == "zip" ? patchSize : 0));
                var split = PackageSplitButton(label, async (_, _) =>
                {
                    if (readySetup != null) await StartSetupAsync(readySetup);
                    else if (gamePackage == null) Status.Text = L.T("Für dieses Spiel wurde noch kein Paket hinterlegt.", "No package has been added for this game yet.");
                    else if (!workspaceAuthenticated) Status.Text = L.T("Melde dich zum Herunterladen an.", "Sign in to download.");
                    else BeginPackageInstall(gamePackage);
                }, gamePackage?.Mode == "zip" && checksum.Length == 64 ? async (_, _) => await InstallExistingZipAsync(gamePackage) : null,
                    (_, _) => LinkGameExe(id, item.Title, version, checksum));
                split.Margin = new Thickness(0);
                left.Children.Add(split);
            }
            else if (missingPatches.Length != 0)
            {
                var patch = Action(L.T("Aktualisieren", "Update") + (patchSize > 0 ? "  ·  " + FormatSize(patchSize) : "")); patch.Margin = new Thickness(0);
                patch.ToolTip = L.T($"Kleiner Patch auf Version {current}. Spielstände und Einstellungen bleiben erhalten.", $"Small patch to version {current}. Saved games and settings are kept.");
                patch.Click += (_, _) => { if (workspaceAuthenticated) StartPatching(installed); else Status.Text = L.T("Melde dich zum Herunterladen an.", "Sign in to download."); };
                left.Children.Add(patch);
            }
            actions.Children.Add(left);
            if (votesAvailable)
            {
                string gameTitle = item.Title;
                var vote = VoteButton(VoteCount(id), IsMyVote(id), async () => await CastVoteAsync(id, gameTitle));
                DockPanel.SetDock(vote, Dock.Right); actions.Children.Add(vote);
            }
            if (installed != null && Cod4Profile.IsCod4(installed.Executable)) card.Children.Add(Cod4Button(installed));
        }
        foreach (var game in installedGames.Where(game => !represented.Contains(game.Id) && File.Exists(game.Executable) && game.Title.Contains(catalogSearch, StringComparison.OrdinalIgnoreCase)))
        {
            var card = GameTile(tiles, game.Title, L.T("INSTALLIERT", "INSTALLED"), game.Version); var play = Action(L.T("Spielen", "Play")); play.Click += (_, _) => LaunchGame(game); card.Children.Add(play);
            if (Cod4Profile.IsCod4(game.Executable)) card.Children.Add(Cod4Button(game));
        }
        if (!onlyInstalled && workspaceAuthenticated)
        {
            foreach (var file in cachedFiles.Where(file => !SharePointClient.IsCover(file.Name) && !file.Name.StartsWith(".dhn-upload-") && !IsLauncherUpdateFile(file.Name) && !GamePatch.IsPatchFile(file.Name) && !linked.Contains(file.ServerPath) &&
                file.Name.Contains(catalogSearch, StringComparison.OrdinalIgnoreCase)))
            {
                var card = GameTile(tiles, file.Name, L.T("DATEI", "FILE"), "");
                var action = Action(L.T("HERUNTERLADEN", "DOWNLOAD")); action.Click += (_, _) => BeginPackageInstall(new GamePackage(CatalogGameId(file.ServerPath, 0), file.Name, "", "", "", "", file)); card.Children.Add(action);
            }
        }
        if (tiles.Children.Count == 0) tiles.Children.Add(Label(L.T("Keine Spiele gefunden.", "No games found."), 17, Muted));
    }

    private FrameworkElement PackageSplitButton(string label, RoutedEventHandler primaryClick, RoutedEventHandler? zipClick, RoutedEventHandler linkClick)
    {
        var group = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 8, 0) };
        var primary = Action(label); primary.Margin = new Thickness(0); primary.Click += primaryClick; group.Children.Add(primary);
        var menu = new ContextMenu();
        if (zipClick != null) { var item = new MenuItem { Header = L.T("Vorhandenes ZIP installieren …", "Install existing ZIP …") }; item.Click += zipClick; menu.Items.Add(item); }
        var link = new MenuItem { Header = L.T("Installierte EXE verknüpfen …", "Link installed EXE …") }; link.Click += linkClick; menu.Items.Add(link);
        var arrow = Action("▾"); arrow.Margin = new Thickness(2, 0, 0, 0); arrow.Padding = new Thickness(10, 10, 10, 10); arrow.ToolTip = L.T("Weitere Installationsoptionen", "More install options"); arrow.ContextMenu = menu;
        arrow.Click += (_, _) => { menu.PlacementTarget = arrow; menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom; menu.IsOpen = true; }; group.Children.Add(arrow);
        return group;
    }

    private static Brush GradientBrush() => new LinearGradientBrush(Color.FromRgb(0x69, 0x45, 0xD4), Color.FromRgb(0x24, 0x7C, 0xA5), 0);

    // "Next · 3": filled with the gradient when it is your own vote, otherwise only outlined.
    private FrameworkElement VoteButton(int votes, bool mine, Func<Task> click)
    {
        var button = Action(votes > 0 ? $"Next  ·  {votes}" : "Next");
        button.Margin = new Thickness(0); button.Padding = new Thickness(14, 10, 14, 10); button.VerticalAlignment = VerticalAlignment.Center;
        button.ToolTip = (mine ? L.T("Deine Stimme. Nochmal klicken zieht sie zurück.", "Your vote. Click again to withdraw it.")
            : L.T("Für dieses Spiel als Nächstes stimmen.", "Vote for this game to be played next."))
            + "\n" + L.T($"{votes} {(votes == 1 ? "Stimme" : "Stimmen")}", $"{votes} {(votes == 1 ? "vote" : "votes")}");
        button.Click += async (_, _) => await click();
        if (mine) { button.Background = GradientBrush(); return button; }
        button.Background = new SolidColorBrush(Color.FromRgb(0x16, 0x17, 0x2C)); button.Foreground = Accent; button.Padding = new Thickness(12.5, 8.5, 12.5, 8.5);
        return new Border { CornerRadius = new CornerRadius(15), BorderThickness = new Thickness(1.5), BorderBrush = GradientBrush(), VerticalAlignment = VerticalAlignment.Center, Child = button };
    }

    // While a game downloads, its install button fills up like a progress bar.
    private Button ProgressButton(DownloadEntry entry)
    {
        var button = Action(""); button.Margin = new Thickness(0); button.MinWidth = 170;
        var start = Color.FromRgb(0x69, 0x45, 0xD4); var end = Color.FromRgb(0x24, 0x7C, 0xA5); var track = Color.FromRgb(0x29, 0x26, 0x41);
        void Paint()
        {
            double p = entry.State == "Entpacke …" || entry.State == "Prüfe Datei …" ? 1 : entry.Progress / 100;
            var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
            brush.GradientStops.Add(new GradientStop(start, 0)); brush.GradientStops.Add(new GradientStop(end, Math.Max(p, 0.001)));
            brush.GradientStops.Add(new GradientStop(track, Math.Max(p, 0.001))); brush.GradientStops.Add(new GradientStop(track, 1));
            button.Background = brush;
            string text = entry.State == "Lädt …" ? L.T("Lädt", "Downloading") : L.State(entry.State).TrimEnd(' ', '…');
            button.Content = entry.State is "Entpacke …" or "Prüfe Datei …" or "Wartet auf Entpacken …" ? L.State(entry.State) : $"{text}  ·  {entry.Progress:F0} %";
            button.ToolTip = entry.CanResume ? L.T("Klicken zum Fortsetzen", "Click to resume") : L.T("Klicken für die Downloads", "Click to open downloads");
        }
        PropertyChangedEventHandler changed = (_, args) => { if (args.PropertyName == nameof(DownloadEntry.State)) { if (button.Dispatcher.CheckAccess()) Paint(); else button.Dispatcher.BeginInvoke((Action)Paint); } };
        entry.PropertyChanged += changed; button.Unloaded += (_, _) => entry.PropertyChanged -= changed;
        Paint();
        return button;
    }

    private StackPanel GameTile(Panel target, string title, string badge, string version)
    {
        var card = new StackPanel();
        var hero = new Grid { Height = 175, Background = new LinearGradientBrush(Color.FromRgb(22, 20, 54), Color.FromRgb(8, 54, 75), 25), ClipToBounds = true };
        hero.SizeChanged += (_, _) => hero.Clip = new RectangleGeometry(new Rect(0, 0, hero.ActualWidth, hero.ActualHeight), 16, 16);
        hero.Children.Add(new Image { Source = TileLogo.Value, Width = 150, Height = 140, Opacity = 0.30 });
        var image = new CoverView(); hero.Children.Add(image);
        var mark = new Border { Background = new SolidColorBrush(Color.FromArgb(230, 15, 24, 35)), CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 6, 10, 6), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8), Child = Label(badge, 11, Accent, true) };
        hero.Children.Add(mark); card.Children.Add(hero); card.Tag = image;
        var heading = Label(title, 20, null, true); heading.Margin = new Thickness(0, 10, 0, 2);
        if (!string.IsNullOrWhiteSpace(version)) heading.Inlines.Add(new System.Windows.Documents.Run($" ({version})") { FontSize = 12, Foreground = Muted, FontWeight = FontWeights.Normal });
        card.Children.Add(heading);
        target.Children.Add(new Border { Width = TileLayout.MinWidth, Margin = new Thickness(0, 0, TileLayout.Gap, 14), Padding = new Thickness(12), CornerRadius = new CornerRadius(24), Background = new LinearGradientBrush(Color.FromRgb(26, 26, 48), Color.FromRgb(16, 22, 37), 95), BorderBrush = new LinearGradientBrush(Color.FromRgb(96, 62, 156), Color.FromRgb(36, 80, 107), 45), BorderThickness = new Thickness(1), Child = card });
        return card;
    }

    private async Task LoadCoverAsync(CoverView image, string url, SharePointFile cover, int render)
    {
        try
        {
            string key = Compat.ToHex(Compat.Sha256(Encoding.UTF8.GetBytes(cover.ServerPath + cover.Length)));
            string path = Path.Combine(settingsDirectory, "covers", key + ".img");
            byte[] bytes;
            if (File.Exists(path) && new FileInfo(path).Length <= 1048576) bytes = await Compat.ReadAllBytesAsync(path);
            else if (workspaceAuthenticated && workspaceClient != null) { bytes = await workspaceClient.ReadCoverAsync(url, cover); Directory.CreateDirectory(Path.GetDirectoryName(path)!); await Compat.WriteAllBytesAsync(path, bytes); }
            else return;
            if (render != catalogRender) return;
            using var stream = new MemoryStream(bytes); var bitmap = new BitmapImage(); bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 960; bitmap.StreamSource = stream; bitmap.EndInit(); bitmap.Freeze(); image.Source = bitmap;
        }
        catch { }
    }

    private void LinkGameExe(string id, string title, string version, string checksum)
    {
        var dialog = new OpenFileDialog { Filter = L.T("Spiel-EXE (*.exe)|*.exe", "Game EXE (*.exe)|*.exe"), Title = L.T("Installierte Spiel-EXE auswählen", "Choose installed game EXE") };
        if (dialog.ShowDialog(this) != true) return;
        var previous = installedGames.FirstOrDefault(game => game.Id == id); if (previous != null) installedGames.Remove(previous);
        var next = new InstalledGame(id, title, dialog.FileName, version, checksum); installedGames.Add(next);
        try { SaveInstalledGames(); ReportInstallation(id, title, version, L.T("Eigene Installation", "Own installation")); RefreshCatalogFromCache(); }
        catch (Exception ex) { installedGames.Remove(next); if (previous != null) installedGames.Add(previous); Status.Text = ex.Message; }
    }

    private async Task StartSetupAsync(DownloadEntry entry)
    {
        try
        {
            using var stream = File.OpenRead(entry.FilePath);
            if (!(await HashFileAsync(stream, CancellationToken.None)).Equals(entry.Package.Checksum, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(L.T("Die Setup-Datei wurde verändert.", "The setup file has been changed."));
            if (MessageBox.Show(L.T($"Das geprüfte Setup für {entry.Name} starten?", $"Start the verified setup for {entry.Name}?"), "DHN Loadout", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(entry.FilePath) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(entry.FilePath)! });
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private int VoteCount(string gameId) => currentVotes.Values.Count(entry => entry.GameId == gameId);
    private bool IsMyVote(string gameId) => myAccountId is int me && currentVotes.TryGetValue(me, out var entry) && entry.GameId == gameId;

    private async Task CastVoteAsync(string gameId, string title)
    {
        if (votePending) return;
        if (!workspaceAuthenticated || workspaceClient == null) { Status.Text = L.T("Melde dich zum Abstimmen an.", "Sign in to vote."); return; }
        votePending = true;
        try
        {
            // Clicking the chosen game again withdraws the vote; any other game replaces it.
            bool withdraw = IsMyVote(gameId);
            await workspaceClient.AddEntryAsync(CommunityUrl(CommunityKind.Votes), CommunityKind.Votes, withdraw ? L.T("Stimme zurückgezogen", "Vote withdrawn") : title,
                new Dictionary<string, string> { ["DhnGameId"] = withdraw ? "" : gameId });
            await LoadVotesAsync(workspaceClient, nativeVersion);
            if (activePage == "catalog") RefreshCatalogFromCache(); else if (activePage == "votes") ShowVotes();
        }
        catch (UnauthorizedAccessException) { Status.Text = L.T("Dir fehlt noch das Abstimmungsrecht. Der Admin muss den Zugriff synchronisieren.", "You cannot vote yet. The admin needs to sync access."); }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally { votePending = false; }
    }

    private void ShowVotes()
    {
        NativeContent.Children.Clear();
        if (!votesAvailable) { AddCard(L.T("Abstimmung noch nicht eingerichtet", "Voting not set up yet"), L.T("Der Admin richtet sie einmalig im Admin-Bereich unter Spielvorschläge → Zugriff synchronisieren ein.", "The admin sets it up once under Admin → Game suggestions → Sync access.")); return; }
        var games = (cachedCatalog?.Items ?? Array.Empty<SharePointItem>()).Select(item => (Id: CatalogGameId(cachedCatalog!.Api, item.Id), item.Title))
            .Select(game => (game.Id, game.Title, Votes: VoteCount(game.Id))).OrderByDescending(game => game.Votes).ThenBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
        if (games.Length == 0) { AddCard(L.T("Noch keine Spiele im Katalog", "No games in the catalog yet")); return; }
        int voters = currentVotes.Count;
        for (int i = 0; i < games.Length; i++)
        {
            var game = games[i];
            var card = AddCard($"#{i + 1}  {game.Title}", L.T($"{game.Votes} {(game.Votes == 1 ? "Stimme" : "Stimmen")}", $"{game.Votes} {(game.Votes == 1 ? "vote" : "votes")}") + (voters > 0 ? L.T($" von {voters}", $" of {voters}") : ""));
            card.Children.Add(new ProgressBar { Height = 8, Minimum = 0, Maximum = Math.Max(1, voters), Value = game.Votes, Foreground = Accent, Margin = new Thickness(0, 12, 0, 0) });
            var vote = Action(IsMyVote(game.Id) ? L.T("✓ Gewählt", "✓ Voted") : L.T("Als nächstes", "Up next")); string id = game.Id, title = game.Title;
            vote.Click += async (_, _) => await CastVoteAsync(id, title); card.Children.Add(vote);
        }
    }

    private void ShowCommunity(SharePointList list, bool suggestions)
    {
        NativeContent.Children.Clear();
        if (suggestions)
        {
            var card = AddCard(L.T("Spiel vorschlagen", "Suggest a game")); var title = new TextBox(); card.Children.Add(WithPlaceholder(title, L.T("Name", "Name"), new Thickness(0, 8, 0, 0)));
            var description = new TextBox { AcceptsReturn = true, MinHeight = 64, TextWrapping = TextWrapping.Wrap }; card.Children.Add(WithPlaceholder(description, L.T("Infos", "Details"), new Thickness(0, 8, 0, 0)));
            var add = Action(L.T("VORSCHLAG SENDEN", "SEND SUGGESTION")); card.Children.Add(add);
            add.Click += async (_, _) => { try { await workspaceClient!.AddSuggestionAsync(list, title.Text.Trim(), description.Text.Trim()); await ShowPageAsync("suggestions"); } catch (Exception ex) { Status.Text = ex.Message; } };
        }
        if (list.Items.Count == 0) AddCard(L.T("Noch keine Einträge", "No entries yet"));
        foreach (var entry in list.Items) AddCard(entry.Title, SharePointClient.Value(entry, list, "Beschreibung"));
    }
}
