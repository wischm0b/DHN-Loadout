using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace DHN.Launcher;

// Installation overview and crew chat. Both use append-only Microsoft Lists: participants may read and
// add entries, but never change or delete them, so the author SharePoint stamps on every entry is reliable.
public partial class MainWindow
{
    private IReadOnlyList<CommunityEntry> installations = Array.Empty<CommunityEntry>();
    private readonly List<CommunityEntry> chatMessages = new();
    private DispatcherTimer? chatTimer;
    private bool chatPolling;
    private const int ChatMessageLimit = 1000;
    private DispatcherTimer? unreadTimer;
    private bool unreadChecking;
    private string ChatSeenPath => System.IO.Path.Combine(settingsDirectory, "chat-last-seen.txt");

    private int LastSeenChatId()
    {
        try { return System.IO.File.Exists(ChatSeenPath) && int.TryParse(System.IO.File.ReadAllText(ChatSeenPath).Trim(), out int id) ? id : 0; }
        catch { return 0; }
    }

    private void MarkChatSeen()
    {
        if (chatMessages.Count == 0) return;
        int newest = chatMessages[chatMessages.Count - 1].Id;
        if (newest <= LastSeenChatId()) { ChatBadge.Visibility = Visibility.Collapsed; return; }
        try { System.IO.Directory.CreateDirectory(settingsDirectory); System.IO.File.WriteAllText(ChatSeenPath, newest.ToString()); } catch { }
        ChatBadge.Visibility = Visibility.Collapsed;
    }

    // Every 30 seconds outside the chat: count messages from others that arrived since the chat was last open.
    private void StartUnreadPolling()
    {
        if (unreadTimer != null) return;
        unreadTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        unreadTimer.Tick += async (_, _) => { await CheckUnreadChatAsync(); await CheckNewVotesAsync(); await CheckUploadRequestsAsync(); };
        unreadTimer.Start();
        Closed += (_, _) => unreadTimer.Stop();
        StartNotifications();
        _ = CheckUnreadChatAsync();
        _ = CheckNewVotesAsync();
        _ = CheckUploadRequestsAsync();
    }

