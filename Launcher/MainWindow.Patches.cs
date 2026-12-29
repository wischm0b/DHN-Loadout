using System.IO;
using System.Windows;

namespace DHN.Launcher;

// Installs small patches over an existing game. Each patch is a normal download (pause, resume, SHA-256);
// when one is done, the next missing one starts on its own. A fresh install catches up on all patches the same way.
public partial class MainWindow
{
    private static GamePatch[] CatalogPatches(SharePointItem item, SharePointList list) =>
        GamePatch.Parse(SharePointClient.Metadata(item, list, "DhnPatches"), SharePointClient.Value(item, list, "SHA256"));

    private GamePackage? PatchPackage(GamePatch patch, string id, string title, string startExe) =>
        cachedFiles.FirstOrDefault(file => file.Name == patch.FileName) is { } file
            ? new GamePackage(id, title, patch.Version, patch.Checksum, startExe, "patch", file, patch.Folder) : null;

    // The next patch this PC needs, or null when the game is not installed, outdated as a whole or complete.
    private GamePatch? NextPatch(string gameId, out SharePointItem? item)
    {
        item = null;
        if (cachedCatalog is not { } list) return null;
        item = list.Items.FirstOrDefault(entry => CatalogGameId(list.Api, entry.Id) == gameId);
        var installed = installedGames.FirstOrDefault(game => game.Id == gameId && File.Exists(game.Executable));
        if (item == null || installed == null || !installed.Checksum.Equals(SharePointClient.Value(item, list, "SHA256"), StringComparison.OrdinalIgnoreCase)) return null;
        return GamePatch.Missing(CatalogPatches(item, list), installed.Patches).FirstOrDefault();
    }

    private bool IsNextPatch(GamePackage package) =>
        NextPatch(package.Id, out _) is { } next && next.Checksum.Equals(package.Checksum, StringComparison.OrdinalIgnoreCase);

    private void BeginNextPatch(string gameId)
    {
        if (!workspaceAuthenticated || NextPatch(gameId, out var item) is not { } patch || item == null) return;
        var package = PatchPackage(patch, gameId, item.Title, SharePointClient.Metadata(item, cachedCatalog!, "DhnStartExe"));
        if (package == null) { Status.Text = L.T($"Die Patch-Datei für {item.Title} ({patch.Version}) fehlt im Spieleordner.", $"The patch file for {item.Title} ({patch.Version}) is missing in the games folder."); return; }
        BeginPackageInstall(package);
    }

    private void StartPatching(InstalledGame game)
    {
        // Games unpacked by the launcher sit in a folder that starts with the package id and checksum.
        string prefix = game.Id.Length >= 12 && game.Checksum.Length >= 12 ? game.Id[..12] + "-" + game.Checksum[..12] + "-" : "";
        bool ownCopy = prefix.Length == 0 || game.Executable.IndexOf(Path.DirectorySeparatorChar + prefix, StringComparison.OrdinalIgnoreCase) < 0;
        if (ownCopy && MessageBox.Show(this, L.T($"{game.Title} ist deine eigene Installation. Der Patch wurde für das DHN-Paket gemacht und passt nur, wenn du dieselbe Spielversion hast.\n\nErsetzte Dateien werden im Spielordner unter {GamePatch.BackupFolder} gesichert. Patch installieren?",
            $"{game.Title} is your own installation. The patch was made for the DHN package and only fits if you have the same game version.\n\nReplaced files are kept in the game folder under {GamePatch.BackupFolder}. Install the patch?"), "DHN Loadout", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        BeginNextPatch(game.Id);
    }

    private async Task InstallPatchAsync(DownloadEntry entry)
    {
        var package = entry.Package;
        var installed = installedGames.FirstOrDefault(game => game.Id == package.Id);
        if (installed == null || !IsNextPatch(package) || NextPatch(package.Id, out var item) is not { } patch || item == null)
            throw new InvalidDataException(L.T("Dieser Patch passt nicht mehr zum installierten Spiel.", "This patch no longer fits the installed game."));
        var patches = CatalogPatches(item, cachedCatalog!);
        int changed = await Task.Run(() => GamePatch.Apply(entry.FilePath, installed.Executable, package.StartExe, package.Folder, package.Version));
        var next = installed with { Patches = patches.TakeWhile(other => other != patch).Append(patch).Select(other => other.Checksum).ToArray() };
        int index = installedGames.IndexOf(installed);
        if (index < 0) throw new InvalidDataException(L.T("Die Spielverknüpfung wurde inzwischen geändert.", "The game link has changed in the meantime."));
        installedGames[index] = next;
        try { SaveInstalledGames(); } catch { installedGames[index] = installed; throw; }
        ReportInstallation(package.Id, package.Title, package.Version, "DHN-Patch");
        Status.Text = L.T($"{package.Title} ist jetzt auf Version {package.Version} ({changed} {(changed == 1 ? "Datei" : "Dateien")} geändert).", $"{package.Title} is now at version {package.Version} ({changed} {(changed == 1 ? "file" : "files")} changed).");
    }
}
