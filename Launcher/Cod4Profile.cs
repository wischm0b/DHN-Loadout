// CoD 4 (2007, patch 1.7) multiplayer profile: decrypts mpdata, sets level 55 with all unlocks, encrypts it again.
// C# port (December 2026) of the JavaScript profile editor used in our group, which is based on iwmtool by spmn.
// Licensed under GPL-3.0 like the original, see LICENSE.
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace DHN.Launcher;

// None of the known CD keys opens the profile; the player has to enter the right one.
internal sealed class Cod4KeyException : Exception
{
    public Cod4KeyException() : base(L.T("Der CD-Key passt nicht zu diesem Profil.", "The CD key does not match this profile.")) { }
}

internal static class Cod4Profile
{
    private const int Size = 8476, PathOffset = 24, ChecksumOffset = 284, StatsOffset = 288, Words = (Size - 8) / 4, Rounds = 6;
    private const uint Delta = 0x9e3779b9;

    public static bool IsCod4(string executable) =>
        Path.GetDirectoryName(executable) is { Length: > 0 } folder && File.Exists(Path.Combine(folder, "iw3mp.exe"));

    // The game's own registry entry. Without admin rights Windows redirects old games to the VirtualStore.
    public static IEnumerable<string> RegistryKeys()
    {
        foreach (var (hive, path) in new[]
        {
            (RegistryHive.LocalMachine, @"SOFTWARE\Activision\Call of Duty 4"),
            (RegistryHive.CurrentUser, @"Software\Classes\VirtualStore\MACHINE\SOFTWARE\WOW6432Node\Activision\Call of Duty 4"),
            (RegistryHive.CurrentUser, @"Software\Classes\VirtualStore\MACHINE\SOFTWARE\Activision\Call of Duty 4")
        })
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry32);
            using var key = root.OpenSubKey(path);
            if (key?.GetValue("codkey") is string value && value.Trim().Length != 0) yield return value;
        }
    }

    // The mpdata of the active profile, otherwise the one played last. Mod profiles live elsewhere and are not touched.
    // Returns null while the player has no multiplayer profile yet.
    public static string? Find(string gameFolder)
    {
        string install = Path.GetFullPath(gameFolder);
        string redirected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VirtualStore", install.Substring(Path.GetPathRoot(install)!.Length));
        return FindIn(new[] { redirected, install }.Select(folder => Path.Combine(folder, "players", "profiles")).ToArray());
    }

    internal static string? FindIn(string[] roots)
    {
        roots = roots.Where(Directory.Exists).ToArray();
        foreach (string root in roots)
        {
            string marker = Path.Combine(root, "active.txt");
            if (!File.Exists(marker)) continue;
            string name = File.ReadAllText(marker, Encoding.Default).Trim('\0', ' ', '\r', '\n', '\t');
            if (name.Length == 0 || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) continue;
            var folders = roots.Select(entry => Path.Combine(entry, name)).Where(Directory.Exists).ToArray();
            if (folders.Length != 0) return folders.Select(folder => Path.Combine(folder, "mpdata")).FirstOrDefault(File.Exists);
        }
        return roots.SelectMany(Directory.EnumerateDirectories).Select(folder => Path.Combine(folder, "mpdata"))
            .Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
    }

    // Replaces the file and keeps the previous one as mpdata_backup next to it. Returns false if everything was unlocked already.
    public static bool Unlock(string file, IEnumerable<string> cdKeys)
    {
        byte[] original = File.ReadAllBytes(file);
        var salt = new byte[4];
        using (var random = RandomNumberGenerator.Create()) random.GetBytes(salt);
        byte[]? unlocked = Convert(original, cdKeys, BitConverter.ToUInt32(salt, 0));
        if (unlocked == null) return false;
        string backup = file + "_backup";
        if (File.Exists(backup)) backup += "_" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string next = file + ".dhn-new";
        File.WriteAllBytes(next, unlocked);
        File.Replace(next, file, backup, true);
        return true;
    }

    internal static byte[]? Convert(byte[] original, IEnumerable<string> cdKeys, uint salt)
    {
        if (original.Length != Size || Encoding.ASCII.GetString(original, 0, 4) != "iwm0")
            throw new InvalidDataException(L.T("Das ist kein originales CoD-4-Profil (Patch 1.7).", "This is not an original CoD 4 profile (patch 1.7)."));
        foreach (string key in cdKeys.Select(Normalize).Where(key => key.Length != 0).Distinct())
        {
            if (Decode(original, key) is not { } plain) continue;
            if (plain[PathOffset] != 0) throw new InvalidDataException(L.T("Das ist ein Mod-Profil. Bitte CoD 4 einmal ohne Mod starten.", "This is a mod profile. Please start CoD 4 once without a mod."));
            byte[] changed = SetStats(plain);
            if (changed.SequenceEqual(plain)) return null;
            byte[] result = Encode(changed, key, salt);
            if (Decode(result, key) is not { } check || !check.Skip(PathOffset).SequenceEqual(changed.Skip(PathOffset)))
                throw new InvalidDataException(L.T("Die Rückprüfung des Profils ist fehlgeschlagen. Es wurde nichts geändert.", "Checking the new profile failed. Nothing was changed."));
            return result;
        }
        throw new Cod4KeyException();
    }

    // The first 16 characters matter, the last four are only a checksum. Returns "" for anything that is no key.
    internal static string Normalize(string key)
    {
        string text = new(key.ToUpperInvariant().Where(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9').ToArray());
        return text.Length is 16 or 20 ? text.Substring(0, 16) : "";
    }

    // Weapon stats and their bits for all attachments and camouflages.
    private static readonly Dictionary<int, uint> Weapons = new()
    {
        [3000] = 9, [3001] = 9, [3002] = 9, [3003] = 1, [3004] = 1,
        [3010] = 7951, [3011] = 7951, [3012] = 16143, [3013] = 7951, [3014] = 7951,
        [3020] = 16175, [3021] = 7983, [3022] = 7937, [3023] = 7983, [3024] = 7983, [3025] = 7983, [3026] = 7983,
        [3060] = 16131, [3061] = 7939, [3062] = 7939, [3064] = 7939, [3065] = 7939,
        [3070] = 16149, [3071] = 7957, [3080] = 7959, [3081] = 7959, [3082] = 16151
    };

    private static byte[] SetStats(byte[] plain)
    {
        var data = (byte[])plain.Clone();
        uint experience = Math.Min(125490, Math.Max(GetStat(data, 2301), 120280));
        foreach (var (index, value) in new (int, uint)[] { (251, 54), (252, 54), (2301, experience), (2350, 54), (2351, 120280), (2352, 125490), (2353, experience) })
            SetStat(data, index, value);
        foreach (int index in Enumerable.Range(150, 50).Concat(Enumerable.Range(257, 8)))
            if (GetStat(data, index) == 0) SetStat(data, index, 1);
        foreach (var weapon in Weapons) SetStat(data, weapon.Key, GetStat(data, weapon.Key) | weapon.Value);
        Put(data, ChecksumOffset, Crc32(data, StatsOffset));
        return data;
    }

    // Stats below 2000 are single bytes, the others 32-bit numbers.
    private static uint GetStat(byte[] data, int index) => index < 2000 ? data[StatsOffset + index] : Get(data, StatsOffset + 2000 + 4 * (index - 2000));
    private static void SetStat(byte[] data, int index, uint value)
    {
        if (index < 2000) data[StatsOffset + index] = (byte)value;
        else Put(data, StatsOffset + 2000 + 4 * (index - 2000), value);
    }

    // Returns null if the key does not fit.
    private static byte[]? Decode(byte[] input, string cdKey)
    {
        var data = (byte[])input.Clone();
        uint[] key = DeriveKey(cdKey, Get(data, 4));
        Transform(data, key, encrypt: false);
        if (!data.Skip(8).Take(16).SequenceEqual(IntegrityHash(data, key))) return null;
        if (Crc32(data, StatsOffset) != Get(data, ChecksumOffset))
            throw new InvalidDataException(L.T("Das CoD-4-Profil ist beschädigt. Es wurde nichts geändert.", "The CoD 4 profile is damaged. Nothing was changed."));
        return data;
    }

    private static byte[] Encode(byte[] plain, string cdKey, uint salt)
    {
        var data = (byte[])plain.Clone();
        Put(data, 4, salt);
        uint[] key = DeriveKey(cdKey, salt);
        IntegrityHash(data, key).CopyTo(data, 8);
        Transform(data, key, encrypt: true);
        return data;
    }

    private static uint[] DeriveKey(string cdKey, uint salt)
    {
        byte[] padded = Encoding.ASCII.GetBytes(cdKey.PadRight(34));
        padded[16] = padded[32] = padded[33] = 0;
        byte[] hash = Md4(BitConverter.GetBytes(0x1f93ab07u).Concat(padded).ToArray());
        byte[] inner = Md4(hash.Select(b => (byte)(b ^ 0x36)).Concat(BitConverter.GetBytes(salt)).ToArray());
        byte[] outer = Md4(hash.Select(b => (byte)(b ^ 0x5c)).Concat(inner).ToArray());
        return Enumerable.Range(0, 4).Select(i => Get(outer, 4 * i)).ToArray();
    }

    private static byte[] IntegrityHash(byte[] data, uint[] key) =>
        Md4(BitConverter.GetBytes(Get(data, 4) ^ (key[2] + 0x928d764c)).Concat(data.Skip(PathOffset)).ToArray());

    // XXTEA over everything behind the salt.
    private static void Transform(byte[] data, uint[] key, bool encrypt)
    {
        var words = new uint[Words];
        for (int i = 0; i < Words; i++) words[i] = Get(data, 8 + 4 * i);
        uint Mix(uint z, uint y, uint sum, int p) => ((z << 4 ^ y >> 3) + (z >> 5 ^ y << 2)) ^ ((y ^ sum) + (z ^ key[(p & 3) ^ (int)(sum >> 2 & 3)]));
        if (encrypt)
        {
            uint sum = 0;
            for (int round = 0; round < Rounds; round++)
            {
                sum += Delta;
                for (int p = 0; p < Words; p++) words[p] += Mix(words[(p + Words - 1) % Words], words[(p + 1) % Words], sum, p);
            }
        }
        else
        {
            uint sum = unchecked(Delta * Rounds);
            for (int round = 0; round < Rounds; round++)
            {
                for (int p = Words - 1; p >= 0; p--) words[p] -= Mix(words[(p + Words - 1) % Words], words[(p + 1) % Words], sum, p);
                sum -= Delta;
            }
        }
        for (int i = 0; i < Words; i++) Put(data, 8 + 4 * i, words[i]);
    }

    private static uint Get(byte[] data, int offset) => BitConverter.ToUInt32(data, offset);
    private static void Put(byte[] data, int offset, uint value) => BitConverter.GetBytes(value).CopyTo(data, offset);

    private static uint Crc32(byte[] data, int start)
    {
        uint crc = uint.MaxValue;
        for (int i = start; i < data.Length; i++)
        {
            crc ^= data[i];
            for (int bit = 0; bit < 8; bit++) crc = crc >> 1 ^ ((crc & 1) != 0 ? 0xedb88320 : 0);
        }
        return ~crc;
    }

    // MD4 (RFC 1320); .NET has none.
    private static readonly int[][] Md4Order =
    {
        new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 },
        new[] { 0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15 },
        new[] { 0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15 }
    };
    private static readonly int[][] Md4Shift = { new[] { 3, 7, 11, 19 }, new[] { 3, 5, 9, 13 }, new[] { 3, 9, 11, 15 } };

    internal static byte[] Md4(byte[] message)
    {
        var data = new byte[(message.Length + 9 + 63) / 64 * 64];
        message.CopyTo(data, 0);
        data[message.Length] = 0x80;
        BitConverter.GetBytes((ulong)message.Length * 8).CopyTo(data, data.Length - 8);
        uint a0 = 0x67452301, b0 = 0xefcdab89, c0 = 0x98badcfe, d0 = 0x10325476;
        for (int offset = 0; offset < data.Length; offset += 64)
        {
            uint a = a0, b = b0, c = c0, d = d0;
            for (int i = 0; i < 48; i++)
            {
                int round = i / 16;
                uint mixed = round switch { 0 => b & c | ~b & d, 1 => (b & c | b & d | c & d) + 0x5a827999, _ => (b ^ c ^ d) + 0x6ed9eba1 };
                uint sum = a + mixed + Get(data, offset + 4 * Md4Order[round][i % 16]);
                int shift = Md4Shift[round][i % 4];
                (a, b, c, d) = (d, sum << shift | sum >> 32 - shift, b, c);
            }
            a0 += a; b0 += b; c0 += c; d0 += d;
        }
        return new[] { a0, b0, c0, d0 }.SelectMany(BitConverter.GetBytes).ToArray();
    }
}