    private async Task CheckUnreadChatAsync()
    {
        // An open chat polls by itself, except while the window is minimized.
        if (unreadChecking || (activePage == "chat" && WindowState != WindowState.Minimized) || !workspaceAuthenticated || workspaceClient == null) return;
        unreadChecking = true;
        try
        {
            int seen = LastSeenChatId();
            myAccountId ??= await workspaceClient.ReadCurrentUserIdAsync(configuration.VotesUrl);
            var fresh = await workspaceClient.ReadEntriesAsync(CommunityUrl(CommunityKind.Chat), CommunityKind.Chat, 100, seen);
            int unread = fresh.Count(entry => entry.AuthorId != myAccountId);
            if (seen == 0 && fresh.Count != 0)
            {
                // First start: treat existing history as read instead of showing a large number.
                System.IO.Directory.CreateDirectory(settingsDirectory);
                System.IO.File.WriteAllText(ChatSeenPath, fresh.Max(entry => entry.Id).ToString());
                unread = 0;
            }
            NotifyChatMessages(fresh);
            if (activePage == "chat") return;
            ChatBadgeText.Text = unread > 99 ? "99+" : unread.ToString();
            ChatBadge.Visibility = unread > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch { /* The badge is optional; the chat page shows connection problems. */ }
        finally { unreadChecking = false; }
    }

    private IReadOnlyDictionary<int, string> crewNames = new Dictionary<int, string>();

    // The participant name the admin gave this account, otherwise the Microsoft account name.
    private string Who(CommunityEntry entry) => crewNames.TryGetValue(entry.AuthorId, out var name) ? name : entry.AuthorName;

    private async Task LoadCrewNamesAsync(SharePointClient client)
    {
        try { crewNames = await client.ReadNamesAsync(configuration); }
        catch { /* Names are cosmetic; keep the previous ones. */ }
    }

    private string CommunityUrl(CommunityKind kind) => SharePointClient.CommunityListUrl(configuration, kind);

    // Reporting is best effort: a missing list or a slow connection must never block an installation.
    private async void ReportInstallation(string gameId, string title, string version, string source)
    {
        if (!workspaceAuthenticated || workspaceClient == null) return;
        try
        {
            await workspaceClient.AddEntryAsync(CommunityUrl(CommunityKind.Installations), CommunityKind.Installations, title,
                new Dictionary<string, string> { ["DhnGameId"] = gameId, ["DhnVersion"] = version, ["DhnSource"] = source });
            await LoadInstallationsAsync(workspaceClient);
            if (activePage == "catalog") RefreshCatalogFromCache();
        }
        catch { /* The overview is optional until the admin has set up the list. */ }
    }

    private async Task LoadInstallationsAsync(SharePointClient client)
    {
        try
        {
            // Newest report per person and game wins.
            installations = (await client.ReadEntriesAsync(CommunityUrl(CommunityKind.Installations), CommunityKind.Installations, 500))
                .Where(entry => entry.AuthorId != 0 && entry.GameId.Length != 0)
                .GroupBy(entry => (entry.AuthorId, entry.GameId)).Select(group => group.MaxBy(entry => entry.Id)!).ToArray();
        }
        catch { installations = Array.Empty<CommunityEntry>(); }
    }

    // A discreet info symbol in the lower right corner of the cover; the details appear on hover.
    private void AddInstallationSummary(Panel card, string gameId, string catalogVersion)
    {
        var owners = installations.Where(entry => entry.GameId == gameId).OrderBy(entry => Who(entry), StringComparer.CurrentCultureIgnoreCase).ToArray();
        if (owners.Length == 0 || card.Children.Count == 0 || card.Children[0] is not Grid hero) return;
        var tip = new StackPanel { MaxWidth = 380 };
        tip.Children.Add(new TextBlock { Text = L.T($"Installiert bei {owners.Length} {(owners.Length == 1 ? "Person" : "Personen")}", $"Installed by {owners.Length} {(owners.Length == 1 ? "person" : "people")}"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        foreach (var entry in owners)
            tip.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Text = $"{Who(entry)} · {(entry.Version.Length == 0 ? L.T("ohne Version", "no version") : entry.Version)}{(catalogVersion.Length != 0 && entry.Version != catalogVersion ? L.T(" (veraltet)", " (outdated)") : "")} · {entry.Source} · {entry.CreatedUtc.ToLocalTime():dd.MM.yyyy}" });
        var icon = new Border
        {
            Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Margin = new Thickness(8), Cursor = Cursors.Help,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Background = new SolidColorBrush(Color.FromArgb(190, 15, 24, 35)), BorderBrush = new SolidColorBrush(Color.FromArgb(120, 155, 128, 248)), BorderThickness = new Thickness(1),
            Child = new TextBlock { Text = "\uE946", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13, Foreground = Accent, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            ToolTip = tip
        };
        ToolTipService.SetShowDuration(icon, 60000); ToolTipService.SetInitialShowDelay(icon, 150);
        hero.Children.Add(icon);
    }

    private static string FirstName(string name) => name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? name;

    private async Task LoadChatAsync(SharePointClient client, int version)
    {
        IReadOnlyList<CommunityEntry> entries;
        await LoadCrewNamesAsync(client);
        try { entries = await client.ReadEntriesAsync(CommunityUrl(CommunityKind.Chat), CommunityKind.Chat, 150); }
        catch (SharePointRequestException ex) when (ex.StatusCode is 400 or 404)
        {
            if (version != nativeVersion) return;
            NativeContent.Children.Clear();
            AddCard(L.T("Chat noch nicht eingerichtet", "Chat not set up yet"), L.T("Der Admin richtet ihn einmalig im Admin-Bereich unter Spielvorschläge → Zugriff synchronisieren ein.", "The admin sets it up once under Admin → Game suggestions → Sync access."));
            return;
        }
        if (version != nativeVersion) return;
        chatMessages.Clear();
        chatMessages.AddRange(entries.OrderBy(entry => entry.Id));
        ShowChat();
        MarkChatSeen();
        StartChatPolling();
    }

    private void StartChatPolling()
    {
        if (chatTimer != null) return;
        chatTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        chatTimer.Tick += async (_, _) => await PollChatAsync();
        chatTimer.Start();
        Closed += (_, _) => chatTimer.Stop();
    }

    private async Task PollChatAsync()
    {
        if (chatPolling || activePage != "chat" || !workspaceAuthenticated || workspaceClient == null || WindowState == WindowState.Minimized) return;
        chatPolling = true;
        try
        {
            int last = chatMessages.Count == 0 ? 0 : chatMessages[^1].Id;
            var fresh = await workspaceClient.ReadEntriesAsync(CommunityUrl(CommunityKind.Chat), CommunityKind.Chat, 100, last);
            if (fresh.Count != 0 && activePage == "chat")
            {
                myAccountId ??= await workspaceClient.ReadCurrentUserIdAsync(configuration.VotesUrl);
                if (activePage != "chat") return;
                NotifyChatMessages(fresh);
                chatMessages.AddRange(fresh.OrderBy(entry => entry.Id));
                RenderChatMessages();
                MarkChatSeen();
            }
        }
        catch { /* Polling retries silently; the status bar shows real connection problems. */ }
        finally { chatPolling = false; }
    }

    private StackPanel? chatList;

    private void ShowChat()
    {
        NativeContent.Children.Clear();
        var compose = AddCard(L.T("Nachricht an die Crew", "Message to the crew"));
        var input = new TextBox { AcceptsReturn = false, MaxLength = ChatMessageLimit, Margin = new Thickness(0, 10, 0, 0), ToolTip = L.T("Enter sendet die Nachricht.", "Enter sends the message.") };
        compose.Children.Add(input);
        var send = Action(L.T("SENDEN", "SEND"));
        compose.Children.Add(send);
        async Task SendAsync()
        {
            string text = input.Text.Trim();
            if (text.Length == 0 || workspaceClient == null) return;
            send.IsEnabled = input.IsEnabled = false;
            try
            {
                await workspaceClient.AddEntryAsync(CommunityUrl(CommunityKind.Chat), CommunityKind.Chat, "Nachricht", new Dictionary<string, string> { ["DhnDescription"] = text });
                input.Clear();
                await PollChatAsync();
            }
            catch (Exception ex) { Status.Text = L.T("Nachricht konnte nicht gesendet werden: ", "Message could not be sent: ") + ex.Message; }
            finally { send.IsEnabled = input.IsEnabled = true; input.Focus(); }
        }
        send.Click += async (_, _) => await SendAsync();
        input.KeyDown += async (_, args) => { if (args.Key == Key.Enter) { args.Handled = true; await SendAsync(); } };
        chatList = new StackPanel();
        NativeContent.Children.Add(chatList);
        RenderChatMessages();
        input.Focus();
    }

    private void RenderChatMessages()
    {
        if (chatList == null) return;
        var admin = adminIdentityTask is { Status: TaskStatus.RanToCompletion } task ? task.Result : null;
        chatList.Children.Clear();
        if (chatMessages.Count == 0) { chatList.Children.Add(Label(L.T("Noch keine Nachrichten. Schreib die erste!", "No messages yet. Write the first one!"), 15, Muted)); return; }
        // Newest first, so new messages appear directly below the input box.
        foreach (var message in chatMessages.AsEnumerable().Reverse())
        {
            var card = new StackPanel();
            var header = new DockPanel { LastChildFill = true };
            if (admin != null)
            {
                var remove = new Button { Content = L.T("Löschen", "Delete"), Style = (Style)FindResource("Secondary"), Padding = new Thickness(10, 4, 10, 4), FontSize = 11 };
                remove.Click += async (_, _) =>
                {
                    if (MessageBox.Show(L.T("Diese Nachricht in den Papierkorb verschieben?", "Move this message to the recycle bin?"), "DHN Loadout", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes || workspaceClient == null) return;
                    try { await workspaceClient.RecycleEntryAsync(CommunityUrl(CommunityKind.Chat), message.Id); chatMessages.Remove(message); RenderChatMessages(); }
                    catch (Exception ex) { Status.Text = ex.Message; }
                };
                DockPanel.SetDock(remove, Dock.Right); header.Children.Add(remove);
            }
            header.Children.Add(Label($"{Who(message)}  ·  {message.CreatedUtc.ToLocalTime():dd.MM. HH:mm}", 12, Accent, true));
            card.Children.Add(header);
            var body = Label(message.Text, 15); body.Margin = new Thickness(0, 5, 0, 0); card.Children.Add(body);
            chatList.Children.Add(new Border { Background = CardBackground, CornerRadius = new CornerRadius(16), Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 0, 0, 8), Child = card });
        }
    }
}
