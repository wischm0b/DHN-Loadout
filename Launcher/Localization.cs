using System.Globalization;
using System.IO;
using System.Windows.Markup;

namespace DHN.Launcher;

// German and English side by side at every text: L.T("Deutsch", "English"). The language is read once at
// start (language.txt in the settings folder, otherwise the Windows display language); switching restarts.
internal static class L
{
    private static readonly string SettingFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DHN Loadout", "language.txt");

    public static bool English { get; } = ReadEnglish();

    private static bool ReadEnglish()
    {
        try
        {
            if (File.Exists(SettingFile)) return File.ReadAllText(SettingFile).Trim() == "en";
        }
        catch { }
        return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName != "de";
    }

    public static string T(string german, string english) => English ? english : german;

    public static void Save(bool english)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingFile)!);
        File.WriteAllText(SettingFile, english ? "en" : "de");
    }

    // Download states are stored in German; only their display is translated.
    public static string State(string state) => !English ? state : state switch
    {
        "Lädt …" => "Downloading …", "Prüfe Datei …" => "Checking file …", "Prüfsumme fehlerhaft" => "Checksum mismatch",
        "Wartet auf Entpacken …" => "Waiting to unpack …", "Entpacke …" => "Unpacking …", "Installiert" => "Installed",
        "Setup bereit" => "Setup ready", "Abgeschlossen" => "Finished", "Pausiert" => "Paused", "Unterbrochen" => "Interrupted",
        "Abgebrochen" => "Cancelled", _ => state
    };
}

[MarkupExtensionReturnType(typeof(string))]
public sealed class TrExtension : MarkupExtension
{
    public string De { get; set; } = "";
    public string En { get; set; } = "";
    public override object ProvideValue(IServiceProvider serviceProvider) => L.T(De, En);
}
