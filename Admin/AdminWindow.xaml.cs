using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DHN.Launcher;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace DHN.Admin;

public partial class AdminWindow : Window
{
    private readonly string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DHN Loadout");
    private WorkspaceConfiguration config = new();
    private TrustedNavigation trusted = new(new WorkspaceConfiguration());
    private SharePointClient? client;
    private AdminIdentity? identity;
    private Task? initializing;
    private bool connecting;
    private bool busy;
    private int pageVersion;
    private CancellationTokenSource? uploadCancellation;
    private ulong loginNavigationId;
    private string page = "dashboard";
    private readonly Dictionary<string, string> uploadedHashes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Brush CardColor = new SolidColorBrush(Color.FromRgb(54, 32, 45));
    private static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(154, 173, 193));
    private static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(255, 181, 111));

    public AdminWindow()
    {
        InitializeComponent();
        VersionLabel.Text = "Admin · v" + AppVersion.Text;
        UpdateSessionView(false);
        InitializeRegistration();
        Loaded += async (_, _) =>
        {
            try
            {
                foreach (string path in new[] { Path.Combine(root, "admin-workspace.json"), Path.Combine(AppContext.BaseDirectory, "dhn-workspace.json"), Path.Combine(root, "workspace.json") })
                {
                    if (!File.Exists(path)) continue;
                    UseConfig(WorkspaceConfiguration.Load(path).WithEmbeddedDefaults());
                    break;
                }
                if (!config.IsConfigured && WorkspaceConfiguration.Embedded() is { } embedded) UseConfig(embedded);
            }
            catch (Exception ex) { Status.Text = ex.Message; }
            if (config.IsConfigured) await ConnectAsync(); else ShowSettings();
        };
        Closing += (_, args) => { if (busy) { args.Cancel = true; Status.Text = L.T("Warte, bis der laufende Vorgang beendet wurde.", "Wait until the current operation has finished."); } };
    }

    private void UseConfig(WorkspaceConfiguration value)
    {
        if (string.IsNullOrWhiteSpace(value.CatalogUrl)) throw new InvalidDataException(L.T("Für die Admin-Verwaltung ist der Spielekatalog erforderlich.", "The admin area needs the game catalog."));
        string host = new Uri(value.VotesUrl).IdnHost;
        if (value.ResourceUrls.Any(url => new Uri(url).IdnHost != host)) throw new InvalidDataException(L.T("Alle DHN-Links müssen zum selben SharePoint-Workspace gehören.", "All DHN links must belong to the same SharePoint workspace."));
        SharePointClient.ValidateAdminScope(value);
        config = value;
        if (registrationOptions.Workspace != value.VotesUrl) registrationOptions = registrationOptions with { Open = false, Automatic = false, Workspace = value.VotesUrl };
        trusted = new TrustedNavigation(value);
        identity = null;
    }

    private async Task InitializeAsync()
    {
        Directory.CreateDirectory(root);
        var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(root, "AdminMicrosoft365Profile"));
        await Browser.EnsureCoreWebView2Async(env);
        var core = Browser.CoreWebView2;
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.IsWebMessageEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.NavigationStarting += (_, args) =>
        {
            if (!trusted.AllowsNavigation(args.Uri)) { args.Cancel = true; return; }
            if (!connecting) return;
            loginNavigationId = args.NavigationId;
            bool auth = TrustedNavigation.TryHttps(args.Uri, out var url) && (url.IdnHost.EndsWith(".microsoftonline.com", StringComparison.OrdinalIgnoreCase) || url.IdnHost == "login.live.com");
            AuthPanel.Visibility = Browser.Visibility = auth ? Visibility.Visible : Visibility.Collapsed;
            ContentPanel.Visibility = auth ? Visibility.Collapsed : Visibility.Visible;
        };
        core.NavigationCompleted += async (_, args) =>
        {
            if (!connecting || args.NavigationId != loginNavigationId || args.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled ||
                !TrustedNavigation.TryHttps(core.Source, out var url) || url.IdnHost != new Uri(config.VotesUrl).IdnHost) return;
            connecting = false;
            Browser.Visibility = AuthPanel.Visibility = Visibility.Collapsed;
            ContentPanel.Visibility = Visibility.Visible;
            try
            {
                if (!args.IsSuccess) throw new IOException(L.T("Die Anmeldung beim Workspace wurde unterbrochen.", "Signing in to the workspace was interrupted."));
                client = new SharePointClient(core);
                identity = await client.ReadAdminIdentityAsync(config.VotesUrl);
                Account.Text = identity.Name + " · ADMIN";
                ConnectionDot.Fill = Accent;
                LoginButton.IsEnabled = false;
                UpdateSessionView(true);
                await RenderPageAsync("dashboard");
            }
            catch (Exception ex)
            {
                identity = null;
                LoginButton.IsEnabled = true;
                UpdateSessionView(false);
                ShowMessage(L.T("Verwaltung gesperrt", "Admin area locked"), ex.Message);
                Status.Text = ex.Message;
            }
        };
        core.FrameNavigationStarting += (_, args) => { if (!trusted.AllowsNavigation(args.Uri)) args.Cancel = true; };
        core.NewWindowRequested += (_, args) => { args.Handled = true; if (connecting && trusted.AllowsNavigation(args.Uri)) core.Navigate(args.Uri); };
        core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
        core.DownloadStarting += (_, args) => { args.Cancel = true; args.Handled = true; };
    }

    private async Task ConnectAsync()
    {
        if (busy || connecting) return;
        if (!config.IsConfigured) { ShowSettings(); return; }
        identity = null;
        connecting = true;
        UpdateSessionView(false);
        LoginButton.IsEnabled = false;
        ShowMessage("DHN Workspace", L.T("Verbindung zum Eigentümerkonto wird aufgebaut …", "Connecting to the owner account …"));
        try
        {
            initializing ??= InitializeAsync();
            await initializing;
            Browser.CoreWebView2.Navigate(config.VotesUrl);
        }
        catch (Exception ex) { connecting = false; LoginButton.IsEnabled = true; Status.Text = ex.Message; }
    }

    private async void Login_Click(object sender, RoutedEventArgs e) => await ConnectAsync();
    private async void Logout_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        connecting = false;
        identity = null;
        Account.Text = L.T("NICHT ANGEMELDET", "NOT SIGNED IN");
        ConnectionDot.Fill = Brushes.SlateGray;
        UpdateSessionView(false);
        LoginButton.IsEnabled = true;
        if (Browser.CoreWebView2 != null)
        {
            Browser.CoreWebView2.Navigate("about:blank");
            await Browser.CoreWebView2.Profile.ClearBrowsingDataAsync();
        }
        ShowMessage("DHN Workspace", L.T("Melde dich zur Verwaltung an.", "Sign in to manage the workspace."));
    }

    private void UpdateSessionView(bool online)
    {
        AdminSidebar.Visibility = AdminHeading.Visibility = AdminRefresh.Visibility = AdminLogout.Visibility = online ? Visibility.Visible : Visibility.Collapsed;
        AdminSidebarColumn.Width = online ? new GridLength(207) : new GridLength(0);
        LoginButton.Visibility = online ? Visibility.Collapsed : Visibility.Visible;
    }
    private async void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string target }) await RenderPageAsync(target);
    }
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RenderPageAsync(page);

    private async Task RunAsync(Func<Task> work)
    {
        if (busy) { Status.Text = L.T("Ein Verwaltungsvorgang läuft bereits. Du kannst währenddessen andere Bereiche ansehen.", "An admin operation is already running. You can look at other sections meanwhile."); return; }
        busy = true;
        try { await work(); }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally { busy = false; }
    }

    private async Task RenderPageAsync(string target)
    {
        if (connecting) { Status.Text = L.T("Microsoft-Anmeldung läuft …", "Microsoft sign-in in progress …"); return; }
        bool changed = page != target;
        page = target;
        if (target == "settings") { pageVersion++; ShowSettings(); return; }
        if (identity == null || client == null) { ShowMessage(L.T("Admin-Zugang erforderlich", "Admin access required"), L.T("Melde dich mit dem Eigentümerkonto an.", "Sign in with the owner account.")); return; }
        if (changed) ShowMessage(target switch { "games" => L.T("Spiele", "Games"), "files" => L.T("Dateien / Uploads", "Files / Uploads"), "users" => L.T("Benutzer", "Users"), "votes" => L.T("Als nächstes", "Up next"), "suggestions" => L.T("Spielvorschläge", "Game suggestions"), "info" => L.T("LAN-Infos", "LAN info"), _ => L.T("Übersicht", "Overview") }, L.T("DHN-Daten werden synchronisiert …", "Syncing DHN data …"));
        try { await LoadPageAsync(target); }
        catch (Exception ex) { if (page == target) Status.Text = ex.Message; }
    }

    private async Task LoadPageAsync(string target)
    {
        if (target != page) return;
        if (client == null || identity == null) throw new UnauthorizedAccessException(L.T("Admin-Anmeldung erforderlich.", "Admin sign-in required."));
        var source = client;
        var workspace = config;
        int version = ++pageVersion;
        bool Current() => version == pageVersion && target == page && ReferenceEquals(client, source) && identity != null;
        ContentPanel.Visibility = Visibility.Visible;
        AuthPanel.Visibility = Visibility.Collapsed;
        Status.Text = L.T("Synchronisiere den DHN-Workspace …", "Syncing the DHN workspace …");
        switch (target)
        {
            case "games":
                var catalog = await source.ReadListAsync(workspace.CatalogUrl);
                if (!Current()) return;
                var packages = await source.ReadFilesAsync(workspace.LibraryUrl, workspace.VotesUrl);
                if (Current()) ShowGames(catalog, packages.Where(file => !MainWindow.IsLauncherUpdateFile(file.Name)).ToArray()); break;
            case "files":
                var documents = await source.ReadFilesAsync(workspace.LibraryUrl, workspace.VotesUrl);
                if (Current()) ShowFiles(documents); break;
            case "users":
                var roster = await source.ReadListAsync(workspace.VotesUrl);
                if (!Current()) return;
                var participants = await source.ReadParticipantsAsync(roster);
                if (!Current()) return;
                // Keep the crew names in step with the participant slots, so renames reach every launcher.
                var names = await source.ReadNamesAsync(workspace);
                try
                {
                    foreach (var slot in participants)
                        foreach (var voter in slot.Voters) await source.SetNameAsync(workspace, voter.Id, slot.Item.Title, names);
                    // Names of people without a slot (removed or test accounts) disappear from the crew list.
                    // Only with a complete picture: the owner (no slot of their own) always stays, and with no assigned
                    // guest at all nothing is removed, in case the slots could not be read properly.
                    var members = new HashSet<int>(participants.SelectMany(slot => slot.Voters).Select(voter => voter.Id));
                    if (identity != null && members.Count != 0)
                    {
                        members.Add(identity.Id);
                        foreach (int gone in names.Keys.Where(id => !members.Contains(id)).ToArray())
                            await source.SetNameAsync(workspace, gone, SharePointClient.RemovedName, names);
                    }
                    names = await source.ReadNamesAsync(workspace);
                }
                catch (Exception ex) { Status.Text = ex.Message; }
                if (Current()) ShowUsers(roster, participants, names); break;
            case "votes":
                var voteCatalog = await source.ReadListAsync(workspace.CatalogUrl);
                if (!Current()) return;
                string votesUrl = SharePointClient.CommunityListUrl(workspace, CommunityKind.Votes);
                var ballots = await source.CommunityListExistsAsync(votesUrl) ? await source.ReadEntriesAsync(votesUrl, CommunityKind.Votes, 500) : null;
                var voterNames = await source.ReadNamesAsync(workspace);
                if (Current()) ShowVotes(voteCatalog, ballots, voterNames); break;
            case "suggestions": case "info":
                string communityUrl = SharePointClient.CommunityListUrl(workspace, target == "suggestions" ? CommunityKind.Suggestions : CommunityKind.Info);
                bool exists = await source.CommunityListExistsAsync(communityUrl);
                if (!Current()) return;
                var content = exists ? await source.ReadListAsync(communityUrl) : null;
                if (!Current()) return;
                IReadOnlyList<CommunityEntry>? requests = null; IReadOnlyList<WorkspaceGuest> guests = Array.Empty<WorkspaceGuest>();
                if (target == "suggestions" && content != null)
                {
                    string requestsUrl = SharePointClient.CommunityListUrl(workspace, CommunityKind.Requests);
                    if (await source.CommunityListExistsAsync(requestsUrl)) requests = await source.ReadEntriesAsync(requestsUrl, CommunityKind.Requests, 200);
                    var crew = await source.ReadParticipantsAsync(await source.ReadListAsync(workspace.VotesUrl));
                    guests = crew.SelectMany(row => row.Voters.Select(voter => voter with { Name = row.Item.Title })).Where(guest => guest.Id != identity!.Id).GroupBy(guest => guest.Id).Select(group => group.First()).OrderBy(guest => guest.Name).ToArray();
                }
                if (Current()) ShowCommunityEditor(content, target == "suggestions", requests, guests); break;
            default:
                var games = await source.ReadListAsync(workspace.CatalogUrl);
                if (!Current()) return;
                var files = await source.ReadFilesAsync(workspace.LibraryUrl, workspace.VotesUrl);
                if (!Current()) return;
                var votes = await source.ReadListAsync(workspace.VotesUrl);
                if (Current()) ShowDashboard(games.Items.Count, files.Count, votes.Items.Count); break;
        }
        if (Current()) Status.Text = L.T("DHN-Workspace synchronisiert.", "DHN workspace synced.");
    }

    private void SetPage(string title, string subtitle)
    {
        PageTitle.Text = title;
        PageSubtitle.Text = subtitle;
        foreach (var button in Navigation.Children.OfType<Button>())
        {
            if (button.Tag as string == page) button.Background = new LinearGradientBrush(Color.FromRgb(143, 67, 63), Color.FromRgb(96, 42, 84), 10);
            else button.ClearValue(Control.BackgroundProperty);
        }
        PageContent.Children.Clear();
        ContentPanel.Visibility = Visibility.Visible;
        AuthPanel.Visibility = Visibility.Collapsed;
    }

    private void ChromeDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this); else SystemCommands.MaximizeWindow(this); return; }
        if (e.LeftButton == MouseButtonState.Pressed) { if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this); DragMove(); }
    }
    private void ChromeClose_Click(object sender, RoutedEventArgs e) => Close();
    private static TextBlock Label(string value, double size = 14, Brush? brush = null, bool bold = false) => new()
    { Text = value, FontSize = size, Foreground = brush ?? Brushes.WhiteSmoke, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
    private StackPanel Card(string title, string? subtitle = null)
    {
        var card = new StackPanel(); card.Children.Add(Label(title, 21, null, true));
        if (!string.IsNullOrWhiteSpace(subtitle)) card.Children.Add(Label(subtitle!, 13, Muted));
        PageContent.Children.Add(new Border { Background = CardColor, Padding = new Thickness(20), CornerRadius = new CornerRadius(22), Margin = new Thickness(0, 0, 0, 12), Child = card });
        return card;
    }
    private static TextBox Field(Panel card, string title, string value = "", bool multiline = false)
    {
        card.Children.Add(Label(title, 13, Muted));
        var box = new TextBox { Text = value, AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap, MinHeight = multiline ? 60 : 30 };
        card.Children.Add(box); return box;
    }
    private Button Button(Panel parent, string title, RoutedEventHandler click, bool secondary = false)
    {
        var button = new Button { Content = title, HorizontalAlignment = HorizontalAlignment.Left };
        if (secondary) button.Style = (Style)FindResource("Secondary");
        button.Click += click; parent.Children.Add(button); return button;
    }
    private static ComboBox Select(Panel parent, string title, System.Collections.IEnumerable items, string displayMember)
    {
        parent.Children.Add(Label(title, 13, Muted));
        var combo = new ComboBox { ItemsSource = items, DisplayMemberPath = displayMember, SelectedIndex = -1 };
        parent.Children.Add(combo); return combo;
    }
    private static bool Confirm(string message) => MessageBox.Show(message, "DHN Loadout Admin", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
    private void ShowMessage(string title, string text) { SetPage(title, L.T("Verwaltung", "Admin")); Card(title, text); }

    private void ShowDashboard(int games, int files, int users)
    {
        SetPage(L.T("Übersicht", "Overview"), L.T("Verwaltung deiner LAN-Crew.", "Manage your LAN crew."));
        AddAutoApprovalReminder();
        var card = Card("DHN Workspace", identity?.Email);
        var counts = new UniformGrid { Columns = 3, Margin = new Thickness(0, 12, 0, 0) };
        foreach (var (value, label) in new[] { (games, L.T("Spiele", "Games")), (files, L.T("Dateien", "Files")), (users, L.T("Teilnehmerplätze", "Participant slots")) })
        {
            var group = new StackPanel(); group.Children.Add(Label(value.ToString(), 38, Accent, true)); group.Children.Add(Label(label, 14, Muted)); counts.Children.Add(group);
        }
        card.Children.Add(counts);
        var actions = Card(L.T("Verwalten", "Manage")); var panel = new WrapPanel(); actions.Children.Add(panel);
        foreach (var (title, target) in new[] { (L.T("SPIELE", "GAMES"), "games"), ("UPLOADS", "files"), (L.T("BENUTZER", "USERS"), "users"), (L.T("ALS NÄCHSTES", "UP NEXT"), "votes") })
            Button(panel, title, async (_, _) => await RenderPageAsync(target));
    }

    private sealed record CoverChoice(SharePointFile File, string Label)
    {
        public static CoverChoice From(SharePointFile file)
        {
            var match = System.Text.RegularExpressions.Regex.Match(file.Name, "^dhn-cover-[a-f0-9]{32}-(.+)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return new CoverChoice(file, match.Success ? match.Groups[1].Value : L.T("Bild · ", "Image · ") + Path.GetFileNameWithoutExtension(file.Name)[..Math.Min(26, Path.GetFileNameWithoutExtension(file.Name).Length)]);
        }
    }

    private void ShowGames(SharePointList list, IReadOnlyList<SharePointFile> files)
    {
        SetPage(L.T("Spiele", "Games"), "");
        var card = Card(L.T("Spieledaten", "Game details"));
        var selected = Select(card, L.T("Vorhandenes Spiel auswählen", "Choose an existing game"), list.Items, "Title");
        var title = Field(card, L.T("Titel", "Title"));
        var version = Field(card, "Version", "1.0");
        var description = Field(card, L.T("Beschreibung", "Description"), multiline: true);
        var file = Select(card, L.T("Paketdatei aus dem Spieleordner", "Package file from the games folder"), files.Where(file => !file.Name.StartsWith(".dhn-upload-") && !SharePointClient.IsCover(file.Name) && !GamePatch.IsPatchFile(file.Name)).ToArray(), "Name");
        var checksum = Field(card, "SHA-256");
        var hashButton = Button(card, L.T("PRÜFSUMME AUS LOKALER DATEI BERECHNEN", "CALCULATE CHECKSUM FROM LOCAL FILE"), async (_, _) =>
        {
            if (file.SelectedItem is not SharePointFile package) { Status.Text = L.T("Zuerst die Paketdatei auswählen.", "Choose the package file first."); return; }
            var dialog = new OpenFileDialog { Title = L.T("Lokale Kopie der Paketdatei wählen", "Choose a local copy of the package file"), FileName = package.Name, CheckFileExists = true };
            if (dialog.ShowDialog(this) != true) return;
            await RunAsync(async () =>
            {
                if (!Path.GetFileName(dialog.FileName).Equals(package.Name, StringComparison.OrdinalIgnoreCase) || new FileInfo(dialog.FileName).Length != package.Length)
                    throw new InvalidDataException(L.T("Dateiname oder Größe der lokalen Kopie stimmt nicht mit dem OneDrive-Paket überein.", "File name or size of the local copy does not match the OneDrive package."));
                using var stream = File.OpenRead(dialog.FileName);
                checksum.Text = Compat.ToHex(await Compat.Sha256Async(stream));
                uploadedHashes[package.ServerPath] = checksum.Text;
            });
        }, true);
        var size = Field(card, L.T("Größe (GB)", "Size (GB)"), "0");
        var mode = Select(card, L.T("Installationsart", "Install type"), new[] { L.T("Manuell", "Manual"), L.T("ZIP automatisch entpacken", "Unpack ZIP automatically"), "EXE-Setup" }, "");
        mode.SelectedIndex = 0;
        var startExe = Field(card, L.T("Start-EXE im ZIP (z. B. bin\\game.exe)", "Start EXE inside the ZIP (e.g. bin\\game.exe)"));
        var exeChoices = new ComboBox { Visibility = Visibility.Collapsed };
        card.Children.Add(exeChoices);
        exeChoices.SelectionChanged += (_, _) => { if (exeChoices.SelectedItem is string relative) startExe.Text = relative; };
        var needsKey = new CheckBox { Content = L.T("Spiel braucht einen CD-Key in der Registry", "Game needs a CD key in the registry"), Foreground = Accent, Margin = new Thickness(0, 4, 0, 12) };
        card.Children.Add(needsKey);
        var keyFields = new StackPanel { Visibility = Visibility.Collapsed }; card.Children.Add(keyFields);
        needsKey.Checked += (_, _) => keyFields.Visibility = Visibility.Visible;
        needsKey.Unchecked += (_, _) => keyFields.Visibility = Visibility.Collapsed;
        var keyPath = Field(keyFields, L.T(@"Registry-Pfad (z. B. HKEY_LOCAL_MACHINE\SOFTWARE\Hersteller\Spiel, aus der Adresszeile von regedit)", @"Registry path (e.g. HKEY_LOCAL_MACHINE\SOFTWARE\Publisher\Game, from the address line of regedit)"));
        var keyName = Field(keyFields, L.T("Name des Werts (z. B. CDKey, leer = Standardwert)", "Value name (e.g. CDKey, empty = default value)"));
        var cdKey = Field(keyFields, L.T("CD-Key (für alle mit Katalogzugang lesbar)", "CD key (readable by everyone with catalog access)"));
        var zipButton = Button(card, L.T("LOKALES ZIP AUSWÄHLEN UND PRÜFEN", "CHOOSE AND CHECK LOCAL ZIP"), async (_, _) =>
        {
            if (file.SelectedItem is not SharePointFile package || !package.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) { Status.Text = L.T("Wähle zuerst das ZIP-Paket aus.", "Choose the ZIP package first."); return; }
            var dialog = new OpenFileDialog { Filter = L.T("ZIP-Paket (*.zip)|*.zip", "ZIP package (*.zip)|*.zip"), FileName = package.Name, CheckFileExists = true };
            if (dialog.ShowDialog(this) != true) return;
            await RunAsync(async () =>
            {
                if (!Path.GetFileName(dialog.FileName).Equals(package.Name, StringComparison.OrdinalIgnoreCase) || new FileInfo(dialog.FileName).Length != package.Length)
                    throw new InvalidDataException(L.T("Die lokale ZIP-Datei stimmt in Name oder Größe nicht mit dem Paket überein.", "Name or size of the local ZIP does not match the package."));
                Status.Text = L.T("ZIP-Paket und SHA-256 werden geprüft …", "Checking ZIP package and SHA-256 …");
                var (paths, hash) = await Task.Run(() =>
                {
                    using var stream = File.OpenRead(dialog.FileName);
                    string[] executables;
                    using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true))
                        executables = zip.Entries.Where(entry => entry.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                            .Select(entry => entry.FullName.Replace('\\', '/')).Where(path => !Path.IsPathRooted(path) && !path.Contains(':') && !path.Split('/').Any(part => part is ".." or "." or ""))
                            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
                    stream.Position = 0;
                    return (executables, Compat.ToHex(Compat.Sha256(stream)));
                });
                uploadedHashes[package.ServerPath] = hash;
                if (!ReferenceEquals(file.SelectedItem, package)) return;
                checksum.Text = hash;
                if (paths.Length == 0) throw new InvalidDataException(L.T("Das ZIP enthält keine Windows-EXE-Datei.", "The ZIP contains no Windows EXE."));
                exeChoices.ItemsSource = paths; exeChoices.Visibility = Visibility.Visible; exeChoices.SelectedIndex = paths.Length == 1 ? 0 : -1;
                mode.SelectedIndex = 1;
                Status.Text = paths.Length == 1 ? L.T("Start-EXE gefunden und SHA-256 berechnet.", "Start EXE found and SHA-256 calculated.") : L.T("SHA-256 berechnet. Wähle die richtige Start-EXE aus der Liste aus.", "SHA-256 calculated. Pick the right start EXE from the list.");
            });
        }, true);
        hashButton.Visibility = zipButton.Visibility = Visibility.Collapsed;
        var covers = files.Where(entry => SharePointClient.IsCover(entry.Name)).Select(CoverChoice.From).ToList();
        var cover = Select(card, L.T("Vorschaubild", "Cover image"), covers, "Label");
        // Preview at the exact size of the cover area on a launcher tile. Drag to move, mouse wheel to zoom,
        // eyedropper to take the background colour from the picture.
        var preview = new CoverView { Width = 339, Height = 175, Cursor = Cursors.SizeAll, BaseBackground = new LinearGradientBrush(Color.FromRgb(22, 20, 54), Color.FromRgb(8, 54, 75), 25) };
        preview.Clip = new RectangleGeometry(new Rect(0, 0, 339, 175), 16, 16);
        var framing = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 3, 0, 8) };
        var framingRow = new StackPanel { Orientation = Orientation.Horizontal }; framing.Children.Add(framingRow);
        var previewColumn = new StackPanel(); previewColumn.Children.Add(preview); framingRow.Children.Add(previewColumn);
        var sliders = new StackPanel { Width = 280, Margin = new Thickness(20, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top }; framingRow.Children.Add(sliders);
        bool syncing = false, picking = false;
        Slider zoom = null!, horizontal = null!, vertical = null!;
        string background = "";
        void Apply() { if (!syncing) preview.Fit = new CoverFit(zoom.Value, horizontal.Value, vertical.Value, background); }
        Slider Knob(string caption, double min, double max)
        {
            sliders.Children.Add(Label(caption, 12, Muted));
            var slider = new Slider { Minimum = min, Maximum = max, Margin = new Thickness(0, 0, 0, 10) };
            slider.ValueChanged += (_, _) => Apply();
            sliders.Children.Add(slider); return slider;
        }
        zoom = Knob(L.T("Größe (kleiner als 1 zeigt Rand in Hintergrundfarbe)", "Size (below 1 shows a border in the background colour)"), CoverFit.MinZoom, CoverFit.MaxZoom);
        horizontal = Knob(L.T("Position: links … rechts", "Position: left … right"), -1, 1); vertical = Knob(L.T("Position: oben … unten", "Position: top … bottom"), -1, 1);
        // Background colour: presets, hex input, Windows colour dialog and eyedropper.
        var colorCaption = Label(L.T("Hintergrundfarbe", "Background colour"), 12, Muted); colorCaption.Margin = new Thickness(0, 12, 0, 6); previewColumn.Children.Add(colorCaption);
        var colorRow = new WrapPanel { MaxWidth = 339 }; previewColumn.Children.Add(colorRow);
        var hex = new TextBox { Width = 92, Margin = new Thickness(0, 0, 8, 0), MaxLength = 7, ToolTip = L.T("Farbe als #RRGGBB, leer = keine", "Colour as #RRGGBB, empty = none") };
        void SetBackground(string value, bool updateBox = true)
        {
            background = CoverFit.IsColor(value) ? value.ToUpperInvariant() : "";
            if (updateBox) { syncing = true; hex.Text = background; syncing = false; }
            Apply();
        }
        hex.TextChanged += (_, _) => { if (!syncing && (hex.Text.Length == 0 || CoverFit.IsColor(hex.Text))) SetBackground(hex.Text, false); };
        foreach (string preset in new[] { "", "#000000", "#FFFFFF", "#101425", "#1E1A32", "#2B2B2B", "#6945D4", "#247CA5" })
        {
            var swatch = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 6, 6), Cursor = Cursors.Hand, BorderThickness = new Thickness(1.5),
                BorderBrush = new SolidColorBrush(Color.FromRgb(107, 70, 86)), ToolTip = preset.Length == 0 ? L.T("Keine Hintergrundfarbe", "No background colour") : preset,
                Background = preset.Length == 0 ? Brushes.Transparent : new SolidColorBrush((Color)ColorConverter.ConvertFromString(preset)),
                Child = preset.Length == 0 ? new TextBlock { Text = "∅", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = Muted } : null };
            swatch.MouseLeftButtonUp += (_, _) => SetBackground(preset);
            colorRow.Children.Add(swatch);
        }
        var tools = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) }; previewColumn.Children.Add(tools);
        tools.Children.Add(hex);
        Button(tools, L.T("FARBE WÄHLEN …", "PICK COLOUR …"), (_, _) =>
        {
            using var dialog = new System.Windows.Forms.ColorDialog { FullOpen = true, AnyColor = true };
            if (CoverFit.IsColor(background)) { var current = (Color)ColorConverter.ConvertFromString(background); dialog.Color = System.Drawing.Color.FromArgb(current.R, current.G, current.B); }
            if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK) SetBackground($"#{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}");
        }, true);
        Button? pipette = null;
        pipette = Button(tools, L.T("PIPETTE", "EYEDROPPER"), (_, _) =>
        {
            picking = !picking;
            pipette!.Content = picking ? L.T("INS BILD KLICKEN …", "CLICK INTO THE IMAGE …") : L.T("PIPETTE", "EYEDROPPER");
            preview.Cursor = picking ? Cursors.Cross : Cursors.SizeAll;
        }, true);
        pipette.ToolTip = L.T("Danach ins Vorschaubild klicken, um die Farbe an dieser Stelle zu übernehmen.", "Then click into the preview to take the colour at that spot.");
        void SetFit(CoverFit value)
        {
            syncing = true; zoom.Value = value.Zoom; horizontal.Value = value.X; vertical.Value = value.Y; background = value.Background; hex.Text = value.Background; syncing = false;
            preview.Fit = value;
        }
        Button(sliders, L.T("AUSSCHNITT ZURÜCKSETZEN", "RESET FRAMING"), (_, _) => SetFit(CoverFit.Default), true);
        Point? dragStart = null; CoverFit dragFit = CoverFit.Default;
        preview.MouseLeftButtonDown += (_, args) =>
        {
            if (picking)
            {
                if (preview.SampleAt(args.GetPosition(preview)) is Color color) SetBackground($"#{color.R:X2}{color.G:X2}{color.B:X2}");
                picking = false; pipette.Content = L.T("PIPETTE", "EYEDROPPER"); preview.Cursor = Cursors.SizeAll; return;
            }
            dragStart = args.GetPosition(preview); dragFit = preview.Fit; preview.CaptureMouse();
        };
        preview.MouseLeftButtonUp += (_, _) => { dragStart = null; preview.ReleaseMouseCapture(); };
        preview.MouseMove += (_, args) =>
        {
            if (dragStart is not Point start) return;
            var delta = args.GetPosition(preview) - start; var drawn = preview.DrawnSize;
            // Larger than the area: drag the visible part. Smaller: move the picture inside the area.
            double spanX = drawn.Width - preview.Width, spanY = drawn.Height - preview.Height;
            SetFit(dragFit with { X = Math.Abs(spanX) > 1 ? Compat.Clamp(dragFit.X - 2 * delta.X / spanX, -1, 1) : dragFit.X, Y = Math.Abs(spanY) > 1 ? Compat.Clamp(dragFit.Y - 2 * delta.Y / spanY, -1, 1) : dragFit.Y });
        };
        preview.MouseWheel += (_, args) => { SetFit(preview.Fit with { Zoom = Compat.Clamp(preview.Fit.Zoom * Math.Pow(1.1, args.Delta / 120d), CoverFit.MinZoom, CoverFit.MaxZoom) }); args.Handled = true; };
        card.Children.Add(framing);
        cover.SelectionChanged += async (_, _) =>
        {
            preview.Source = null; framing.Visibility = Visibility.Collapsed;
            if (cover.SelectedItem is not CoverChoice choice) return;
            try
            {
                byte[] bytes = await client!.ReadCoverAsync(list.Api, choice.File);
                if (!ReferenceEquals(cover.SelectedItem, choice)) return;
                using var buffer = new MemoryStream(bytes);
                var bitmap = new BitmapImage(); bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.DecodePixelWidth = 640; bitmap.StreamSource = buffer; bitmap.EndInit(); bitmap.Freeze();
                preview.Source = bitmap; framing.Visibility = Visibility.Visible;
            }
            catch (Exception ex) { if (ReferenceEquals(cover.SelectedItem, choice)) Status.Text = L.T("Vorschaubild konnte nicht geladen werden: ", "Cover could not be loaded: ") + ex.Message; }
        };
        Button(card, L.T("VORSCHAUBILD HOCHLADEN", "UPLOAD COVER"), async (_, _) =>
        {
            var dialog = new OpenFileDialog { Filter = L.T("Vorschaubild (*.jpg;*.jpeg;*.png)|*.jpg;*.jpeg;*.png", "Cover image (*.jpg;*.jpeg;*.png)|*.jpg;*.jpeg;*.png"), CheckFileExists = true };
            if (dialog.ShowDialog(this) != true) return;
            await RunAsync(async () =>
            {
                if (new FileInfo(dialog.FileName).Length is <= 0 or > 1048576) throw new InvalidDataException(L.T("Das Vorschaubild darf höchstens 1 MiB groß sein.", "The cover may be at most 1 MiB."));
                string original = Path.GetFileNameWithoutExtension(dialog.FileName);
                if (original.Length > 110) original = original[..110];
                var scratch = Path.Combine(Path.GetTempPath(), "dhn-cover-" + Guid.NewGuid().ToString("N") + "-" + original + Path.GetExtension(dialog.FileName).ToLowerInvariant());
                try
                {
                    File.Copy(dialog.FileName, scratch);
                    var result = await client!.UploadFileAsync(config.VotesUrl, config.LibraryUrl, scratch, new Progress<double>(), CancellationToken.None);
                    var choice = CoverChoice.From(result.File); covers.Add(choice); cover.ItemsSource = covers.ToArray(); cover.SelectedItem = choice;
                }
                finally { File.Delete(scratch); }
            });
        });
        Button(card, L.T("VORSCHAUBILD ENTFERNEN", "REMOVE COVER"), (_, _) => cover.SelectedIndex = -1, true);
        string storedDownload = "";
        string FileLink(SharePointFile entry) => SharePointClient.FileLink(config.LibraryUrl, entry);
        selected.SelectionChanged += (_, _) =>
        {
            if (selected.SelectedItem is not SharePointItem item) return;
            title.Text = item.Title; version.Text = SharePointClient.Value(item, list, "Version");
            description.Text = SharePointClient.Value(item, list, "Beschreibung");
            checksum.Text = SharePointClient.Value(item, list, "SHA256");
            size.Text = SharePointClient.Value(item, list, "GroesseGB");
            startExe.Text = SharePointClient.Metadata(item, list, "DhnStartExe");
            cdKey.Text = SharePointClient.Metadata(item, list, "DhnCdKey");
            (keyPath.Text, keyName.Text) = CdKeyEntry.WithDefaults(SharePointClient.Metadata(item, list, "DhnKeyPath"), SharePointClient.Metadata(item, list, "DhnKeyName"), cdKey.Text, startExe.Text);
            needsKey.IsChecked = cdKey.Text.Length != 0;
            mode.SelectedIndex = SharePointClient.Metadata(item, list, "DhnInstallMode") switch { "zip" => 1, "setup" => 2, _ => 0 };
            cover.SelectedItem = covers.FirstOrDefault(entry => entry.File.Name == SharePointClient.Metadata(item, list, "DhnCover"));
            SetFit(CoverFit.Parse(SharePointClient.Metadata(item, list, "DhnCoverFit")));
            storedDownload = SharePointClient.DownloadLink(item, list);
            file.SelectedItem = files.FirstOrDefault(entry => FileLink(entry) == storedDownload);
        };
        file.SelectionChanged += (_, _) =>
        {
            exeChoices.ItemsSource = null; exeChoices.Visibility = Visibility.Collapsed;
            hashButton.Visibility = zipButton.Visibility = Visibility.Collapsed;
            if (file.SelectedItem is not SharePointFile entry) return;
            bool isZip = entry.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
            zipButton.Visibility = isZip ? Visibility.Visible : Visibility.Collapsed;
            hashButton.Visibility = isZip ? Visibility.Collapsed : Visibility.Visible;
            storedDownload = FileLink(entry);
            size.Text = (entry.Length / 1e9).ToString("0.#########", CultureInfo.InvariantCulture);
            if (uploadedHashes.TryGetValue(entry.ServerPath, out string? hash)) checksum.Text = hash;
            else if (selected.SelectedItem is not SharePointItem current || SharePointClient.DownloadLink(current, list) != storedDownload) checksum.Clear();
        };
        var actions = new WrapPanel(); card.Children.Add(actions);
        Button(actions, L.T("NEUES SPIEL", "NEW GAME"), (_, _) => { selected.SelectedIndex = -1; title.Clear(); version.Text = "1.0"; description.Clear(); checksum.Clear(); size.Text = "0"; file.SelectedIndex = -1; storedDownload = ""; startExe.Clear(); cdKey.Clear(); keyPath.Clear(); keyName.Clear(); needsKey.IsChecked = false; mode.SelectedIndex = 0; cover.SelectedIndex = -1; SetFit(CoverFit.Default); }, true);
        Button(actions, L.T("SPEICHERN", "SAVE"), async (_, _) => await RunAsync(async () =>
        {
            if (!double.TryParse(size.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double gb)) throw new InvalidDataException(L.T("Ungültige Dateigröße.", "Invalid file size."));
            string installMode = mode.SelectedIndex switch { 1 => "zip", 2 => "setup", _ => "" };
            if (installMode != "" && (checksum.Text.Trim().Length != 64 || file.SelectedItem is not SharePointFile package ||
                !package.Name.EndsWith(installMode == "zip" ? ".zip" : ".exe", StringComparison.OrdinalIgnoreCase) || (installMode == "zip" && string.IsNullOrWhiteSpace(startExe.Text))))
                throw new InvalidDataException(L.T("Für die Installation benötigst du das passende Paket, SHA-256 und bei ZIP den Start-EXE-Pfad.", "Installing needs the matching package, SHA-256 and, for ZIPs, the start EXE path."));
            bool useKey = needsKey.IsChecked == true;
            if (useKey && (cdKey.Text.Trim().Length == 0 || keyPath.Text.Trim().Length == 0)) throw new InvalidDataException(L.T("Für den CD-Key Registry-Pfad und Key eingeben oder das Häkchen entfernen.", "Enter registry path and key for the CD key, or clear the checkbox."));
            var game = new GameDetails(title.Text, version.Text, description.Text, storedDownload, checksum.Text.Trim(), gb, startExe.Text.Trim(), (cover.SelectedItem as CoverChoice)?.File.Name ?? "", installMode, cover.SelectedItem is CoverChoice ? preview.Fit.Serialize() : "", useKey ? cdKey.Text.Trim() : "", useKey ? keyPath.Text.Trim() : "", useKey ? keyName.Text.Trim() : "");
            await client!.SaveGameAsync(list, selected.SelectedItem as SharePointItem, game);
            await LoadPageAsync("games"); Status.Text = L.T("Spiel gespeichert. Es steht automatisch zur Abstimmung.", "Game saved. It is automatically up for voting.");
        }));
        Button(actions, L.T("IN DEN PAPIERKORB", "MOVE TO RECYCLE BIN"), async (_, _) =>
        {
            if (selected.SelectedItem is not SharePointItem item || !Confirm(L.T($"Spiel '{item.Title}' aus dem Katalog entfernen?", $"Remove '{item.Title}' from the catalog?"))) return;
            await RunAsync(async () => { await client!.RecycleItemAsync(list, item); await LoadPageAsync("games"); });
        }, true);
        AddPatchCard(list, files, selected);
    }

    private void ShowFiles(IReadOnlyList<SharePointFile> files)
    {
        SetPage(L.T("Dateien / Uploads", "Files / Uploads"), L.T("Spielepakete in den DHN-Ordner hochladen und verwalten.", "Upload and manage game packages in the DHN folder."));
        var card = Card(L.T("Spielepakete", "Game packages"), L.T($"{files.Count} Datei(en) · {files.Sum(file => file.Length) / 1e9:N2} GB", $"{files.Count} file(s) · {files.Sum(file => file.Length) / 1e9:N2} GB"));
        var grid = new DataGrid { ItemsSource = files, AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, MinHeight = 100, MaxHeight = 380, SelectionMode = DataGridSelectionMode.Single };
        grid.Columns.Add(new DataGridTextColumn { Header = L.T("Dateiname", "File name"), Binding = new Binding("Name") { Mode = BindingMode.OneWay }, Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Bytes", Binding = new Binding("Length") { Mode = BindingMode.OneWay, StringFormat = "N0" }, Width = 160 });
        card.Children.Add(grid);
        var bar = new ProgressBar { Height = 10, Minimum = 0, Maximum = 100, Foreground = Accent, Margin = new Thickness(0, 12, 0, 12) }; card.Children.Add(bar);
        var actions = new WrapPanel(); card.Children.Add(actions);
        Button(actions, L.T("DATEI HOCHLADEN", "UPLOAD FILE"), async (_, _) =>
        {
            var dialog = new OpenFileDialog { CheckFileExists = true, Title = L.T("Spielepaket auswählen", "Choose game package") };
            if (dialog.ShowDialog(this) != true) return;
            string path = dialog.FileName;
            await RunAsync(async () =>
            {
                Status.Text = L.T("Upload läuft …", "Uploading …");
                using var cancellation = new CancellationTokenSource();
                uploadCancellation = cancellation;
                CancelUploadButton.Visibility = Visibility.Visible;
                try
                {
                    var result = await client!.UploadFileAsync(config.VotesUrl, config.LibraryUrl, path, new Progress<double>(value => { bar.Value = value; Status.Text = $"Upload {value:F0} %"; }), cancellation.Token);
                    uploadedHashes[result.File.ServerPath] = result.Checksum;
                    await LoadPageAsync("files"); Status.Text = L.T($"Upload abgeschlossen. SHA-256: {result.Checksum}", $"Upload finished. SHA-256: {result.Checksum}");
                }
                catch (OperationCanceledException) { await LoadPageAsync("files"); Status.Text = L.T("Upload abgebrochen.", "Upload cancelled."); }
                finally { uploadCancellation = null; CancelUploadButton.Visibility = Visibility.Collapsed; }
            });
        });
        Button(actions, L.T("DATEI ENTFERNEN", "REMOVE FILE"), async (_, _) =>
        {
            if (grid.SelectedItem is not SharePointFile file || !Confirm(L.T($"'{file.Name}' in den OneDrive-Papierkorb verschieben?", $"Move '{file.Name}' to the OneDrive recycle bin?"))) return;
            await RunAsync(async () => { await client!.RecycleFileAsync(config.VotesUrl, config.LibraryUrl, file); await LoadPageAsync("files"); });
        }, true);
        Button(actions, L.T("SPIEL VERKNÜPFEN", "LINK GAME"), async (_, _) => await RenderPageAsync("games"), true);
        var update = Card(L.T("Launcher-Update verteilen", "Distribute launcher update"), L.T("Neue DHN Loadout.exe auswählen. Sie wird als Update in den Spieleordner geladen; alle Launcher installieren sie nach der nächsten Anmeldung selbst. Ältere Updates werden entfernt.", "Choose a new DHN Loadout.exe. It is uploaded to the games folder as an update and every launcher installs it after the next sign-in. Older updates are removed."));
        var published = files.Select(file => System.Text.RegularExpressions.Regex.Match(file.Name, @"^DHN-Loadout-(\d+\.\d+\.\d+)-[0-9A-Fa-f]{64}\.exe$"))
            .Where(match => match.Success).Select(match => Version.Parse(match.Groups[1].Value)).DefaultIfEmpty().Max();
        update.Children.Add(Label(published == null ? L.T("Aktuell ist kein Launcher-Update veröffentlicht.", "No launcher update is published right now.")
            : L.T($"Veröffentlicht: Version {published.ToString(3)}. Launcher mit älterer Version bieten das Update nach der Anmeldung an.", $"Published: version {published.ToString(3)}. Launchers with an older version offer the update after signing in."), 14, Accent));
        Button(update, L.T("LAUNCHER-UPDATE VERÖFFENTLICHEN", "PUBLISH LAUNCHER UPDATE"), async (_, _) =>
        {
            var dialog = new OpenFileDialog { Filter = "DHN Loadout (*.exe)|*.exe", CheckFileExists = true, Title = L.T("Neue DHN Loadout.exe auswählen", "Choose the new DHN Loadout.exe") };
            if (dialog.ShowDialog(this) != true) return;
            await RunAsync(async () =>
            {
                var name = System.Reflection.AssemblyName.GetAssemblyName(dialog.FileName);
                if (name.Name != "DHN.Launcher" || name.Version == null) throw new InvalidDataException(L.T("Das ist keine DHN-Loadout-EXE.", "This is not a DHN Loadout EXE."));
                var version = new Version(name.Version.Major, name.Version.Minor, Math.Max(name.Version.Build, 0));
                // Compared with what is already published, not with the running admin: the admin usually runs exactly the version it publishes.
                if (published != null && version <= published && !Confirm(L.T($"Version {version.ToString(3)} ist nicht neuer als das bereits veröffentlichte Update {published.ToString(3)}. Trotzdem veröffentlichen?", $"Version {version.ToString(3)} is not newer than the published update {published.ToString(3)}. Publish anyway?"))) return;
                string hash;
                using (var stream = File.OpenRead(dialog.FileName)) hash = Compat.ToHex(await Compat.Sha256Async(stream));
                string folder = Path.Combine(Path.GetTempPath(), "DHN-Update-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(folder);
                try
                {
                    string staged = Path.Combine(folder, $"DHN-Loadout-{version.ToString(3)}-{hash}.exe");
                    File.Copy(dialog.FileName, staged);
                    Status.Text = L.T("Launcher-Update wird hochgeladen …", "Uploading launcher update …");
                    var result = await client!.UploadFileAsync(config.VotesUrl, config.LibraryUrl, staged, new Progress<double>(value => Status.Text = $"Upload {value:F0} %"), CancellationToken.None);
                    foreach (var old in files.Where(file => MainWindow.IsLauncherUpdateFile(file.Name) && file.Name != result.File.Name))
                        await client.RecycleFileAsync(config.VotesUrl, config.LibraryUrl, old);
                    await LoadPageAsync("files");
                    Status.Text = L.T($"Update {version.ToString(3)} veröffentlicht. Die Launcher aktualisieren sich bei der nächsten Anmeldung.", $"Update {version.ToString(3)} published. Launchers update themselves at the next sign-in.");
                }
                finally { try { Directory.Delete(folder, true); } catch { } }
            });
        });
    }

    private void CancelUpload_Click(object sender, RoutedEventArgs e) => uploadCancellation?.Cancel();

    private void ShowUsers(SharePointList list, IReadOnlyList<ParticipantAccess> participants, IReadOnlyDictionary<int, string> names)
    {
        SetPage(L.T("Benutzer", "Users"), L.T("Individuelle E-Mail-Zugänge verwalten.", "Manage personal email access."));
        var overview = Card(L.T("Teilnehmerplätze", "Participant slots"));
        string ownerName = identity != null && names.TryGetValue(identity.Id, out var nick) ? nick : identity?.Name ?? "";
        overview.Children.Add(Label(L.T($"{ownerName} (du, Besitzer) · voller Zugriff, ohne eigenen Teilnehmerplatz", $"{ownerName} (you, owner) · full access, no participant slot of its own"), 14, Accent));
        var ownerRow = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 10) };
        var ownerSave = new Button { Content = L.T("SPEICHERN", "SAVE"), Margin = new Thickness(8, 5, 0, 12) };
        DockPanel.SetDock(ownerSave, Dock.Right); ownerRow.Children.Add(ownerSave);
        var ownerBox = new TextBox { Text = ownerName, ToolTip = L.T("So erscheinst du für die Crew in Chat, Kommentaren, Installationen und Abstimmung.", "How the crew sees you in chat, comments, installs and votes.") };
        ownerRow.Children.Add(ownerBox);
        overview.Children.Add(Label(L.T("Dein Anzeigename für die Crew", "Your display name for the crew"), 13, Muted));
        overview.Children.Add(ownerRow);
        ownerSave.Click += async (_, _) => await RunAsync(async () =>
        {
            if (identity == null) return;
            if (!await client!.CommunityListExistsAsync(SharePointClient.CommunityListUrl(config, CommunityKind.Names))) throw new InvalidDataException(L.T("Zuerst unter Spielvorschläge auf ZUGRIFF SYNCHRONISIEREN klicken.", "Click SYNC ACCESS under Game suggestions first."));
            await client.SetNameAsync(config, identity.Id, ownerBox.Text);
            await LoadPageAsync("users"); Status.Text = L.T("Anzeigename gespeichert.", "Display name saved.");
        });
        foreach (var row in participants)
        {
            string state = row.Voters.Count != 0 ? string.Join(", ", row.Voters.Select(voter => voter.Email))
                : PendingInvites.TryGetValue(row.Item.Id, out var invite) ? L.T($"Einladung an {invite.Email} am {invite.InvitedUtc.ToLocalTime():dd.MM. HH:mm} gesendet – wartet auf Annahme, danach automatische Zuweisung", $"Invitation sent to {invite.Email} on {invite.InvitedUtc.ToLocalTime():dd.MM. HH:mm} – waiting for acceptance, then assigned automatically")
                : L.T("Kein Gast zugewiesen", "No guest assigned");
            var line = Label(row.Item.Title + "  ·  " + state, 14, row.Voters.Count == 0 ? Muted : Accent);
            overview.Children.Add(line);
        }
        var editor = Card(L.T("Zugriff verwalten", "Manage access"), L.T("Ein Gast erhält Leserechte auf Katalog und Dateien sowie Zugang zu Abstimmung, Chat, Vorschlägen und Installationsübersicht.", "A guest gets read access to catalog and files, plus voting, chat, suggestions and the install overview."));
        var rowSelect = Select(editor, L.T("Teilnehmerplatz", "Participant slot"), list.Items, "Title");
        var name = Field(editor, L.T("Anzeigename", "Display name"));
        var email = Field(editor, L.T("E-Mail-Adresse", "Email address"));
        rowSelect.SelectionChanged += (_, _) =>
        {
            if (rowSelect.SelectedItem is not SharePointItem item) return;
            name.Text = item.Title;
            email.Text = participants.First(entry => entry.Item.Id == item.Id).Voters.FirstOrDefault()?.Email ?? (PendingInvites.TryGetValue(item.Id, out var pending) ? pending.Email : "");
        };
        WrapPanel Section(string caption)
        {
            editor.Children.Add(new TextBlock { Text = caption, FontSize = 12, FontWeight = FontWeights.Bold, Foreground = Accent, Margin = new Thickness(0, 10, 0, 6) });
            var panel = new WrapPanel(); editor.Children.Add(panel); return panel;
        }
        var places = Section(L.T("TEILNEHMERPLATZ", "PARTICIPANT SLOT"));
        Button(places, L.T("HINZUFÜGEN", "ADD"), async (_, _) => await RunAsync(async () =>
        {
            var created = await client!.CreateParticipantAsync(list, name.Text);
            // With an email address filled in, the invitation goes out right away and the slot is assigned once it is accepted.
            string address = email.Text.Trim();
            if (address.Length != 0 && Confirm(L.T($"Gleich die Microsoft-Einladung an {address} senden? Nach der Annahme wird der Platz automatisch zugewiesen.", $"Send the Microsoft invitation to {address} right away? The slot is assigned automatically once it is accepted.")))
            {
                await client.InviteGuestAsync(config, address);
                SetPendingInvite(created.Id, new PendingInvite(address, DateTime.UtcNow));
            }
            await LoadPageAsync("users");
        }));
        Button(places, L.T("NAMEN SPEICHERN", "SAVE NAME"), async (_, _) => await RunAsync(async () =>
        {
            if (rowSelect.SelectedItem is not SharePointItem row) throw new InvalidDataException(L.T("Teilnehmerplatz auswählen.", "Choose a participant slot."));
            await client!.RenameParticipantAsync(list, row, name.Text); await LoadPageAsync("users");
        }), true);
        Button(places, L.T("ENTFERNEN", "REMOVE"), async (_, _) =>
        {
            if (rowSelect.SelectedItem is not SharePointItem row || !Confirm(L.T($"'{row.Title}' und seine Stimmen in den Papierkorb verschieben und den zugeordneten Gastzugriff entziehen?", $"Move '{row.Title}' and its votes to the recycle bin and revoke the assigned guest access?"))) return;
            await RunAsync(async () =>
            {
                foreach (var voter in participants.Single(entry => entry.Item.Id == row.Id).Voters)
                    await client!.RevokeGuestAsync(config, list, voter);
                await client!.RecycleItemAsync(list, row); await LoadPageAsync("users");
            });
        }, true);
        var access = Section(L.T("MICROSOFT-ZUGANG  ·  1. einladen, 2. nach Annahme zuweisen", "MICROSOFT ACCESS  ·  1. invite, 2. assign once accepted"));
        Button(access, L.T("1 · EINLADUNG SENDEN", "1 · SEND INVITATION"), async (_, _) =>
        {
            if (rowSelect.SelectedItem is not SharePointItem target) { Status.Text = L.T("Zuerst den Teilnehmerplatz auswählen, für den die Einladung gilt.", "First choose the participant slot the invitation is for."); return; }
            string address = email.Text.Trim();
            if (!Confirm(L.T($"Microsoft-Einladung für den privaten DHN-Spieleordner an {address} senden (Platz „{target.Title}“)?", $"Send a Microsoft invitation for the private DHN games folder to {address} (slot “{target.Title}”)?"))) return;
            await RunAsync(async () =>
            {
                await client!.InviteGuestAsync(config, address);
                SetPendingInvite(target.Id, new PendingInvite(address, DateTime.UtcNow));
                await LoadPageAsync("users");
                Status.Text = L.T("Einladung gesendet. Sobald sie angenommen ist, wird der Platz automatisch zugewiesen (solange der Admin offen ist).", "Invitation sent. Once it is accepted, the slot is assigned automatically (while the admin is open).");
            });
        });
        Button(access, L.T("2 · ZUGRIFF ZUWEISEN", "2 · ASSIGN ACCESS"), async (_, _) =>
        {
            if (rowSelect.SelectedItem is not SharePointItem row || !Confirm(L.T($"{email.Text.Trim()} Zugriff auf den DHN-Workspace als '{row.Title}' erteilen?", $"Give {email.Text.Trim()} access to the DHN workspace as '{row.Title}'?"))) return;
            await RunAsync(async () =>
            {
                var guest = await client!.FindGuestAsync(config.VotesUrl, email.Text.Trim());
                await client.AssignGuestAsync(config, list, row, guest); SetPendingInvite(row.Id, null); await LoadPageAsync("users");
            });
        });
        Button(access, L.T("ZUGRIFF ENTZIEHEN", "REVOKE ACCESS"), async (_, _) =>
        {
            if (!Confirm(L.T($"Die direkt zugewiesenen DHN-Berechtigungen für {email.Text.Trim()} entfernen?", $"Remove the directly assigned DHN permissions of {email.Text.Trim()}?"))) return;
            await RunAsync(async () => { var guest = await client!.FindGuestAsync(config.VotesUrl, email.Text.Trim()); await client.RevokeGuestAsync(config, list, guest); await LoadPageAsync("users"); });
        }, true);
        ShowRegistrationAdmin();
    }

    private void ShowVotes(SharePointList catalog, IReadOnlyList<CommunityEntry>? ballots, IReadOnlyDictionary<int, string> names)
    {
        SetPage(L.T("Als nächstes", "Up next"), L.T("Ergebnisse einsehen und für die nächste Runde zurücksetzen.", "See the results and reset for the next round."));
        var result = Card(L.T("Ergebnisse", "Results"), L.T("Jedes Spiel im Katalog steht automatisch zur Wahl. Jede Person hat eine Stimme; es zählt ihre letzte Wahl.", "Every game in the catalog is up for voting. Everyone has one vote; the latest choice counts."));
        if (ballots == null) { result.Children.Add(Label(L.T("Die Abstimmung ist noch nicht eingerichtet. Unter Spielvorschläge auf ZUGRIFF SYNCHRONISIEREN klicken.", "Voting is not set up yet. Click SYNC ACCESS under Game suggestions."), 14, Muted)); return; }
        var current = SharePointClient.CurrentVotes(ballots);
        var games = catalog.Items.Select(item => (item.Title, Voters: current.Values.Where(entry => entry.GameId == MainWindow.CatalogGameIdFor(catalog.Api, item.Id)).Select(entry => names.TryGetValue(entry.AuthorId, out var name) ? name : entry.AuthorName).OrderBy(name => name).ToArray()))
            .OrderByDescending(game => game.Voters.Length).ThenBy(game => game.Title).ToArray();
        foreach (var game in games)
        {
            result.Children.Add(Label(L.T($"{game.Title} · {game.Voters.Length} von {current.Count} Stimmen", $"{game.Title} · {game.Voters.Length} of {current.Count} votes"), 16, Accent, true));
            if (game.Voters.Length != 0) result.Children.Add(Label(string.Join(", ", game.Voters), 13, Muted));
            result.Children.Add(new ProgressBar { Minimum = 0, Maximum = Math.Max(1, current.Count), Value = game.Voters.Length, Foreground = Accent, Height = 8, Margin = new Thickness(0, 4, 0, 15) });
        }
        if (games.Length == 0) result.Children.Add(Label(L.T("Noch keine Spiele im Katalog.", "No games in the catalog yet.")));
        var edit = Card(L.T("Neue Runde", "New round"));
        Button(edit, L.T("ALLE STIMMEN ZURÜCKSETZEN", "RESET ALL VOTES"), async (_, _) =>
        {
            if (!Confirm(L.T("Alle Stimmen in den Papierkorb verschieben und eine neue Abstimmungsrunde beginnen?", "Move all votes to the recycle bin and start a new voting round?"))) return;
            await RunAsync(async () => { await client!.ResetAllVotesAsync(config); await LoadPageAsync("votes"); });
        }, true);
    }

    private void ShowSettings()
    {
        SetPage(L.T("Einrichtung", "Setup"), L.T("Verbindung mit den freigegebenen DHN-Ressourcen.", "Connection to the shared DHN resources."));
        var card = Card("DHN Workspace");
        var library = Field(card, L.T("OneDrive-Spieleordner", "OneDrive games folder"), config.LibraryUrl);
        var catalog = Field(card, L.T("Spielekatalog", "Game catalog"), config.CatalogUrl);
        var votes = Field(card, L.T("Abstimmungen", "Votes"), config.VotesUrl);
        var registration = Field(card, L.T("OneDrive-Dateianforderungslink (optional)", "OneDrive file request link (optional)"), config.RegistrationUrl);
        var actions = new WrapPanel(); card.Children.Add(actions);
        Button(actions, L.T("SPEICHERN UND VERBINDEN", "SAVE AND CONNECT"), async (_, _) =>
        {
            try { if (busy) throw new InvalidOperationException(L.T("Warte auf den laufenden Verwaltungsvorgang.", "Wait for the running admin operation.")); var value = new WorkspaceConfiguration(library.Text, catalog.Text, votes.Text, config.SuggestionsUrl, config.InfoUrl, registration.Text).Validate(); UseConfig(value); config.Save(Path.Combine(root, "admin-workspace.json")); await ConnectAsync(); }
            catch (Exception ex) { Status.Text = ex.Message; }
        });
        Button(actions, L.T("KONFIGURATION IMPORTIEREN", "IMPORT CONFIGURATION"), async (_, _) =>
        {
            var dialog = new OpenFileDialog { Filter = L.T("DHN-Konfiguration (*.json)|*.json", "DHN configuration (*.json)|*.json"), CheckFileExists = true };
            if (dialog.ShowDialog(this) != true) return;
            try { if (busy) throw new InvalidOperationException(L.T("Warte auf den laufenden Verwaltungsvorgang.", "Wait for the running admin operation.")); UseConfig(WorkspaceConfiguration.Load(dialog.FileName)); config.Save(Path.Combine(root, "admin-workspace.json")); await ConnectAsync(); }
            catch (Exception ex) { Status.Text = ex.Message; }
        }, true);
        Button(actions, L.T("CREW-KONFIGURATION EXPORTIEREN", "EXPORT CREW CONFIGURATION"), (_, _) =>
        {
            try
            {
                var dialog = new SaveFileDialog { Filter = L.T("DHN-Konfiguration (*.json)|*.json", "DHN configuration (*.json)|*.json"), FileName = "dhn-workspace.json" };
                if (dialog.ShowDialog(this) == true) new WorkspaceConfiguration(library.Text, catalog.Text, votes.Text, config.SuggestionsUrl, config.InfoUrl, registration.Text).Validate().Save(dialog.FileName);
            }
            catch (Exception ex) { Status.Text = ex.Message; }
        }, true);
    }

    private void ShowCommunityEditor(SharePointList? list, bool suggestions, IReadOnlyList<CommunityEntry>? requests = null, IReadOnlyList<WorkspaceGuest>? guests = null)
    {
        string target = suggestions ? "suggestions" : "info";
        SetPage(suggestions ? L.T("Spielvorschläge", "Game suggestions") : L.T("LAN-Infos", "LAN info"), suggestions ? L.T("Vorschläge der Crew verwalten.", "Manage the crew's suggestions.") : L.T("Informationen für die Crew veröffentlichen.", "Publish information for the crew."));
        var setup = Card(L.T("Community-Listen", "Community lists"), (list == null ? L.T("Dieser Bereich ist noch nicht eingerichtet. ", "This section is not set up yet. ") : L.T("Berechtigungen der bestehenden Teilnehmer synchronisieren. ", "Sync the permissions of existing participants. ")) +
            L.T("Richtet Spielvorschläge, Kommentare, Dateiaufträge, LAN-Infos, Installationsübersicht und Chat gemeinsam ein. Fehlende Listen werden angelegt.", "Sets up game suggestions, comments, file requests, LAN info, install overview and chat together. Missing lists are created."));
        Button(setup, list == null ? L.T("COMMUNITY EINRICHTEN", "SET UP COMMUNITY") : L.T("ZUGRIFF SYNCHRONISIEREN", "SYNC ACCESS"), async (_, _) => await RunAsync(async () =>
        {
            var roster = await client!.ReadListAsync(config.VotesUrl);
            var participants = await client.ReadParticipantsAsync(roster);
            await client.SetupCommunityAsync(config, participants.SelectMany(row => row.Voters).Where(guest => guest.Id != identity!.Id && guest.Email.Length != 0).ToArray());
            await LoadPageAsync(target);
        }));
        if (list == null) return;
        if (suggestions) ShowAcceptSuggestion(list, requests, guests ?? Array.Empty<WorkspaceGuest>());
        var editor = Card(L.T("Einträge", "Entries"));
        var select = Select(editor, L.T("Vorhandener Eintrag", "Existing entry"), list.Items, "Title");
        var title = Field(editor, L.T("Titel", "Title")); var desc = Field(editor, L.T("Beschreibung", "Description"), multiline: true);
        select.SelectionChanged += (_, _) => { if (select.SelectedItem is SharePointItem item) { title.Text = item.Title; desc.Text = SharePointClient.Value(item, list, "Beschreibung"); } };
        var actions = new WrapPanel(); editor.Children.Add(actions);
        Button(actions, L.T("NEUER EINTRAG", "NEW ENTRY"), (_, _) => { select.SelectedIndex = -1; title.Clear(); desc.Clear(); }, true);
        Button(actions, L.T("SPEICHERN", "SAVE"), async (_, _) => await RunAsync(async () => { await client!.SaveCommunityItemAsync(list, select.SelectedItem as SharePointItem, title.Text, desc.Text); await LoadPageAsync(target); }));
        Button(actions, L.T("ENTFERNEN", "REMOVE"), async (_, _) => await RunAsync(async () => { if (select.SelectedItem is SharePointItem item && Confirm(L.T($"'{item.Title}' in den Papierkorb verschieben?", $"Move '{item.Title}' to the recycle bin?"))) { await client!.RecycleItemAsync(list, item); await LoadPageAsync(target); } }), true);
    }

    private sealed record GuestChoice(WorkspaceGuest Guest, string Label);

    private void ShowAcceptSuggestion(SharePointList list, IReadOnlyList<CommunityEntry>? requests, IReadOnlyList<WorkspaceGuest> guests)
    {
        var accept = Card(L.T("Vorschlag annehmen", "Accept suggestion"), L.T("Die gewählte Person bekommt im Launcher eine Ablage, in die sie die Spieldateien ziehen kann. Dafür erhält sie Schreibrecht auf genau einen eigenen Ordner unter DHN-Eingang, ohne Link.", "The chosen person gets a drop zone in the launcher to drag the game files into. For that they get write access to exactly one folder of their own under DHN-Eingang, without any link."));
        if (requests == null) { accept.Children.Add(Label(L.T("Noch nicht eingerichtet: oben auf ZUGRIFF SYNCHRONISIEREN klicken.", "Not set up yet: click SYNC ACCESS above."), 14, Muted)); return; }
        var open = list.Items.Where(item => !requests.Any(request => request.GameId == item.Id.ToString(CultureInfo.InvariantCulture))).ToArray();
        var suggestion = Select(accept, L.T("Vorschlag", "Suggestion"), open, "Title");
        var person = Select(accept, L.T("Wer stellt die Dateien bereit?", "Who provides the files?"), guests.Select(guest => new GuestChoice(guest, guest.Name.Length != 0 ? guest.Name : guest.Email)).ToArray(), "Label");
        Button(accept, L.T("ANNEHMEN UND DATEIEN ANFORDERN", "ACCEPT AND REQUEST FILES"), async (_, _) =>
        {
            if (suggestion.SelectedItem is not SharePointItem item || person.SelectedItem is not GuestChoice choice) { Status.Text = L.T("Vorschlag und Person auswählen.", "Choose a suggestion and a person."); return; }
            if (!Confirm(L.T($"'{item.Title}' annehmen und {choice.Label} um die Dateien bitten?", $"Accept '{item.Title}' and ask {choice.Label} for the files?"))) return;
            await RunAsync(async () => { await client!.AcceptSuggestionAsync(config, item, choice.Guest); await LoadPageAsync("suggestions"); Status.Text = L.T($"{choice.Label} sieht die Anfrage beim nächsten Start oder spätestens nach einer Minute im Launcher.", $"{choice.Label} will see the request in the launcher at the next start or within a minute."); });
        });
        if (requests.Count == 0) return;
        var running = Card(L.T("Dateiaufträge", "File requests"), L.T("Hochgeladene Dateien liegen in deinem OneDrive unter DHN-Eingang. ABSCHLIESSEN entzieht das Schreibrecht wieder; die Dateien bleiben liegen.", "Uploaded files are in your OneDrive under DHN-Eingang. CLOSE removes the write access again; the files stay."));
        foreach (var request in requests.OrderByDescending(entry => entry.Id))
        {
            var row = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 4, 0, 4) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(buttons, Dock.Right); row.Children.Add(buttons);
            Button(buttons, L.T("ORDNER ÖFFNEN", "OPEN FOLDER"), (_, _) =>
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(SharePointClient.FolderBrowserUrl(config, request.Folder)) { UseShellExecute = true }); }
                catch (Exception ex) { Status.Text = ex.Message; }
            }, true);
            Button(buttons, L.T("ABSCHLIESSEN", "CLOSE"), async (_, _) =>
            {
                if (!Confirm(L.T($"Auftrag '{request.Title}' abschließen? {request.Text} kann danach nichts mehr hochladen.", $"Close the request '{request.Title}'? {request.Text} will not be able to upload anymore."))) return;
                await RunAsync(async () => { await client!.CloseRequestAsync(config, request); await LoadPageAsync("suggestions"); });
            }, true);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(Label(request.Title, 16, Accent, true));
            var detail = Label(L.T($"{request.Text} · seit {request.CreatedUtc.ToLocalTime():dd.MM.yyyy}", $"{request.Text} · since {request.CreatedUtc.ToLocalTime():dd.MM.yyyy}"), 13, Muted); detail.Margin = new Thickness(0); text.Children.Add(detail);
            row.Children.Add(text);
            running.Children.Add(row);
        }
    }
}
