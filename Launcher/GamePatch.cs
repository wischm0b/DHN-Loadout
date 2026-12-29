using System.IO;
using System.IO.Compression;

namespace DHN.Launcher;

// A small update for an installed game: a ZIP with only the changed files. The catalog lists all patches of the
// current game package in order (column DhnPatches, one line each); the launcher installs the missing ones.
// Folder is where the ZIP content belongs inside the game package ("" = top level of the package).
internal sealed record GamePatch(string Version, string Checksum, string BaseChecksum, string Folder, string FileName)
{
    public const string BackupFolder = "_DHN-Backup";
    private const string StagingPrefix = ".dhn-patch-";

    private static readonly System.Text.RegularExpressions.Regex FilePattern = new(@"^DHN-Patch-[0-9A-Fa-f]{12}-.+\.zip$");
    public static bool IsPatchFile(string name) => FilePattern.IsMatch(name);

    // Patches belong to one exact game package. After a new full package is published, the old lines no longer count.
    public static GamePatch[] Parse(string text, string baseChecksum)
    {
        var result = new List<GamePatch>();
        foreach (string line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = line.Split('|');
            // Never skip a damaged line in the middle: later patches may build on it.
            if (parts.Length != 5) break;
            var patch = new GamePatch(parts[0].Trim(), parts[1].Trim(), parts[2].Trim(), parts[3].Trim(), parts[4].Trim());
            if (patch.Version.Length == 0 || patch.Checksum.Length != 64 || !IsPatchFile(patch.FileName)) break;
            if (patch.BaseChecksum.Length == 64 && patch.BaseChecksum.Equals(baseChecksum, StringComparison.OrdinalIgnoreCase)) result.Add(patch);
        }
        return result.ToArray();
    }

    public static string Serialize(IEnumerable<GamePatch> patches) => string.Join("\n", patches.Select(patch =>
    {
        string[] parts = { patch.Version, patch.Checksum, patch.BaseChecksum, patch.Folder, patch.FileName };
        if (parts.Any(part => part.IndexOfAny(new[] { '|', '\r', '\n', '<', '>', '&' }) >= 0))
            throw new InvalidDataException(L.T("Version und Dateiname dürfen die Zeichen | < > & nicht enthalten.", "Version and file name must not contain the characters | < > &."));
        return string.Join("|", parts);
    }));

    // Everything from the first patch that is not installed yet, so skipped patches are caught up in order.
    public static GamePatch[] Missing(IReadOnlyList<GamePatch> patches, IReadOnlyCollection<string>? installed) =>
        patches.SkipWhile(patch => installed?.Contains(patch.Checksum, StringComparer.OrdinalIgnoreCase) == true).ToArray();

