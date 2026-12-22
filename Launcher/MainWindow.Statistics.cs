using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace DHN.Launcher;

public partial class MainWindow
{
    private sealed record PlaytimeRecord(string Title, double Seconds, DateTime? LastPlayedUtc);
    private sealed record RunningGame(string Id, int ProcessId, DateTime StartedUtc, DateTime LastAccountedUtc);
    private sealed record PlaytimeData(Dictionary<string, PlaytimeRecord> Games, List<RunningGame> Sessions);
    private Dictionary<string, PlaytimeRecord> playtime = new();
    private List<RunningGame> sessions = new();
    private string PlaytimePath => Path.Combine(settingsDirectory, "playtime.json");

    private void LoadPlaytime()
    {
        try
        {
            if (File.Exists(PlaytimePath) && JsonSerializer.Deserialize<PlaytimeData>(File.ReadAllText(PlaytimePath), WorkspaceConfiguration.Json) is { } data)
            { playtime = data.Games; sessions = data.Sessions; }
            UpdatePlaytime(resuming: true);
        }
        catch { }
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        timer.Tick += (_, _) => { UpdatePlaytime(); if (activePage == "statistics") ShowStatistics(); };
        timer.Start(); Closed += (_, _) => timer.Stop();
    }

    private void TrackGame(InstalledGame game, Process process)
    {
        try
        {
            DateTime started = process.StartTime.ToUniversalTime();
            if (sessions.Any(session => session.ProcessId == process.Id && session.StartedUtc == started)) return;
            if (!playtime.TryGetValue(game.Id, out var record)) record = new PlaytimeRecord(game.Title, 0, null);
            playtime[game.Id] = record with { Title = game.Title, LastPlayedUtc = DateTime.UtcNow };
            sessions.Add(new RunningGame(game.Id, process.Id, started, DateTime.UtcNow)); SavePlaytime();
        }
        catch { /* A launcher that immediately exits cannot provide an attributable game session. */ }
        finally { process.Dispose(); }
    }

    private void UpdatePlaytime(bool resuming = false)
    {
        if (sessions.Count == 0) return;
        var now = DateTime.UtcNow;
        var next = new List<RunningGame>();
        foreach (var group in sessions.GroupBy(session => session.Id))
        {
            var valid = new List<RunningGame>();
            foreach (var session in group)
            {
                try
                {
                    using var process = Process.GetProcessById(session.ProcessId);
                    if (!process.HasExited && process.StartTime.ToUniversalTime() == session.StartedUtc) valid.Add(session);
                }
                catch { }
            }
            if (playtime.TryGetValue(group.Key, out var record))
            {
                // Multiple instances of the same game are counted once. Never infer an exit time while the launcher was closed.
                double elapsed = valid.Count != 0 ? Math.Max(0, (now - valid.Min(session => session.LastAccountedUtc)).TotalSeconds) :
                    resuming ? 0 : Math.Max(0, (now - group.Min(session => session.LastAccountedUtc)).TotalSeconds);
                playtime[group.Key] = record with { Seconds = record.Seconds + elapsed };
            }
            next.AddRange(valid.Select(session => session with { LastAccountedUtc = now }));
        }
        sessions = next; SavePlaytime();
    }

    private void SavePlaytime()
    {
        try
        {
            Directory.CreateDirectory(settingsDirectory);
            File.WriteAllText(PlaytimePath + ".tmp", JsonSerializer.Serialize(new PlaytimeData(playtime, sessions), WorkspaceConfiguration.Json));
            Compat.MoveOverwrite(PlaytimePath + ".tmp", PlaytimePath);
        }
        catch { }
    }

    private void ShowStatistics()
    {
        PageTitle.Text = L.T("Spielstatistik", "Playtime"); PageSubtitle.Text = L.T("Deine Spielzeit auf diesem PC.", "Your playtime on this PC."); NativePanel.Visibility = Visibility.Visible; NativeContent.Children.Clear();
        double total = playtime.Values.Sum(record => record.Seconds);
        var overview = AddCard(L.T("Gesamte Spielzeit", "Total playtime"), FormatPlaytime(total));
        overview.Children.Add(Label(L.T("Erfasst werden über Loadout gestartete Spielprozesse. Die Statistik bleibt auf deinem PC.", "Counts games started through Loadout. The statistics stay on your PC."), 13, Muted));
        foreach (var (id, record) in playtime.OrderByDescending(entry => entry.Value.Seconds))
            AddCard(record.Title, FormatPlaytime(record.Seconds) + (sessions.Any(session => session.Id == id) ? L.T("  ·  Läuft gerade", "  ·  Running now") : ""));
        if (playtime.Count == 0) AddCard(L.T("Noch keine Spiele gestartet", "No games started yet"));
    }

    private static string FormatPlaytime(double seconds) => L.T($"{(int)(seconds / 3600)} Std. {(int)(seconds / 60) % 60:00} Min.", $"{(int)(seconds / 3600)} h {(int)(seconds / 60) % 60:00} min");
}
