using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DHN.Launcher;

// "Level 55" on the CoD 4 tile: one click unlocks the player's own multiplayer profile. Without a profile, or while
// the game runs, the request is remembered and carried out as soon as the game has been closed.
public partial class MainWindow
{
    private DispatcherTimer? cod4Timer;
    private bool unlockingCod4;
    private string Cod4RequestPath => Path.Combine(settingsDirectory, "cod4-unlock-pending.txt");

    private Button Cod4Button(InstalledGame game)
    {
        var button = Action(File.Exists(Cod4RequestPath) ? L.T("Level 55 vorgemerkt", "Level 55 scheduled") : L.T("Level 55 freischalten", "Unlock level 55"));
        button.ToolTip = L.T("Schaltet in deinem CoD-4-Profil Level 55 und alle Waffen, Aufsätze, Perks und eigenen Klassen frei. Das alte Profil bleibt als mpdata_backup erhalten.",
            "Unlocks level 55 and all weapons, attachments, perks and custom classes in your CoD 4 profile. The old profile is kept as mpdata_backup.");
        button.Click += (_, _) => RequestCod4Unlock(game);
        return button;
    }

    private void RequestCod4Unlock(InstalledGame game)
    {
        if (unlockingCod4) return;
        try
        {
            bool running = Cod4Running();
            if (!running && Cod4Profile.Find(Path.GetDirectoryName(game.Executable)!) is { } profile) { UnlockCod4(game.Executable, profile); return; }
            Directory.CreateDirectory(settingsDirectory);
            File.WriteAllText(Cod4RequestPath, game.Executable);
            WatchCod4();
            RefreshCatalogFromCache();
            if (running)
                MessageBox.Show(this, L.T("CoD 4 läuft noch. Sobald du das Spiel beendest, wird Level 55 freigeschaltet.", "CoD 4 is still running. Level 55 will be unlocked as soon as you close the game."), "DHN Loadout", MessageBoxButton.OK, MessageBoxImage.Information);
            else if (MessageBox.Show(this, L.T("Du hast in CoD 4 noch kein Mehrspielerprofil.\n\nLege im Spiel ein Profil an, starte kurz ein eigenes LAN-Spiel ohne Mod und beende CoD 4 wieder. Den Rest erledigt der Launcher.\n\nCoD 4 jetzt starten?",
                "You have no CoD 4 multiplayer profile yet.\n\nCreate a profile in the game, briefly start your own LAN match without a mod and close CoD 4 again. The launcher does the rest.\n\nStart CoD 4 now?"), "DHN Loadout", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                LaunchGame(game);
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    // Continues a remembered request, also after a restart of the launcher.
    private void WatchCod4()
    {
        if (!File.Exists(Cod4RequestPath)) return;
        if (cod4Timer == null)
        {
            cod4Timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            cod4Timer.Tick += (_, _) => CheckCod4Request();
            Closed += (_, _) => cod4Timer.Stop();
        }
        cod4Timer.Start();
    }

    private void CheckCod4Request()
    {
        if (unlockingCod4 || Cod4Running()) return;
        try
        {
            if (!File.Exists(Cod4RequestPath)) { cod4Timer?.Stop(); return; }
            string executable = File.ReadAllText(Cod4RequestPath);
            if (!Cod4Profile.IsCod4(executable)) { EndCod4Request(); return; }
            if (Cod4Profile.Find(Path.GetDirectoryName(executable)!) is { } profile) UnlockCod4(executable, profile);
        }
        catch (Exception ex) { cod4Timer?.Stop(); Status.Text = ex.Message; }
    }

    private void UnlockCod4(string executable, string profile)
    {
        unlockingCod4 = true;
        try
        {
            EndCod4Request();
            var keys = Cod4Profile.RegistryKeys().ToList();
            string catalogKey = Cod4CatalogKey(executable);
            if (catalogKey.Length != 0) keys.Add(catalogKey);
            bool changed;
            while (true)
            {
                try { changed = Cod4Profile.Unlock(profile, keys); break; }
                catch (Cod4KeyException)
                {
                    if (AskCod4Key() is not { } entered) { Status.Text = L.T("Level 55 wurde nicht freigeschaltet.", "Level 55 was not unlocked."); return; }
                    keys.Add(entered);
                }
            }
            string name = Path.GetFileName(Path.GetDirectoryName(profile)!);
            Status.Text = changed ? L.T($"CoD 4: Level 55 für „{name}“ freigeschaltet.", $"CoD 4: level 55 unlocked for \"{name}\".")
                : L.T($"CoD 4: „{name}“ hat schon alles freigeschaltet.", $"CoD 4: \"{name}\" already has everything unlocked.");
            MessageBox.Show(this, Status.Text, "DHN Loadout", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            Status.Text = ex.Message;
            MessageBox.Show(this, ex.Message, "DHN Loadout", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { unlockingCod4 = false; }
    }

    private void EndCod4Request()
    {
        cod4Timer?.Stop();
        if (!File.Exists(Cod4RequestPath)) return;
        File.Delete(Cod4RequestPath);
        RefreshCatalogFromCache();
    }

    private string Cod4CatalogKey(string executable)
    {
        if (cachedCatalog is not { } list || installedGames.FirstOrDefault(game => game.Executable == executable) is not { } installed) return "";
        var item = list.Items.FirstOrDefault(entry => CatalogGameId(list.Api, entry.Id) == installed.Id);
        return item == null ? "" : SharePointClient.Metadata(item, list, "DhnCdKey");
    }

    private static bool Cod4Running()
    {
        var processes = Process.GetProcessesByName("iw3mp");
        foreach (var process in processes) process.Dispose();
        return processes.Length != 0;
    }

    // Only needed when neither the registry nor the catalog has the key this profile was created with.
    private string? AskCod4Key()
    {
        var box = new TextBox { MaxLength = 40 };
        var ok = Action(L.T("Freischalten", "Unlock")); ok.IsDefault = true;
        var content = new StackPanel { Margin = new Thickness(20) };
        content.Children.Add(Label(L.T("Der Launcher hat keinen CD-Key gefunden, der zu deinem CoD-4-Profil passt. Gib den Key ein, mit dem du das Profil angelegt hast. Er bleibt auf diesem PC und wird nicht gespeichert.",
            "The launcher found no CD key that matches your CoD 4 profile. Enter the key you created the profile with. It stays on this PC and is not saved.")));
        content.Children.Add(WithPlaceholder(box, "XXXX-XXXX-XXXX-XXXX-XXXX", new Thickness(0, 12, 0, 0)));
        content.Children.Add(ok);
        var dialog = new Window
        {
            Owner = this, Title = L.T("CoD 4 – CD-Key", "CoD 4 – CD key"), Width = 440, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = CardBackground, Content = content, Icon = Icon, ShowInTaskbar = false
        };
        // The styles of the launcher window, so that box and button look the same here.
        dialog.Resources.MergedDictionaries.Add(Resources);
        ok.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => box.Focus();
        return dialog.ShowDialog() == true ? box.Text : null;
    }
}
