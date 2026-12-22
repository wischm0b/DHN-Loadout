using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace DHN.Launcher;

// Crew list with online status. Every open launcher adds a short "online" entry to DHN-Online every two minutes
// (and "offline" when it closes). Someone counts as online while their newest entry is "online" and at most five
// minutes older than the newest entry in the list, so the PCs' clocks don't matter. Guests can only add entries,
// never change or delete them; the admin can clear old ones.
public partial class MainWindow
{
    private static readonly TimeSpan PresenceInterval = TimeSpan.FromMinutes(2), PresenceTimeout = TimeSpan.FromMinutes(5);
    private DispatcherTimer? presenceTimer;
    private IReadOnlyList<CommunityEntry> presence = Array.Empty<CommunityEntry>();
    private bool presenceAvailable = true;

    private void StartPresence()
    {
        if (presenceTimer != null) return;
        presenceTimer = new DispatcherTimer { Interval = PresenceInterval };
        presenceTimer.Tick += async (_, _) => { await SendPresenceAsync("online"); await LoadPresenceAsync(); };
        presenceTimer.Start();
        Closing += (_, args) => { if (!args.Cancel) { presenceTimer.Stop(); _ = SendPresenceAsync("offline"); } };
        _ = FirstPresenceAsync();
        async Task FirstPresenceAsync() { await SendPresenceAsync("online"); await LoadPresenceAsync(); }
    }

    private string CurrentlyPlaying()
    {
        try { UpdatePlaytime(); } catch { }
        var running = sessions.FirstOrDefault();
        return running != null && playtime.TryGetValue(running.Id, out var record) ? record.Title : "";
    }

    private async Task SendPresenceAsync(string state)
    {
        if (!presenceAvailable || !workspaceAuthenticated || workspaceClient == null) return;
        try
        {
            string game = state == "online" ? CurrentlyPlaying() : "";
            await workspaceClient.AddEntryAsync(CommunityUrl(CommunityKind.Presence), CommunityKind.Presence, state,
                new Dictionary<string, string> { ["DhnGameId"] = game.Length > 200 ? game.Substring(0, 200) : game });
        }
        catch (Exception ex) when (ex is SharePointRequestException { } request && request.Message.Contains("404")) { presenceAvailable = false; }
        catch { /* Presence is optional until the admin has synced access. */ }
    }

    private async Task LoadPresenceAsync(SharePointClient? client = null)
    {
        client ??= workspaceAuthenticated ? workspaceClient : null;
        if (client == null) return;
        try { presence = await client.ReadEntriesAsync(CommunityUrl(CommunityKind.Presence), CommunityKind.Presence, 500); presenceAvailable = true; }
        catch (SharePointRequestException) { presence = Array.Empty<CommunityEntry>(); presenceAvailable = false; }
        catch { }
        UpdateCrewBadge();
        if (activePage == "crew") ShowCrew();
    }

    private sealed record CrewMember(int Id, string Name, bool Online, string Playing, DateTime? LastSeenUtc);

    private IReadOnlyList<CrewMember> CrewMembers()
    {
        var newestEntry = presence.Count == 0 ? DateTime.MinValue : presence.Max(entry => entry.CreatedUtc);
        var latest = presence.Where(entry => entry.AuthorId != 0).GroupBy(entry => entry.AuthorId).ToDictionary(group => group.Key, group => group.MaxBy(entry => entry.Id)!);
        var ids = crewNames.Keys.Concat(latest.Keys).Distinct();
        return ids.Select(id =>
        {
            latest.TryGetValue(id, out var last);
            bool online = last != null && last.Title == "online" && newestEntry - last.CreatedUtc <= PresenceTimeout;
            string name = crewNames.TryGetValue(id, out var crew) ? crew : last?.AuthorName ?? "?";
            return new CrewMember(id, name, online, online ? last!.GameId : "", last?.CreatedUtc);
        }).OrderByDescending(member => member.Online).ThenBy(member => member.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private void UpdateCrewBadge()
    {
        int online = CrewMembers().Count(member => member.Online);
        CrewBadgeText.Text = online.ToString();
        CrewBadge.Visibility = online > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task LoadCrewAsync(SharePointClient client)
    {
        await LoadCrewNamesAsync(client);
        myAccountId ??= await client.ReadCurrentUserIdAsync(configuration.VotesUrl);
        await LoadPresenceAsync(client);
        ShowCrew();
    }

    private void ShowCrew()
    {
        NativeContent.Children.Clear(); NativePanel.Visibility = Visibility.Visible;
        var members = CrewMembers();
        if (!presenceAvailable)
        {
            AddCard(L.T("Online-Status noch nicht eingerichtet", "Online status not set up yet"), L.T("Der Admin muss einmal unter Spielvorschläge auf „Zugriff synchronisieren“ klicken.", "The admin needs to click “Sync access” under Game suggestions once."));
        }
        if (members.Count == 0) { AddCard(L.T("Noch niemand da", "Nobody here yet"), L.T("Sobald die Crew-Namen eingerichtet sind, erscheinen hier alle.", "Everyone shows up here once the crew names are set up.")); return; }
        int online = members.Count(member => member.Online);
        var list = new StackPanel();
        list.Children.Add(Label(L.T($"{online} von {members.Count} online", $"{online} of {members.Count} online"), 13, Muted, true));
        foreach (var member in members)
        {
            var row = new DockPanel { Margin = new Thickness(0, 12, 0, 0), LastChildFill = true };
            var dot = new Ellipse { Width = 11, Height = 11, Margin = new Thickness(2, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center,
                Fill = member.Online ? new SolidColorBrush(Color.FromRgb(0x3D, 0xD6, 0x8C)) : new SolidColorBrush(Color.FromRgb(0x4A, 0x48, 0x66)) };
            DockPanel.SetDock(dot, Dock.Left); row.Children.Add(dot);
            string status = member.Online
                ? member.Playing.Length != 0 ? L.T($"online · spielt {member.Playing}", $"online · playing {member.Playing}") : "online"
                : member.LastSeenUtc is { } seen ? L.T($"zuletzt online {seen.ToLocalTime():dd.MM. HH:mm}", $"last online {seen.ToLocalTime():dd.MM. HH:mm}") : L.T("noch nicht online gewesen", "not online yet");
            var state = Label(status, 13, member.Online ? Accent : Muted); state.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(state, Dock.Right); row.Children.Add(state);
            var name = Label(member.Name + (member.Id == myAccountId ? L.T("  (du)", "  (you)") : ""), 16, member.Online ? null : Muted, member.Online);
            name.VerticalAlignment = VerticalAlignment.Center; row.Children.Add(name);
            list.Children.Add(row);
        }
        NativeContent.Children.Add(new Border { Background = CardBackground, CornerRadius = new CornerRadius(22), Padding = new Thickness(22, 18, 22, 22), MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Left, Child = list });
    }
}
