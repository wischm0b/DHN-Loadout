using System.IO;
using System.Net.Mail;
using System.Text.Json;

namespace DHN.Launcher;

internal sealed record RegistrationRequest(string Id, string Name, string Email, string Code)
{
    public static bool IsValidCode(string? code) => code is { Length: >= 4 and <= 100 } && code.All(Compat.IsAsciiDigit);

    public RegistrationRequest Validate()
    {
        if (!Guid.TryParseExact(Id, "N", out _) || string.IsNullOrWhiteSpace(Name) || Name.Length > 100 ||
            Name.Any(char.IsControl) || !Compat.TryCreateMail(Email, out var address) || !address.Address.Equals(Email, StringComparison.OrdinalIgnoreCase) ||
            Email.Length > 254 || !IsValidCode(Code))
            throw new InvalidDataException(L.T("Ungültige Registrierungsanfrage.", "Invalid registration request."));
        return this with { Name = Name.Trim(), Email = address.Address };
    }

    public static RegistrationRequest Read(string path)
    {
        if (new FileInfo(path).Length is <= 0 or > 8192) throw new InvalidDataException(L.T("Ungültige Dateigröße der Anfrage.", "Invalid request file size."));
        return (JsonSerializer.Deserialize<RegistrationRequest>(File.ReadAllText(path), WorkspaceConfiguration.Json)
            ?? throw new InvalidDataException(L.T("Leere Registrierungsanfrage.", "Empty registration request."))).Validate();
    }
}
