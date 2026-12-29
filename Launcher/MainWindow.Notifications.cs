using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Forms = System.Windows.Forms;

namespace DHN.Launcher;

// Windows notifications for new chat messages and votes from others. They come from the tray icon, which
// Windows 10/11 shows as a normal notification without installing or registering anything. Nothing pops up
// while a launcher window is in the foreground, and nothing arrives while the launcher is closed.
public partial class MainWindow
{
    private Forms.NotifyIcon? trayIcon;
    private string notificationPage = "";
    private int lastNotifiedChatId;
    private int? lastVoteId;
    private bool votesChecking;
    private bool notifyChat = true, notifyVotes = true;
    private string NotificationSettingsPath => Path.Combine(settingsDirectory, "notifications-off.txt");

    private static bool LauncherInForeground => Application.Current.Windows.OfType<Window>().Any(window => window.IsActive);

    private void StartNotifications()
    {
        if (trayIcon != null) return;
        try
        {
            if (File.Exists(NotificationSettingsPath))
            {
                var off = File.ReadAllLines(NotificationSettingsPath);
                notifyChat = !off.Contains("chat"); notifyVotes = !off.Contains("votes");
            }
        }
        catch { }
        try
        {
            var icon = LoadTrayIcon();
            trayIcon = new Forms.NotifyIcon { Icon = icon, Text = "DHN Loadout", Visible = true };
            trayIcon.MouseClick += (_, _) => BringToFront();
            trayIcon.BalloonTipClicked += async (_, _) =>
            {
                BringToFront();
                if (notificationPage.Length != 0 && workspaceAuthenticated && activePage != notificationPage) await ShowPageAsync(notificationPage);
            };
            // Without this the icon stays in the tray until the mouse moves over it.
            Closed += (_, _) => { trayIcon.Visible = false; trayIcon.Dispose(); icon.Dispose(); };
        }
        catch { /* Notifications are optional; the badges still work. */ }
    }

    private static System.Drawing.Icon LoadTrayIcon()
    {
        try
        {
            using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/DHN-C-Window.ico")).Stream;
            return new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
        }
        catch { return (System.Drawing.Icon)System.Drawing.SystemIcons.Application.Clone(); }
    }

    private void BringToFront()
    {
        if (WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(this);
        Activate();
    }

    private void Notify(string page, string title, string text)
    {
        if (trayIcon == null) return;
        notificationPage = page;
        // Windows allows 63 characters for the title and 255 for the text.
        try { trayIcon.ShowBalloonTip(10000, Shorten(title, 63), Shorten(text, 240), Forms.ToolTipIcon.None); } catch { }
    }

    private static string Shorten(string text, int length)
    {
        text = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0) return " ";
        if (text.Length <= length) return text;
        int cut = length - 1;
        if (char.IsHighSurrogate(text[cut - 1])) cut--; // Do not split an emoji.
        return text.Substring(0, cut) + "…";
    }

    // Every message is announced at most once, no matter which of the two chat timers finds it.
    private void NotifyChatMessages(IEnumerable<CommunityEntry> entries)
    {
        int known = Math.Max(lastNotifiedChatId, LastSeenChatId());
        var fresh = entries.Where(entry => entry.Id > known).OrderBy(entry => entry.Id).ToArray();
        if (fresh.Length == 0) return;
        lastNotifiedChatId = fresh[fresh.Length - 1].Id;
        var others = fresh.Where(entry => entry.AuthorId != myAccountId).ToArray();
        if (!notifyChat || others.Length == 0 || LauncherInForeground) return;
        var newest = others[others.Length - 1];
        if (others.Length == 1) Notify("chat", Who(newest), newest.Text);
        else Notify("chat", L.T($"{others.Length} neue Chatnachrichten", $"{others.Length} new chat messages"), $"{Who(newest)}: {newest.Text}");
    }

    // The first check only remembers the newest vote, so nobody is told about votes from before the start.
    private async Task CheckNewVotesAsync()
    {
        if (votesChecking || !workspaceAuthenticated || workspaceClient == null) return;
        votesChecking = true;
        try
        {
            var client = workspaceClient;
            string url = CommunityUrl(CommunityKind.Votes);
            if (lastVoteId is not int last)
            {
                lastVoteId = (await client.ReadEntriesAsync(url, CommunityKind.Votes, 1)).FirstOrDefault()?.Id ?? 0;
                return;
            }
            var fresh = await client.ReadEntriesAsync(url, CommunityKind.Votes, 100, last);
            if (fresh.Count == 0) return;
            myAccountId ??= await client.ReadCurrentUserIdAsync(configuration.VotesUrl);
            lastVoteId = fresh.Max(entry => entry.Id);
            if (activePage == "votes" && !votePending)
            {
                int version = nativeVersion;
                await LoadVotesAsync(client, version);
                if (version == nativeVersion && activePage == "votes") ShowVotes();
            }
            // Only the newest choice per person counts; withdrawn votes are not announced.
            var others = SharePointClient.CurrentVotes(fresh).Values.Where(entry => entry.AuthorId != myAccountId).OrderBy(entry => entry.Id).ToArray();
            if (!notifyVotes || others.Length == 0 || LauncherInForeground) return;
            if (others.Length == 1) Notify("votes", L.T("Neue Stimme", "New vote"), L.T($"{Who(others[0])} stimmt für {others[0].Title}", $"{Who(others[0])} voted for {others[0].Title}"));
            else Notify("votes", L.T($"{others.Length} neue Stimmen", $"{others.Length} new votes"), string.Join(", ", others.Select(entry => $"{Who(entry)}: {entry.Title}")));
        }
        catch { /* The next check tries again. */ }
        finally { votesChecking = false; }
    }

    private void NotificationSettings_Click(object sender, MouseButtonEventArgs e)
    {
        StartNotifications();
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };
        void Add(string text, Action click)
        {
            var item = new MenuItem { Header = text };
            item.Click += (_, _) => click();
            menu.Items.Add(item);
        }
        Add((notifyChat ? "✓  " : "✗  ") + L.T("Chatnachrichten", "Chat messages"), () => { notifyChat = !notifyChat; SaveNotificationSettings(); });
        Add((notifyVotes ? "✓  " : "✗  ") + L.T("Abstimmungen", "Votes"), () => { notifyVotes = !notifyVotes; SaveNotificationSettings(); });
        Add(L.T("Test anzeigen", "Show a test"), () => Notify("", "DHN Loadout", L.T("So sehen Benachrichtigungen aus.", "This is what notifications look like.")));
        menu.IsOpen = true;
    }

    private void SaveNotificationSettings()
    {
        try
        {
            Directory.CreateDirectory(settingsDirectory);
            File.WriteAllLines(NotificationSettingsPath, new[] { notifyChat ? "" : "chat", notifyVotes ? "" : "votes" });
            Status.Text = L.T($"Benachrichtigungen: Chat {(notifyChat ? "an" : "aus")}, Abstimmungen {(notifyVotes ? "an" : "aus")}.",
                $"Notifications: chat {(notifyChat ? "on" : "off")}, votes {(notifyVotes ? "on" : "off")}.");
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }
}
