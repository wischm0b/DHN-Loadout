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
        try
        {
            // Up to 2000 entries (several hours with a full crew), newest first, in pages of 500.
            var all = new List<CommunityEntry>();
            for (int page = 0; page < 4; page++)
            {
                var chunk = await client.ReadEntriesAsync(CommunityUrl(CommunityKind.Presence), CommunityKind.Presence, 500, beforeId: all.Count == 0 ? 0 : all.Min(entry => entry.Id));
                all.AddRange(chunk);
                if (chunk.Count < 500) break;
            }
            presence = all; presenceAvailable = true;
        }
        catch (SharePointRequestException ex) when (ex.StatusCode is 400 or 404) { presence = Array.Empty<CommunityEntry>(); presenceAvailable = false; }
        catch { /* A short connection problem keeps the last known state. */ }
        RememberLastSeen();
        UpdateCrewBadge();
        if (activePage == "crew") ShowCrew();
    }

    private sealed record CrewMember(int Id, string Name, bool Online, string Playing, DateTime? LastSeenUtc);

    // Only the newest 500 status entries are read (about two hours with a full crew), so "last online" is kept locally
    // as well; otherwise someone who was online this morning would show up as never seen.
    private Dictionary<int, DateTime>? lastSeen;
    private string LastSeenPath => System.IO.Path.Combine(settingsDirectory, "crew-last-seen.json");
    private Dictionary<int, DateTime> LastSeen
    {
        get
        {
            if (lastSeen != null) return lastSeen;
            try { lastSeen = System.IO.File.Exists(LastSeenPath) ? System.Text.Json.JsonSerializer.Deserialize<Dictionary<int, DateTime>>(System.IO.File.ReadAllText(LastSeenPath)) ?? new() : new(); }
            catch { lastSeen = new(); }
            return lastSeen;
        }
    }

    private void RememberLastSeen()
    {
        bool changed = false;
        foreach (var group in presence.Where(entry => entry.AuthorId != 0).GroupBy(entry => entry.AuthorId))
        {
            var newest = group.Max(entry => entry.CreatedUtc);
            if (!LastSeen.TryGetValue(group.Key, out var known) || newest > known) { LastSeen[group.Key] = newest; changed = true; }
        }
        if (!changed) return;
        try { System.IO.Directory.CreateDirectory(settingsDirectory); System.IO.File.WriteAllText(LastSeenPath, System.Text.Json.JsonSerializer.Serialize(LastSeen)); } catch { }
    }

    private IReadOnlyList<CrewMember> CrewMembers()
    {
        var newestEntry = presence.Count == 0 ? DateTime.MinValue : presence.Max(entry => entry.CreatedUtc);
        var latest = presence.Where(entry => entry.AuthorId != 0).GroupBy(entry => entry.AuthorId).ToDictionary(group => group.Key, group => group.MaxBy(entry => entry.Id)!);
        // The crew is everyone with a crew name; status entries of removed accounts are ignored.
        return crewNames.Select(pair =>
        {
            latest.TryGetValue(pair.Key, out var last);
            bool online = last != null && last.Title == "online" && newestEntry - last.CreatedUtc <= PresenceTimeout;
            DateTime? seen = LastSeen.TryGetValue(pair.Key, out var stored) ? stored : last?.CreatedUtc;
            return new CrewMember(pair.Key, pair.Value, online, online ? last!.GameId : "", seen);
        }).OrderByDescending(member => member.Online).ThenByDescending(member => member.LastSeenUtc ?? DateTime.MinValue)
          .ThenBy(member => member.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private void UpdateCrewBadge()
    {
        int online = CrewMembers().Count(member => member.Online);
        CrewBadgeText.Text = online.ToString();
        CrewBadge.Visibility = online > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task LoadCrewAsync(SharePointClient client, int version)
    {
        await LoadCrewNamesAsync(client);
        myAccountId ??= await client.ReadCurrentUserIdAsync(configuration.VotesUrl);
        await LoadPresenceAsync(client);
        if (version == nativeVersion) ShowCrew();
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
        NativeContent.Children.Add(Label(L.T($"{online} von {members.Count} online", $"{online} of {members.Count} online"), 15, Accent, true));
        var tiles = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        var green = new SolidColorBrush(Color.FromRgb(0x3D, 0xD6, 0x8C)); var grey = new SolidColorBrush(Color.FromRgb(0x4A, 0x48, 0x66));
        foreach (var member in members)
        {
            string initial = member.Name.Length == 0 ? "?" : member.Name.Substring(0, 1).ToUpperInvariant();
            var avatar = new Grid { Width = 52, Height = 52, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center };
            avatar.Children.Add(new Ellipse { Fill = member.Online ? new LinearGradientBrush(Color.FromRgb(0x69, 0x45, 0xD4), Color.FromRgb(0x24, 0x7C, 0xA5), 45) : new SolidColorBrush(Color.FromRgb(0x2A, 0x29, 0x44)) });
            avatar.Children.Add(new TextBlock { Text = initial, FontSize = 22, FontWeight = FontWeights.Bold, Foreground = member.Online ? Brushes.White : Muted, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
            avatar.Children.Add(new Ellipse { Width = 15, Height = 15, Fill = member.Online ? green : grey, Stroke = new SolidColorBrush(Color.FromRgb(22, 23, 42)), StrokeThickness = 3, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom });
            string status = member.Online
                ? member.Playing.Length != 0 ? L.T($"spielt {member.Playing}", $"playing {member.Playing}") : "online"
                : member.LastSeenUtc is { } seen ? L.T($"zuletzt online {seen.ToLocalTime():dd.MM. HH:mm}", $"last online {seen.ToLocalTime():dd.MM. HH:mm}")
                : L.T("noch kein Online-Status (Launcher ab 0.15 nötig)", "no online status yet (needs launcher 0.15+)");
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var name = Label(member.Name + (member.Id == myAccountId ? L.T(" (du)", " (you)") : ""), 17, member.Online ? null : Muted, true); name.TextTrimming = TextTrimming.CharacterEllipsis;
            var state = Label(status, 13, member.Online ? Accent : Muted); state.TextWrapping = TextWrapping.Wrap; state.Margin = new Thickness(0, 3, 0, 0);
            text.Children.Add(name); text.Children.Add(state);
            var row = new DockPanel(); DockPanel.SetDock(avatar, Dock.Left); row.Children.Add(avatar); row.Children.Add(text);
            tiles.Children.Add(new Border { Width = 300, MinHeight = 88, Margin = new Thickness(0, 0, 12, 12), Padding = new Thickness(16, 14, 16, 14), CornerRadius = new CornerRadius(20), Background = CardBackground,
                BorderBrush = member.Online ? new SolidColorBrush(Color.FromArgb(160, 61, 214, 140)) : new SolidColorBrush(Color.FromRgb(0x2A, 0x29, 0x44)), BorderThickness = new Thickness(1), Child = row });
        }
        NativeContent.Children.Add(tiles);
    }
}
