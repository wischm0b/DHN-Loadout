using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DHN.Launcher;

// Where a game looks for its CD key. The location comes from the catalog and may be written with admin rights,
// so every entry is checked here again before use: only text below SOFTWARE\<publisher>\<game>, no Windows areas,
// and a key can only consist of letters, digits, dashes and spaces - never a path or a command.
internal sealed record CdKeyEntry(bool Machine, bool Wow64, string SubKey, string ValueName, string Key)
{
    private const string Ut2004Path = @"HKLM\SOFTWARE\Unreal Technology\Installed Apps\UT2004", Ut2004Value = "CDKey";
    private static readonly string[] Blocked = { "Microsoft", "Policies", "Classes", "Clients", "RegisteredApplications", "ODBC", "Khronos", "OpenSSH", "WOW6432Node" };

    public string Path => (Machine ? @"HKLM\SOFTWARE\" : @"HKCU\SOFTWARE\") + (Wow64 ? @"WOW6432Node\" : "") + SubKey;

    // Entries saved with 0.16.0 only have a key; they belong to UT 2004.
    public static (string Path, string ValueName) WithDefaults(string path, string valueName, string key, string executable) =>
        path.Trim().Length == 0 && key.Trim().Length != 0 && System.IO.Path.GetFileName(executable.Replace('\\', '/')).StartsWith("UT2004", StringComparison.OrdinalIgnoreCase)
            ? (Ut2004Path, Ut2004Value) : (path, valueName);

    public static CdKeyEntry Parse(string path, string valueName, string key)
    {
        // Accepts the address line of regedit as it is, including "Computer\".
        var match = Regex.Match(path.Trim().Trim('\\'), @"\A(?:Computer\\)?(HKEY_LOCAL_MACHINE|HKLM|HKEY_CURRENT_USER|HKCU)\\SOFTWARE\\(WOW6432Node\\)?(.+)\z", RegexOptions.IgnoreCase);
        string subKey = match.Groups[3].Value;
        string[] parts = subKey.Split('\\');
        if (!match.Success || path.Length > 255 || parts.Length < 2 || parts.Any(part => part.Trim().Length == 0 || !IsPlainText(part)))
            throw new InvalidDataException(L.T(@"Den vollständigen Registry-Pfad eingeben, z. B. HKEY_LOCAL_MACHINE\SOFTWARE\Hersteller\Spiel.", @"Enter the full registry path, e.g. HKEY_LOCAL_MACHINE\SOFTWARE\Publisher\Game."));
        bool microsoftGame = parts.Length > 2 && parts[0].Equals("Microsoft", StringComparison.OrdinalIgnoreCase) && parts[1].Equals("Microsoft Games", StringComparison.OrdinalIgnoreCase);
        if (!microsoftGame && Blocked.Contains(parts[0].Trim(), StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException(L.T("Dieser Registry-Bereich gehört zu Windows und ist gesperrt.", "This registry area belongs to Windows and is blocked."));
        valueName = valueName.Trim();
        if (valueName.Length > 100 || valueName.Contains('\\') || !IsPlainText(valueName))
            throw new InvalidDataException(L.T("Den Namen des Registry-Werts prüfen, z. B. CDKey.", "Check the name of the registry value, e.g. CDKey."));
        key = key.Trim();
        if (key.Length is < 4 or > 100 || !Regex.IsMatch(key, @"\A[A-Za-z0-9]+([- ][A-Za-z0-9]+)*\z"))
            throw new InvalidDataException(L.T("Der CD-Key darf nur Buchstaben, Ziffern, Bindestriche und Leerzeichen enthalten.", "The CD key may only contain letters, digits, dashes and spaces."));
        // UT 2004 only accepts capital letters.
        if (subKey.Equals(@"Unreal Technology\Installed Apps\UT2004", StringComparison.OrdinalIgnoreCase)) key = key.ToUpperInvariant();
        return new CdKeyEntry(match.Groups[1].Value.ToUpperInvariant() is "HKEY_LOCAL_MACHINE" or "HKLM", match.Groups[2].Success, subKey, valueName, key);
    }

    // Quotes, percent signs, slashes and control characters have a meaning on the command line of reg.exe.
    private static bool IsPlainText(string text) => !text.Any(c => char.IsControl(c) || c is '"' or '%' or '/');

    // An existing value always stays: it belongs to that PC's own installation.
    public bool IsMissing(string executable)
    {
        using var root = OpenRoot(executable);
        using var key = root.OpenSubKey(@"SOFTWARE\" + SubKey);
        return key?.GetValue(ValueName) is not { } value || value is string text && string.IsNullOrWhiteSpace(text);
    }

    // Below HKEY_LOCAL_MACHINE this needs admin rights. Only Windows' own reg.exe is elevated, never the launcher.
    // Returns false when the Windows prompt is declined.
    public bool Write(string executable)
    {
        if (!Machine)
        {
            using var root = OpenRoot(executable);
            using var target = root.CreateSubKey(@"SOFTWARE\" + SubKey);
            target.SetValue(ValueName, Key, RegistryValueKind.String);
            return true;
        }
        var start = new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, "reg.exe"), RegArguments(Uses32Bit(executable)))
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

    internal string RegArguments(bool view32) =>
        $"add \"HKLM\\SOFTWARE\\{SubKey}\" {(ValueName.Length == 0 ? "/ve" : $"/v \"{ValueName}\"")} /t REG_SZ /d \"{Key}\" /f /reg:{(view32 ? 32 : 64)}";

    private RegistryKey OpenRoot(string executable) => RegistryKey.OpenBaseKey(Machine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser,
        Uses32Bit(executable) ? RegistryView.Registry32 : RegistryView.Registry64);

    // 32-bit games see HKLM\SOFTWARE\WOW6432Node as HKLM\SOFTWARE, no matter which of the two was entered.
    private bool Uses32Bit(string executable) => Wow64 || !Is64Bit(executable);

    internal static bool Is64Bit(string executable)
    {
        using var reader = new BinaryReader(new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        reader.BaseStream.Position = 0x3C;
        reader.BaseStream.Position = reader.ReadUInt32() + 4;
        return reader.ReadUInt16() == 0x8664;
    }
}
