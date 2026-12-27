using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DHN.Launcher;

// Games that look for their CD key in HKEY_LOCAL_MACHINE. The catalog only supplies the key itself; the registry
// location is fixed here, so a catalog entry can never make the launcher write anywhere else with admin rights.
internal static class CdKeyRegistry
{
    private const string Ut2004Path = @"SOFTWARE\Unreal Technology\Installed Apps\UT2004", ValueName = "CDKey";

    public static bool Supports(string executable) =>
        Path.GetFileName(executable.Replace('\\', '/')).StartsWith("UT2004", StringComparison.OrdinalIgnoreCase);

    public static string Normalize(string key) => key.Trim().ToUpperInvariant();
    public static bool IsValid(string key) => key.Length <= 64 && Regex.IsMatch(key, @"\A[A-Z0-9]{2,8}(-[A-Z0-9]{2,8}){1,7}\z");

    // A key that is already there always stays: it belongs to that PC's own installation.
    public static bool IsMissing(string executable)
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, Is64Bit(executable) ? RegistryView.Registry64 : RegistryView.Registry32);
        using var key = root.OpenSubKey(Ut2004Path);
        return string.IsNullOrWhiteSpace(key?.GetValue(ValueName) as string);
    }

    // Writing below HKEY_LOCAL_MACHINE needs admin rights. Only Windows' own reg.exe is elevated, never the launcher.
    // Returns false when the Windows prompt is declined.
    public static bool Write(string executable, string key)
    {
        if (!Supports(executable) || !IsValid(key)) throw new InvalidDataException(L.T("Der hinterlegte CD-Key ist ungültig.", "The stored CD key is invalid."));
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "reg.exe"),
            $"add \"HKLM\\{Ut2004Path}\" /v {ValueName} /t REG_SZ /d {key} /f /reg:{(Is64Bit(executable) ? 64 : 32)}")
            { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
        try
        {
            using var process = Process.Start(start);
            process?.WaitForExit();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return false; }
        if (IsMissing(executable)) throw new IOException(L.T("Der CD-Key konnte nicht in die Registry geschrieben werden.", "The CD key could not be written to the registry."));
        return true;
    }

    // 32-bit and 64-bit games see different parts of the registry (WOW6432Node).
    internal static bool Is64Bit(string executable)
    {
        using var reader = new BinaryReader(new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        reader.BaseStream.Position = 0x3C;
        reader.BaseStream.Position = reader.ReadUInt32() + 4;
        return reader.ReadUInt16() == 0x8664;
    }
}
