using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace DHN.Launcher;

public partial class MainWindow
{
    private bool installingPackage;
    private readonly SemaphoreSlim extractionGate = new(1, 1);
    private string? installDirectory;

    private static string CatalogGameId(string url, int id) => Compat.ToHex(Compat.Sha256(Encoding.UTF8.GetBytes(url + "#" + id)));
    internal static string CatalogGameIdFor(string catalogUrl, int id) => CatalogGameId(catalogUrl, id);
    internal static string ExtractGame(string archive, string root, GamePackage package)
    {
        if (Path.GetExtension(archive).ToLowerInvariant() != ".zip") throw new InvalidDataException(L.T("Das Spielpaket ist keine ZIP-Datei.", "The game package is not a ZIP file."));
        string gameFolder = Path.Combine(root, package.Id[..12] + "-" + package.Checksum[..12] + "-" + Guid.NewGuid().ToString("N")[..8]);
        string staging = gameFolder + ".installing";
        Directory.CreateDirectory(staging);
        try
        {
            string Resolve(string relative)
            {
                if (Path.IsPathRooted(relative) || relative.Contains(':') || relative.Split('\\', '/').Any(part => part is ".." or "."))
                    throw new InvalidDataException(L.T("Unsicherer Pfad im Spielpaket.", "Unsafe path in the game package."));
                string result = Path.GetFullPath(Path.Combine(staging, relative));
                if (!result.StartsWith(staging + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(L.T("Datei liegt außerhalb des Spieleordners.", "File is outside the games folder."));
                return result;
            }
            using (var zip = ZipFile.OpenRead(archive))
            {
                long unpacked = zip.Entries.Sum(entry => entry.Length);
                long free = new DriveInfo(Path.GetPathRoot(staging)!).AvailableFreeSpace;
                if (free < unpacked + 100_000_000)
                    throw new IOException(L.T($"Zum Entpacken fehlt Platz: benötigt {FormatSize(unpacked)}, frei {FormatSize(free)}. Platz schaffen und den Download fortsetzen.", $"Not enough space to unpack: {FormatSize(unpacked)} needed, {FormatSize(free)} free. Free up space and resume the download."));
                foreach (var entry in zip.Entries)
                {
                    if ((entry.ExternalAttributes >> 16 & 0xF000) == 0xA000 || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException(L.T("Verknüpfungen im ZIP werden nicht unterstützt.", "Links inside the ZIP are not supported."));
                    string target = Resolve(entry.FullName);
                    if (entry.Name.Length == 0) Directory.CreateDirectory(target);
                    else { Directory.CreateDirectory(Path.GetDirectoryName(target)!); entry.ExtractToFile(target, overwrite: false); }
                }
            }
            string executable = Resolve(package.StartExe);
            if (!File.Exists(executable) || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                // ZIPs often contain the enclosing game directory. Resolve a unique matching suffix,
                // but never guess between several executables or start another executable automatically.
                string requested = package.StartExe.Replace('\\', '/');
                var executables = Directory.EnumerateFiles(staging, "*.exe", SearchOption.AllDirectories)
                    .Select(path => (Path: path, Relative: Compat.GetRelativePath(staging, path).Replace('\\', '/'))).ToArray();
                var matches = executables.Where(entry => entry.Relative.EndsWith("/" + requested, StringComparison.OrdinalIgnoreCase) ||
                    requested.EndsWith("/" + entry.Relative, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length != 1)
                {
                    string available = string.Join(", ", executables.Take(6).Select(entry => entry.Relative));
                    throw new InvalidDataException(L.T($"Start-EXE '{package.StartExe}' wurde nicht eindeutig im ZIP gefunden. ", $"Start EXE '{package.StartExe}' was not found unambiguously in the ZIP. ") +
                        (available.Length == 0 ? L.T("Das Paket enthält keine EXE.", "The package contains no EXE.") : L.T($"Verfügbare EXE-Dateien: {available}. Bitte den vollständigen relativen Pfad in Admin auswählen.", $"Available EXE files: {available}. Pick the full relative path in the admin area.")));
                }
                executable = matches[0].Path;
            }
            string relativeExe = Compat.GetRelativePath(staging, executable);
            Directory.Move(staging, gameFolder);
            return Path.Combine(gameFolder, relativeExe);
        }
        catch { Directory.Delete(staging, recursive: true); throw; }
    }
}
