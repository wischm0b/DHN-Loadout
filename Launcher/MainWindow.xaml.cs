using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace DHN.Launcher;

public partial class MainWindow : Window
{
    private readonly string settingsDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DHN Loadout");
    private readonly string downloadDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "DHN Loadout");
    private readonly ObservableCollection<DownloadEntry> downloads = new();
    private readonly ObservableCollection<InstalledGame> installedGames = new();
    private WorkspaceConfiguration configuration = new();
    private TrustedNavigation trustedNavigation = new(new WorkspaceConfiguration());
    private Task? browserInitialization;
    private string activePage = "settings";
    private bool signingOut;
    private bool workspaceAuthenticated;
    private bool initialSync;

    public MainWindow()
    {
        InitializeComponent();
        VersionLabel.Text = "v" + AppVersion.Text;
        // The frame around the status controls is shown only while at least one of them is visible.
        var visibility = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(VisibilityProperty, typeof(UIElement));
        foreach (UIElement child in StatusItems.Children) visibility.AddValueChanged(child, (_, _) => UpdateStatusFrame());
        UpdateStatusFrame();
        DownloadsGrid.ItemsSource = downloads;
        InstalledList.ItemsSource = installedGames;
        Loaded += Window_Loaded;
        Closing += Window_Closing;
        RememberPlacement();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        RemoveReplacedExecutable();
        ShowGuideOnFirstStart();
        LanguageSwitch.Text = L.English ? "Deutsch" : "English";
        LoadInstalledGames();
        LoadDownloads();
        LoadPlaytime();
        WatchCod4();
        try
        {
            string saved = Path.Combine(settingsDirectory, "workspace.json");
            string sidecar = Path.Combine(AppContext.BaseDirectory, "dhn-workspace.json");
            if (File.Exists(saved)) ApplyConfiguration(WorkspaceConfiguration.Load(saved).WithEmbeddedDefaults());
            else if (File.Exists(sidecar)) ApplyConfiguration(WorkspaceConfiguration.Load(sidecar).WithEmbeddedDefaults());
            else if (WorkspaceConfiguration.Embedded() is { } embedded) ApplyConfiguration(embedded);
        }
        catch (Exception ex) { Status.Text = L.T("Konfiguration konnte nicht geladen werden: ", "Configuration could not be loaded: ") + ex.Message; }
        ShowLoginGate();
        if (configuration.IsConfigured)
        {
            bool cache = TryLoadCatalogCache();
            initialSync = cache || File.Exists(Path.Combine(settingsDirectory, "registration-visited"));
            if (initialSync) await ShowPageAsync("catalog");
        }
    }

    private void ApplyConfiguration(WorkspaceConfiguration value)
    {
        configuration = value;
        trustedNavigation = new TrustedNavigation(value);
        LibraryUrl.Text = value.LibraryUrl;
        CatalogUrl.Text = value.CatalogUrl;
        VotesUrl.Text = value.VotesUrl;
        SuggestionsUrl.Text = value.SuggestionsUrl;
        InfoUrl.Text = value.InfoUrl;
        RegistrationUrl.Text = value.RegistrationUrl;
        UpdateAccountControls(false);
    }

    private WorkspaceConfiguration ReadConfiguration() => new WorkspaceConfiguration(
        LibraryUrl.Text, CatalogUrl.Text, VotesUrl.Text, SuggestionsUrl.Text, InfoUrl.Text, RegistrationUrl.Text).Validate();

    private async void SaveConfiguration_Click(object sender, RoutedEventArgs e)
    {
        if (HasRunningDownloads()) { Status.Text = L.T("Beende zuerst laufende oder pausierte Downloads.", "Finish running or paused downloads first."); return; }
        try
        {
            var value = ReadConfiguration();
            value.Save(Path.Combine(settingsDirectory, "workspace.json"));
            ApplyConfiguration(value);
            Status.Text = L.T("DHN-Workspace gespeichert.", "DHN workspace saved.");
            await ShowPageAsync("catalog");
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private async void ImportConfiguration_Click(object sender, RoutedEventArgs e)
    {
        if (HasRunningDownloads()) { Status.Text = L.T("Beende zuerst laufende oder pausierte Downloads.", "Finish running or paused downloads first."); return; }
        var dialog = new OpenFileDialog { Filter = L.T("DHN-Konfiguration (*.json)|*.json", "DHN configuration (*.json)|*.json"), CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var value = WorkspaceConfiguration.Load(dialog.FileName);
            value.Save(Path.Combine(settingsDirectory, "workspace.json"));
            ApplyConfiguration(value);
            Status.Text = L.T("Workspace importiert.", "Workspace imported.");
            await ShowPageAsync("catalog");
        }
        catch (Exception ex) { Status.Text = L.T("Import fehlgeschlagen: ", "Import failed: ") + ex.Message; }
    }

    private void ExportConfiguration_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var value = ReadConfiguration();
            var dialog = new SaveFileDialog { Filter = L.T("DHN-Konfiguration (*.json)|*.json", "DHN configuration (*.json)|*.json"), FileName = "dhn-workspace.json" };
            if (dialog.ShowDialog(this) != true) return;
            value.Save(dialog.FileName);
            Status.Text = L.T("Konfiguration exportiert. Teile sie nur mit deiner DHN-Crew.", "Configuration exported. Share it only with your DHN crew.");
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private void UpdateStatusFrame() =>
        StatusFrame.Visibility = StatusItems.Children.OfType<UIElement>().Any(child => child.Visibility == Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;

    private async void Navigation_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string page }) await ShowPageAsync(page);
    }

    private async Task ShowPageAsync(string page)
    {
        if (signingOut) return;
        if (registrationSending) { Status.Text = L.T("Die Registrierung wird gerade übertragen. Bitte kurz warten.", "Registration is being sent. Please wait a moment."); return; }
        if (page == "login" || (!workspaceAuthenticated && page is not ("catalog" or "registration"))) { ShowLoginGate(); return; }
        bool keepNative = page == activePage && NativePanel.Visibility == Visibility.Visible;
        activePage = page;
        HighlightNavigation();
        pendingNativeResource = null;
        nativeVersion++;
        LoginPanel.Visibility = WebPanel.Visibility = NativePanel.Visibility = SettingsPanel.Visibility = DownloadsPanel.Visibility = InstalledPanel.Visibility = Visibility.Collapsed;
        LoginBack.Visibility = workspaceAuthenticated ? Visibility.Collapsed : Visibility.Visible;
        BrowserActions.Visibility = Visibility.Collapsed;
        switch (page)
        {
            case "statistics": ShowStatistics(); return;
            case "registration": ShowRegistration(); return;
            case "settings":
                PageTitle.Text = L.T("Workspace einrichten", "Set up workspace");
                PageSubtitle.Text = L.T("Freigabelinks für die DHN-Crew konfigurieren.", "Configure the shared links for the DHN crew.");
                SettingsPanel.Visibility = Visibility.Visible;
                return;
            case "downloads":
                PageTitle.Text = "Downloads";
                PageSubtitle.Text = L.T("Dateiübertragungen und SHA-256-Prüfung.", "File transfers and SHA-256 checks.");
                DownloadsPanel.Visibility = Visibility.Visible;
                return;
            case "installed":
                PageTitle.Text = L.T("Installierte Spiele", "Installed games");
                PageSubtitle.Text = L.T("Deine lokalen Spielverknüpfungen.", "Your local game links.");
                InstalledPanel.Visibility = Visibility.Visible;
                return;
        }

        (string title, string subtitle, string url) = page switch
        {
            "catalog" => (L.T("Spiele", "Games"), "", string.IsNullOrEmpty(configuration.CatalogUrl) ? configuration.LibraryUrl : configuration.CatalogUrl),
            "library" => (L.T("Spiele", "Games"), "", configuration.CatalogUrl),
            "votes" => (L.T("Als nächstes", "Up next"), L.T("Welches Spiel als nächstes? Jeder hat eine Stimme, ein erneuter Klick zieht sie zurück.", "Which game next? Everyone has one vote; clicking again withdraws it."), configuration.VotesUrl),
            "suggestions" => (L.T("Spielvorschläge", "Game suggestions"), L.T("Neue Spiele für eure nächste LAN sammeln.", "Collect new games for your next LAN."), configuration.IsConfigured ? SharePointClient.CommunityListUrl(configuration, CommunityKind.Suggestions) : ""),
            "info" => (L.T("LAN-Infos", "LAN info"), L.T("Informationen und Planung für eure LAN-Party.", "Info and planning for your LAN party."), configuration.IsConfigured ? SharePointClient.CommunityListUrl(configuration, CommunityKind.Info) : ""),
            "chat" => ("Chat", L.T("Absprachen mit der Crew. Neue Nachrichten erscheinen nach wenigen Sekunden.", "Talk with the crew. New messages show up within seconds."), configuration.IsConfigured ? SharePointClient.CommunityListUrl(configuration, CommunityKind.Chat) : ""),
            "crew" => ("Crew", L.T("Alle aus der Crew und wer gerade online ist.", "Everyone in the crew and who is online right now."), configuration.IsConfigured ? SharePointClient.CommunityListUrl(configuration, CommunityKind.Presence) : ""),
            _ => ("DHN Loadout", "", "")
        };
        PageTitle.Text = title;
        PageSubtitle.Text = subtitle;
        if (page == "catalog" && workspaceAuthenticated && cachedCatalog != null) { RefreshCatalogFromCache(); keepNative = true; }
        if (string.IsNullOrWhiteSpace(url))
        {
            WebPanel.Visibility = Visibility.Visible;
            ShowWebPlaceholder(L.T("Für diesen Bereich ist noch kein Freigabelink hinterlegt.", "No shared link has been set for this section yet."));
            Status.Text = L.T("Öffne Einrichtung und hinterlege den Link.", "Open the setup and add the link.");
            return;
        }
        BrowserActions.Visibility = Visibility.Visible;
        if (keepNative) { NativePanel.Visibility = Visibility.Visible; WebPanel.Visibility = Visibility.Collapsed; }
        else { WebPanel.Visibility = Visibility.Visible; ShowWebPlaceholder(L.T("DHN-Workspace wird geladen …", "Loading DHN workspace …")); }
        try
        {
            browserInitialization ??= InitializeBrowserAsync();
            await browserInitialization;
            if (activePage != page) return;
            if (workspaceAuthenticated && workspaceClient != null && TrustedNavigation.TryHttps(Browser.CoreWebView2.Source, out var source) &&
                TrustedNavigation.TryHttps(url, out var destination) && source.IdnHost == destination.IdnHost)
            {
                await LoadNativePageAsync(url, page, nativeVersion);
                return;
            }
            if (initialSync && page == "catalog")
            {
                var sessionCookies = await Browser.CoreWebView2.CookieManager.GetCookiesAsync(url);
                if (!sessionCookies.Any(cookie => cookie.Name.Equals("FedAuth", StringComparison.OrdinalIgnoreCase)))
                { ShowLoginGate(); Status.Text = L.T("Bitte melde dich an.", "Please sign in."); return; }
            }
            pendingNativeResource = url;
            // The default community lists may have a server-generated URL different from their title.
            // Establish the Microsoft session on the existing catalogue before resolving them by title.
            string navigationUrl = page is "suggestions" or "info" or "chat" or "crew" ? (configuration.CatalogUrl.Length != 0 ? configuration.CatalogUrl : configuration.VotesUrl) : url;
            Browser.CoreWebView2.Navigate(navigationUrl);
            Status.Text = L.T("Verbinde mit dem DHN-Workspace …", "Connecting to the DHN workspace …");
        }
        catch (Exception)
        {
            browserInitialization = null;
            if (activePage == page)
            {
                if (!workspaceAuthenticated) ShowLoginGate(); else ShowWebPlaceholder(L.T("Die Verbindung zum DHN-Workspace konnte nicht gestartet werden.", "Could not connect to the DHN workspace."));
                Status.Text = L.T("WebView2 nicht verfügbar oder durch die Umgebung eingeschränkt.", "WebView2 is not available or restricted on this system.");
            }
        }
    }

    private void ShowLoginGate()
    {
        initialSync = false;
        activePage = "login";
        pendingNativeResource = null;
        nativeVersion++;
        UpdateAccountControls(false);
        WebPanel.Visibility = NativePanel.Visibility = SettingsPanel.Visibility = DownloadsPanel.Visibility = InstalledPanel.Visibility = BrowserActions.Visibility = Visibility.Collapsed;
        Browser.Visibility = Visibility.Collapsed;
        LoginBack.Visibility = Visibility.Collapsed;
        LoginPanel.Visibility = Visibility.Visible;
        RegistrationAccessGroup.Visibility = string.IsNullOrWhiteSpace(configuration.RegistrationUrl) ? Visibility.Collapsed : Visibility.Visible;
        ShowPendingRegistrationNotice();
    }

    // Microsoft answers a sign-in with an account that is not (yet) a guest with AADSTS50020 and a technical page.
    // Replace that with a short explanation on the start screen.
    private async Task CheckSignInRejectedAsync()
    {
        try
        {
            if (Browser.CoreWebView2 == null || !TrustedNavigation.TryHttps(Browser.CoreWebView2.Source, out var source) ||
                !(source.IdnHost.EndsWith("login.microsoftonline.com", StringComparison.OrdinalIgnoreCase) || source.IdnHost.EndsWith("login.live.com", StringComparison.OrdinalIgnoreCase))) return;
            string text = System.Text.Json.JsonSerializer.Deserialize<string>(await Browser.CoreWebView2.ExecuteScriptAsync("document.body ? document.body.innerText.slice(0, 6000) : ''")) ?? "";
            if (!System.Text.RegularExpressions.Regex.IsMatch(text, @"AADSTS(50020|90072|50034|500200)")) return;
            ShowLoginGate();
            Browser.CoreWebView2.Navigate("about:blank");
            ShowLoginNotice(L.T("Dein Microsoft-Konto hat noch keinen Zugang zu DHN.\n\n• Noch nicht angefragt? Klick unten auf „Zugang anfragen“.\n• Schon angefragt? Dann kommt eine Einladungsmail von Microsoft. Nimm sie an; die OneDrive-Seite, die sich dabei im Browser öffnet, kannst du schließen. Melde dich erst danach hier an und verwende dasselbe Konto.",
                "Your Microsoft account does not have access to DHN yet.\n\n• Not requested yet? Click “Request access” below.\n• Already requested? Microsoft sends you an invitation email. Accept it; you can close the OneDrive page that opens in your browser. Then sign in here with the same account."), true);
            Status.Text = L.T("Dieses Microsoft-Konto ist noch nicht freigegeben.", "This Microsoft account has not been approved yet.");
        }
        catch { }
    }

    private void ReturnToLogin_Click(object sender, RoutedEventArgs e)
    {
        if (registrationSending) { Status.Text = L.T("Die Registrierung wird gerade übertragen.", "Registration is being sent."); return; }
        ShowLoginGate();
        if (Browser.CoreWebView2 != null) Browser.CoreWebView2.Navigate("about:blank");
    }

    private void ShowWebPlaceholder(string message)
    {
        Browser.Visibility = Visibility.Collapsed;
        WebMessage.Text = message;
        WebPlaceholder.Visibility = Visibility.Visible;
    }

    private async Task InitializeBrowserAsync()
    {
        Directory.CreateDirectory(downloadDirectory);
        Directory.CreateDirectory(settingsDirectory);
        var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(settingsDirectory, "Microsoft365Profile"));
        await Browser.EnsureCoreWebView2Async(environment);
        var core = Browser.CoreWebView2;
        core.Profile.DefaultDownloadFolderPath = downloadDirectory;
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.IsWebMessageEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.NavigationStarting += (_, args) =>
        {
            if (!trustedNavigation.AllowsNavigation(args.Uri))
            {
                args.Cancel = true;
                Status.Text = L.T("Diese Navigation wurde aus Sicherheitsgründen blockiert.", "This navigation was blocked for security reasons.");
                return;
            }
            if (pendingNativeResource == null) return;
            nativeNavigationId = args.NavigationId;
            bool login = TrustedNavigation.IsSignInPage(args.Uri);
            if (login && initialSync)
            {
                args.Cancel = true;
                ShowLoginGate();
                Status.Text = L.T("Bitte melde dich an.", "Please sign in.");
                return;
            }
            if (login) { UpdateAccountControls(false); LoginPanel.Visibility = NativePanel.Visibility = Visibility.Collapsed; WebPanel.Visibility = Visibility.Visible; LoginBack.Visibility = Visibility.Visible; }
            Browser.Visibility = login ? Visibility.Visible : Visibility.Collapsed;
            WebPlaceholder.Visibility = login ? Visibility.Collapsed : Visibility.Visible;
            if (login) Status.Text = L.T("Melde dich bei Microsoft an, um auf DHN zuzugreifen.", "Sign in with Microsoft to access DHN.");
        };
        core.FrameNavigationStarting += (_, args) =>
        {
            if (!trustedNavigation.AllowsNavigation(args.Uri)) args.Cancel = true;
        };
        core.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;
            if (trustedNavigation.AllowsNavigation(args.Uri)) core.Navigate(args.Uri);
            else Status.Text = L.T("Das externe Fenster wurde blockiert. Nutze bei Bedarf den Systembrowser.", "The external window was blocked. Use your normal browser if needed.");
        };
        core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
        core.NavigationCompleted += async (_, args) =>
        {
            _ = Task.Delay(1500).ContinueWith(_ => CheckSignInRejectedAsync(), TaskScheduler.FromCurrentSynchronizationContext());
            await CheckSignInRejectedAsync(); await NativeNavigationCompletedAsync(args);
        };
        core.DownloadStarting += (_, args) =>
        {
            if (!trustedNavigation.AllowsDownload(args.DownloadOperation.Uri))
            {
                args.Cancel = true;
                Status.Text = L.T("Download aus einer nicht freigegebenen Quelle blockiert.", "Download from an unapproved source blocked.");
                return;
            }
            args.Cancel = true;
            args.Handled = true;
            Status.Text = L.T("Spiele werden direkt über den Katalog heruntergeladen.", "Games are downloaded directly from the catalog.");
        };
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (Browser.CoreWebView2 != null && Browser.Visibility == Visibility.Visible)
            Browser.CoreWebView2.Reload();
        else _ = ShowPageAsync(activePage);
    }

    private void HighlightNavigation()
    {
        foreach (var button in MenuNav.Children.OfType<Button>())
        {
            if (button.Tag as string == activePage)
                button.Background = new LinearGradientBrush(Color.FromRgb(92, 54, 158), Color.FromRgb(31, 82, 114), 10);
            else button.ClearValue(Control.BackgroundProperty);
        }
    }

    private void ChromeDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { ChromeMaximize_Click(sender, e); return; }
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
            DragMove();
        }
    }
    private void ChromeMinimize_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void ChromeMaximize_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this); else SystemCommands.MaximizeWindow(this);
    }
    private void ChromeClose_Click(object sender, RoutedEventArgs e) => Close();

    private bool HasRunningDownloads() => installingPackage || downloads.Any(item => item.IsActive);

    private async void Logout_Click(object sender, RoutedEventArgs e)
    {
        if (signingOut) return;
        if (HasRunningDownloads()) { Status.Text = L.T("Beende zuerst laufende oder pausierte Downloads.", "Finish running or paused downloads first."); return; }
        signingOut = true;
        foreach (var popup in Application.Current.Windows.OfType<DHN.Admin.AdminWindow>().ToArray()) popup.Close();
        if (Application.Current.Windows.OfType<DHN.Admin.AdminWindow>().Any()) { signingOut = false; Status.Text = L.T("Warte auf den laufenden Admin-Vorgang.", "Wait for the running admin operation."); return; }
        UpdateAccountControls(false); workspaceClient = null;
        pendingNativeResource = null;
        nativeVersion++;
        NativeContent.Children.Clear();
        try
        {
            if (Browser.CoreWebView2 != null)
            {
                Browser.CoreWebView2.Navigate("about:blank");
                await Browser.CoreWebView2.Profile.ClearBrowsingDataAsync();
            }
            Status.Text = L.T("Die Microsoft-365-Sitzung im Launcher wurde beendet.", "The Microsoft 365 session in the launcher has ended.");
        }
        catch (Exception ex) { Status.Text = L.T("Abmelden nicht vollständig möglich: ", "Could not fully sign out: ") + ex.Message; }
        finally { signingOut = false; }
        cachedCatalog = null; cachedFiles = Array.Empty<SharePointFile>(); ClearCatalogCache();
        ShowLoginGate();
    }

    private DownloadEntry? SelectedDownload => DownloadsGrid.SelectedItem as DownloadEntry;
    private void PauseDownload_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedDownload is { State: "Entpacke …" }) Status.Text = L.T("Das Spiel wird gerade entpackt. Das lässt sich nicht unterbrechen.", "The game is being unpacked. This cannot be interrupted.");
        else if (SelectedDownload is { IsActive: true } item) item.Cancellation?.Cancel();
        else Status.Text = L.T("Wähle einen laufenden Download.", "Select a running download.");
    }
    private async void ResumeDownload_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedDownload is { CanResume: true } item) await TransferAsync(item);
        else Status.Text = L.T("Dieser Download kann nicht fortgesetzt werden.", "This download cannot be resumed.");
    }
    private void CancelDownload_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedDownload is { State: "Entpacke …" }) Status.Text = L.T("Das Spiel wird gerade entpackt. Das lässt sich nicht unterbrechen.", "The game is being unpacked. This cannot be interrupted.");
        else if (SelectedDownload is { IsComplete: false } item) { item.SetState("Abgebrochen"); item.Cancellation?.Cancel(); try { SaveDownloads(); } catch (Exception ex) { Status.Text = ex.Message; } }
        else Status.Text = L.T("Wähle einen unvollständigen Download.", "Select an unfinished download.");
    }
    private void OpenDownloads_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(downloadDirectory);
            Process.Start(new ProcessStartInfo(downloadDirectory) { UseShellExecute = true });
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private void LoadInstalledGames()
    {
        try
        {
            string path = Path.Combine(settingsDirectory, "installed-games.json");
            if (File.Exists(path))
            {
                var games = JsonSerializer.Deserialize<List<InstalledGame>>(File.ReadAllText(path), WorkspaceConfiguration.Json);
                foreach (var game in games ?? new List<InstalledGame>()) installedGames.Add(game);
                return;
            }
            string legacy = Path.Combine(settingsDirectory, "linked-games.json");
            if (File.Exists(legacy))
            {
                var games = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(legacy), WorkspaceConfiguration.Json);
                foreach (var entry in games ?? new Dictionary<string, string>())
                    installedGames.Add(new InstalledGame(entry.Key, Path.GetFileNameWithoutExtension(entry.Value), entry.Value));
                SaveInstalledGames();
            }
        }
        catch (Exception ex) { Status.Text = L.T("Spielverknüpfungen konnten nicht geladen werden: ", "Game links could not be loaded: ") + ex.Message; }
    }

    private void SaveInstalledGames()
    {
        Directory.CreateDirectory(settingsDirectory);
        string path = Path.Combine(settingsDirectory, "installed-games.json");
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(installedGames, WorkspaceConfiguration.Json));
        Compat.MoveOverwrite(path + ".tmp", path);
    }

    private void AddGame_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = L.T("Windows-Anwendung (*.exe)|*.exe", "Windows application (*.exe)|*.exe"), CheckFileExists = true, Title = L.T("Installierte Spiel-EXE auswählen", "Choose installed game EXE") };
        if (dialog.ShowDialog(this) != true) return;
        if (!Path.GetExtension(dialog.FileName).Equals(".exe", StringComparison.OrdinalIgnoreCase))
        { Status.Text = L.T("Wähle eine Windows-Spielanwendung (.exe).", "Choose a Windows game executable (.exe)."); return; }
        string title = string.IsNullOrWhiteSpace(GameName.Text) ? Path.GetFileNameWithoutExtension(dialog.FileName) : GameName.Text.Trim();
        var game = new InstalledGame(Guid.NewGuid().ToString("N"), title, dialog.FileName);
        installedGames.Add(game);
        try { SaveInstalledGames(); InstalledList.SelectedItem = game; GameName.Clear(); Status.Text = L.T("Spiel verknüpft.", "Game linked."); }
        catch (Exception ex) { installedGames.Remove(game); Status.Text = ex.Message; }
    }

    private void StartGame_Click(object sender, RoutedEventArgs e)
    {
        if (InstalledList.SelectedItem is not InstalledGame game) { Status.Text = L.T("Wähle ein installiertes Spiel.", "Select an installed game."); return; }
        LaunchGame(game);
    }

    private bool writingCdKey;

    private async void LaunchGame(InstalledGame game)
    {
        if (writingCdKey) return;
        try
        {
            if (!File.Exists(game.Executable) || !Path.GetExtension(game.Executable).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            { Status.Text = L.T("Spiel-EXE fehlt. Bitte verknüpfe das Spiel erneut.", "Game EXE missing. Please link the game again."); return; }
            await EnsureCdKeyAsync(game);
            var process = Process.Start(new ProcessStartInfo(game.Executable) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(game.Executable)! });
            if (process != null) TrackGame(game, process);
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    // Enters the CD key from the catalog when this PC has none yet. The game starts either way: without a key
    // it reports that itself, and the next start asks again.
    private async Task EnsureCdKeyAsync(InstalledGame game)
    {
        if (cachedCatalog is not { } list) return;
        var item = list.Items.FirstOrDefault(entry => CatalogGameId(list.Api, entry.Id) == game.Id);
        if (item == null) return;
        string key = SharePointClient.Metadata(item, list, "DhnCdKey");
        if (key.Length == 0) return;
        writingCdKey = true;
        try
        {
            var (path, valueName) = CdKeyEntry.WithDefaults(SharePointClient.Metadata(item, list, "DhnKeyPath"), SharePointClient.Metadata(item, list, "DhnKeyName"), key, game.Executable);
            var entry = CdKeyEntry.Parse(path, valueName, key);
            if (!entry.IsMissing(game.Executable)) return;
            if (entry.Machine) Status.Text = L.T("CD-Key wird eingetragen. Bitte die Windows-Abfrage bestätigen …", "Entering the CD key. Please confirm the Windows prompt …");
            bool written = await Task.Run(() => entry.Write(game.Executable));
            Status.Text = written ? L.T("CD-Key eingetragen.", "CD key entered.")
                : L.T("CD-Key nicht eingetragen, weil die Windows-Abfrage abgelehnt wurde. Beim nächsten Start wird erneut gefragt.", "CD key not entered because the Windows prompt was declined. You will be asked again at the next start.");
        }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally { writingCdKey = false; }
    }

    private void RemoveGame_Click(object sender, RoutedEventArgs e)
    {
        if (InstalledList.SelectedItem is not InstalledGame game) return;
        int index = installedGames.IndexOf(game);
        installedGames.RemoveAt(index);
        try { SaveInstalledGames(); Status.Text = L.T("Verknüpfung entfernt.", "Link removed."); }
        catch (Exception ex) { installedGames.Insert(index, game); Status.Text = ex.Message; }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (installingPackage && !downloads.Any(item => item.IsActive || item.CanResume)) { e.Cancel = true; Status.Text = L.T("Warte auf die Prüfung oder das Entpacken des Spiels.", "Wait for the game to be checked or unpacked."); return; }
        if (!HasRunningDownloads()) { UpdatePlaytime(); SavePlaytime(); return; }
        e.Cancel = true;
        if (MessageBox.Show(L.T("Laufende Downloads pausieren? Danach kannst du Loadout schließen.", "Pause running downloads? Then you can close Loadout."), "DHN Loadout", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            foreach (var download in downloads.Where(item => item.IsActive)) download.Cancellation?.Cancel();
    }
}