    private static string[] SplitPath(string path) => path.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);

    // The folders between the top of the package and the start EXE.
    public static string[] StartFolders(string startExe) { var parts = SplitPath(startExe); return parts.Take(Math.Max(0, parts.Length - 1)).ToArray(); }

    // File paths inside the ZIP; refuses links and anything that could leave the game folder.
    public static string[] ReadFiles(ZipArchive zip)
    {
        var files = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            if ((entry.ExternalAttributes >> 16 & 0xF000) == 0xA000 || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException(L.T("Verknüpfungen im ZIP werden nicht unterstützt.", "Links inside the ZIP are not supported."));
            string path = entry.FullName.Replace('\\', '/');
            if (path.StartsWith("/", StringComparison.Ordinal) || path.IndexOf(':') >= 0 || path.TrimEnd('/').Split('/').Any(part => part.Length == 0 || part.Trim(' ', '.').Length == 0))
                throw new InvalidDataException(L.T("Unsicherer Pfad im Patch.", "Unsafe path in the patch."));
            if (path.EndsWith("/", StringComparison.Ordinal)) continue;
            if (!seen.Add(path)) throw new InvalidDataException(L.T($"Der Patch enthält '{path}' doppelt.", $"The patch contains '{path}' twice."));
            files.Add(entry.FullName);
        }
        if (files.Count == 0) throw new InvalidDataException(L.T("Das Patch-ZIP enthält keine Dateien.", "The patch ZIP contains no files."));
        return files.ToArray();
    }

    // Maps a path of the patch to the installed game, starting from the start EXE. This also works for games linked
    // by hand whose outer folder has another name, as long as the patch stays next to or below the EXE.
    public static string Locate(string executable, string startExe, string folder, string file)
    {
        string[] start = StartFolders(startExe);
        string[] path = SplitPath(folder).Concat(SplitPath(file)).ToArray();
        int shared = 0;
        while (shared < start.Length && shared < path.Length - 1 && start[shared].Equals(path[shared], StringComparison.OrdinalIgnoreCase)) shared++;
        string directory = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        for (int i = start.Length - 1; i >= shared; i--)
        {
            string? parent = Path.GetDirectoryName(directory);
            if (parent == null || !Path.GetFileName(directory).Equals(start[i], StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(L.T("Der Patch passt nicht zur Ordnerstruktur dieser Installation. Installiere das Spiel über den Launcher neu.", "The patch does not fit the folder structure of this installation. Reinstall the game with the launcher."));
            directory = parent;
        }
        return Path.GetFullPath(Path.Combine(new[] { directory }.Concat(path.Skip(shared)).ToArray()));
    }

    // Unpacks the patch next to the game first, then swaps the files in. Replaced files move to _DHN-Backup.
    // If anything fails, every file already swapped is put back. Returns the number of changed files.
    public static int Apply(string archive, string executable, string startExe, string folder, string version)
    {
        try { return ApplyFiles(archive, executable, startExe, folder, version); }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException(L.T("Patch nicht installiert: Der Spielordner ist schreibgeschützt oder das Spiel läuft noch. ", "Patch not installed: the game folder is write-protected or the game is still running. ") + ex.Message, ex);
        }
    }

    private static int ApplyFiles(string archive, string executable, string startExe, string folder, string version)
    {
        string gameDirectory = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        foreach (string left in Directory.GetDirectories(gameDirectory, StagingPrefix + "*")) Directory.Delete(left, recursive: true);
        string staging = Path.Combine(gameDirectory, StagingPrefix + Guid.NewGuid().ToString("N"));
        string invalid = new(Path.GetInvalidFileNameChars());
        string safeVersion = new string(version.Select(c => invalid.IndexOf(c) >= 0 ? '_' : c).ToArray()).Trim(' ', '.');
        string backup = Path.Combine(gameDirectory, BackupFolder, DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss") + " " + safeVersion);
        var changes = new List<(string Staged, string Target, string Backup)>();
        var done = new List<(string Target, string? Backup)>();
        try
        {
            using (var zip = ZipFile.OpenRead(archive))
            {
                string[] files = ReadFiles(zip);
                long unpacked = zip.Entries.Sum(entry => entry.Length);
                if (new DriveInfo(Path.GetPathRoot(gameDirectory)!).AvailableFreeSpace < unpacked + 100_000_000)
                    throw new IOException(L.T("Für den Patch ist auf dem Laufwerk des Spiels zu wenig Platz.", "Not enough space for the patch on the drive of the game."));
                Directory.CreateDirectory(staging);
                for (int i = 0; i < files.Length; i++)
                {
                    string target = Locate(executable, startExe, folder, files[i]);
                    if (Directory.Exists(target)) throw new IOException(L.T($"Statt der Datei '{files[i]}' gibt es im Spiel einen Ordner.", $"The game has a folder in place of the file '{files[i]}'."));
                    string staged = Path.Combine(staging, i.ToString());
                    zip.GetEntry(files[i])!.ExtractToFile(staged);
                    if (File.Exists(target) && SameContent(staged, target)) continue;
                    changes.Add((staged, target, Path.Combine(new[] { backup }.Concat(SplitPath(folder)).Concat(SplitPath(files[i])).ToArray())));
                }
            }
            // Check all files before touching the first one: a running game keeps some of them open.
            foreach (var (_, target, _) in changes.Where(change => File.Exists(change.Target)))
            {
                var attributes = File.GetAttributes(target);
                if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(target, attributes & ~FileAttributes.ReadOnly);
                try { using var probe = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException ex) { throw new IOException(L.T($"Patch nicht installiert: '{Path.GetFileName(target)}' ist gerade in Benutzung. Beende das Spiel und versuche es erneut.", $"Patch not installed: '{Path.GetFileName(target)}' is in use. Close the game and try again."), ex); }
            }
            foreach (var (staged, target, saved) in changes)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                string? kept = null;
                if (File.Exists(target))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
                    File.Move(target, saved);
                    kept = saved;
                }
                done.Add((target, kept));
                File.Move(staged, target);
            }
            return changes.Count;
        }
        catch
        {
            for (int i = done.Count - 1; i >= 0; i--)
            {
                var (target, kept) = done[i];
                try { if (File.Exists(target)) File.Delete(target); if (kept != null) File.Move(kept, target); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* The original stays in the backup folder. */ }
            }
            throw;
        }
        finally { try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    private static bool SameContent(string first, string second)
    {
        if (new FileInfo(first).Length != new FileInfo(second).Length) return false;
        try
        {
            using var a = File.OpenRead(first);
            using var b = File.OpenRead(second);
            return Compat.Sha256(a).SequenceEqual(Compat.Sha256(b));
        }
        catch (IOException) { return false; }
    }
}
