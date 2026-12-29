using System.IO;
using System.IO.Compression;

namespace DHN.Launcher;

internal sealed record PackageFile(string Path, long Length, uint Crc, DateTime Modified);
// Path is relative to the patch ZIP, Local is the file on this PC.
internal sealed record ChangedFile(string Path, string Local, long Length, bool IsNew, bool Personal);
internal sealed record PatchComparison(IReadOnlyList<ChangedFile> Changes, int Outdated);

// Finds what changed in an installed game compared with the published package and its patches. Only the table of
// contents of those ZIPs is needed (path, size, date, CRC-32), never the gigabytes behind it.
internal static class GamePatchDiff
{
    public static PackageFile[] ReadContents(Stream stream)
    {
        uint[] checksums = ReadChecksums(stream);
        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count != checksums.Length) throw new InvalidDataException(L.T("Das Inhaltsverzeichnis des ZIP-Pakets ist nicht lesbar.", "The table of contents of the ZIP package cannot be read."));
        return zip.Entries.Select((entry, index) => new PackageFile(entry.FullName.Replace('\\', '/'), entry.Length, checksums[index], entry.LastWriteTime.DateTime))
            .Where(file => !file.Path.EndsWith("/", StringComparison.Ordinal)).ToArray();
    }

    // .NET Framework does not expose the CRC-32 of ZIP entries, so read it from the central directory.
    private static uint[] ReadChecksums(Stream stream)
    {
        static InvalidDataException Damaged() => new(L.T("Das ZIP-Paket ist beschädigt oder unvollständig.", "The ZIP package is damaged or incomplete."));
        byte[] Read(long offset, long count)
        {
            if (offset < 0 || count < 0 || count > 256_000_000 || offset + count > stream.Length) throw Damaged();
            var buffer = new byte[(int)count];
            stream.Position = offset;
            for (int done = 0; done < buffer.Length;)
            {
                int read = stream.Read(buffer, done, buffer.Length - done);
                if (read == 0) throw Damaged();
                done += read;
            }
            return buffer;
        }
        long tailStart = Math.Max(0, stream.Length - 65557);
        byte[] tail = Read(tailStart, stream.Length - tailStart);
        int end = tail.Length - 22;
        while (end >= 0 && BitConverter.ToUInt32(tail, end) != 0x06054b50) end--;
        if (end < 0) throw Damaged();
        long count = BitConverter.ToUInt16(tail, end + 10), size = BitConverter.ToUInt32(tail, end + 12), start = BitConverter.ToUInt32(tail, end + 16);
        if (count == 0xFFFF || size == 0xFFFFFFFF || start == 0xFFFFFFFF)
        {
            // Packages above 4 GB: the real values are in the ZIP64 record.
            byte[] locator = Read(tailStart + end - 20, 20);
            if (BitConverter.ToUInt32(locator, 0) != 0x07064b50) throw Damaged();
            byte[] record = Read(BitConverter.ToInt64(locator, 8), 56);
            if (BitConverter.ToUInt32(record, 0) != 0x06064b50) throw Damaged();
            count = BitConverter.ToInt64(record, 32); size = BitConverter.ToInt64(record, 40); start = BitConverter.ToInt64(record, 48);
        }
        byte[] directory = Read(start, size);
        var result = new List<uint>();
        for (int position = 0; result.Count < count;)
        {
            if (position + 46 > directory.Length || BitConverter.ToUInt32(directory, position) != 0x02014b50) throw Damaged();
            result.Add(BitConverter.ToUInt32(directory, position + 16));
            position += 46 + BitConverter.ToUInt16(directory, position + 28) + BitConverter.ToUInt16(directory, position + 30) + BitConverter.ToUInt16(directory, position + 32);
        }
        return result.ToArray();
    }

    // Files every player has their own version of. They are never selected automatically.
    private static readonly HashSet<string> PersonalFolders = new(StringComparer.OrdinalIgnoreCase)
        { "players", "profiles", "screenshots", "save", "saves", "savegames", "savegame", "logs", "svlogs", "svss", "pb", "demos", "crashdumps", "cache" };
    private static readonly HashSet<string> PersonalExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".log", ".tmp", ".bak", ".old", ".dmp", ".mdmp", ".part", ".sav", ".cfg", ".ini", ".lnk" };
    private static readonly HashSet<string> PersonalNames = new(StringComparer.OrdinalIgnoreCase) { "servercache.dat", "thumbs.db", "desktop.ini" };

    public static bool IsPersonal(string path)
    {
        string[] parts = path.Split('/');
        string name = parts[parts.Length - 1];
        return parts.Take(parts.Length - 1).Any(PersonalFolders.Contains) || PersonalNames.Contains(name) || PersonalExtensions.Contains(Path.GetExtension(name)) ||
            name.StartsWith("mpdata", StringComparison.OrdinalIgnoreCase);
    }

    private static string Join(IEnumerable<string> folders, string file) => string.Concat(folders.Select(folder => folder + "/")) + file;

    public static PatchComparison Compare(string executable, string startExe, PackageFile[] package, IEnumerable<(GamePatch Patch, PackageFile[] Files)> patches, Action<string>? progress = null)
    {
        // The catalog may name the start EXE without the outer folder of the ZIP (see ExtractGame). Patch paths follow the catalog.
        string requested = startExe.Replace('\\', '/');
        var starts = package.Where(file => file.Path.Equals(requested, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (starts.Length == 0) starts = package.Where(file => file.Path.EndsWith("/" + requested, StringComparison.OrdinalIgnoreCase) || requested.EndsWith("/" + file.Path, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (requested.Length == 0 || starts.Length != 1) throw new InvalidDataException(L.T("Die Start-EXE des Spiels wurde im Paket nicht gefunden.", "The start EXE of the game was not found in the package."));
        string[] actual = GamePatch.StartFolders(starts[0].Path), wanted = GamePatch.StartFolders(startExe);
        string outer = actual.Length > wanted.Length ? Join(actual.Take(actual.Length - wanted.Length), "") : "";
        string added = wanted.Length > actual.Length ? Join(wanted.Take(wanted.Length - actual.Length), "") : "";
        string? PatchPath(string path) => path.StartsWith(outer, StringComparison.OrdinalIgnoreCase) ? added + path.Substring(outer.Length) : null;

        // Search only the folder that holds the whole game, not the folder around it.
        int depth = Math.Max(0, actual.Length - wanted.Length);
        while (depth < actual.Length && package.All(file => file.Path.StartsWith(Join(actual.Take(depth + 1), ""), StringComparison.OrdinalIgnoreCase))) depth++;
        string top = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        for (int i = actual.Length - 1; i >= depth; i--)
        {
            if (!Path.GetFileName(top).Equals(actual[i], StringComparison.OrdinalIgnoreCase) || Path.GetDirectoryName(top) is not { } parent)
                throw new InvalidDataException(L.T("Die Ordnerstruktur dieser Installation passt nicht zum Spielpaket.", "The folder structure of this installation does not match the game package."));
            top = parent;
        }

        var known = new Dictionary<string, List<PackageFile>>(StringComparer.OrdinalIgnoreCase);
        void Add(string path, PackageFile file) { if (!known.TryGetValue(path, out var versions)) known[path] = versions = new List<PackageFile>(); versions.Add(file); }
        foreach (var file in package) if (PatchPath(file.Path) is { } path) Add(path, file);
        foreach (var (patch, files) in patches)
            foreach (var file in files) Add(Join(patch.Folder.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries), file.Path), file);

        var changes = new List<ChangedFile>(); int outdated = 0;
        foreach (string local in Walk(top))
        {
            if (PatchPath(Join(actual.Take(depth), local.Substring(top.TrimEnd(Path.DirectorySeparatorChar).Length + 1).Replace('\\', '/'))) is not { } path) continue;
            var info = new FileInfo(local);
            if (!known.TryGetValue(path, out var versions)) { changes.Add(new ChangedFile(path, local, info.Length, true, IsPersonal(path))); continue; }
            uint? checksum = null;
            // The launcher keeps the date from the ZIP when unpacking, so untouched files need no reading.
            bool Same(PackageFile file)
            {
                if (info.Length != file.Length) return false;
                if (Math.Abs((info.LastWriteTime - file.Modified).TotalSeconds) <= 2) return true;
                if (checksum == null) { progress?.Invoke(path); checksum = Checksum(local); }
                return checksum == file.Crc;
            }
            if (Same(versions[versions.Count - 1])) continue;
            // Still the state before a published patch: this PC is behind. Publishing it would undo that patch.
            if (versions.Take(versions.Count - 1).Any(Same)) { outdated++; continue; }
            changes.Add(new ChangedFile(path, local, info.Length, false, IsPersonal(path)));
        }
        return new PatchComparison(changes.OrderBy(change => change.Path, StringComparer.OrdinalIgnoreCase).ToArray(), outdated);
    }

    private static IEnumerable<string> Walk(string folder)
    {
        foreach (string file in Directory.GetFiles(folder)) yield return file;
        foreach (string child in Directory.GetDirectories(folder))
        {
            string name = Path.GetFileName(child);
            if (name.Equals(GamePatch.BackupFolder, StringComparison.OrdinalIgnoreCase) || name.StartsWith(GamePatch.StagingPrefix, StringComparison.Ordinal) ||
                (File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
            foreach (string file in Walk(child)) yield return file;
        }
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(value =>
    {
        uint crc = (uint)value;
        for (int bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
        return crc;
    }).ToArray();

    private static uint Checksum(string path)
    {
        using var stream = Open(path);
        var buffer = new byte[1 << 20]; uint crc = 0xFFFFFFFF;
        for (int count; (count = stream.Read(buffer, 0, buffer.Length)) > 0;)
            for (int i = 0; i < count; i++) crc = CrcTable[(byte)(crc ^ buffer[i])] ^ (crc >> 8);
        return ~crc;
    }

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    public static void Pack(IEnumerable<ChangedFile> files, string archive)
    {
        using var zip = ZipFile.Open(archive, ZipArchiveMode.Create);
        foreach (var file in files)
        {
            var entry = zip.CreateEntry(file.Path, CompressionLevel.Optimal);
            var modified = File.GetLastWriteTime(file.Local);
            if (modified.Year is >= 1980 and <= 2107) entry.LastWriteTime = modified;
            using var input = Open(file.Local);
            using var output = entry.Open();
            input.CopyTo(output);
        }
    }

    // 1.7 -> 1.7.1 for the first patch, afterwards the last number goes up.
    public static string SuggestVersion(string baseVersion, IReadOnlyList<GamePatch> patches)
    {
        if (patches.Count == 0) return baseVersion.Trim().Length == 0 ? "1.1" : baseVersion.Trim() + ".1";
        string last = patches[patches.Count - 1].Version;
        int digits = last.Length;
        while (digits > 0 && last[digits - 1] is >= '0' and <= '9') digits--;
        return digits < last.Length && int.TryParse(last.Substring(digits), out int number) ? last.Substring(0, digits) + (number + 1) : last + ".1";
    }
}

// Seekable view of a remote file that fetches only the blocks actually read.
internal sealed class BlockStream(long length, Func<long, int, byte[]> fetch) : Stream
{
    private const int BlockSize = 256 * 1024;
    private readonly Dictionary<long, byte[]> blocks = new();
    private long position;
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => position; set => position = value >= 0 ? value : throw new IOException(); }
    public override int Read(byte[] buffer, int offset, int count)
    {
        if (position >= length || count == 0) return 0;
        long index = position / BlockSize;
        if (!blocks.TryGetValue(index, out var block))
        {
            block = fetch(index * BlockSize, (int)Math.Min(BlockSize, length - index * BlockSize));
            if (block.Length != Math.Min(BlockSize, length - index * BlockSize)) throw new IOException(L.T("Microsoft hat einen unerwarteten Dateibereich geliefert.", "Microsoft returned an unexpected file range."));
            blocks[index] = block;
        }
        int start = (int)(position - index * BlockSize), taken = Math.Min(count, block.Length - start);
        Buffer.BlockCopy(block, start, buffer, offset, taken);
        position += taken;
        return taken;
    }
    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => position + offset, _ => length + offset };
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
