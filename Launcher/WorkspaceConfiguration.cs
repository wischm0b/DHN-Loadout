using System.IO;
using System.Reflection;
using System.Text.Json;

namespace DHN.Launcher;

internal sealed record WorkspaceConfiguration(
    string LibraryUrl = "",
    string CatalogUrl = "",
    string VotesUrl = "",
    string SuggestionsUrl = "",
    string InfoUrl = "",
    string RegistrationUrl = "")
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public bool IsConfigured => !string.IsNullOrWhiteSpace(LibraryUrl) && !string.IsNullOrWhiteSpace(VotesUrl);

    public IEnumerable<string> ResourceUrls => new[] { LibraryUrl, CatalogUrl, VotesUrl, SuggestionsUrl, InfoUrl }
        .Where(value => !string.IsNullOrWhiteSpace(value));

    public WorkspaceConfiguration Validate()
    {
        var configuration = new WorkspaceConfiguration(LibraryUrl?.Trim() ?? "", CatalogUrl?.Trim() ?? "",
            VotesUrl?.Trim() ?? "", SuggestionsUrl?.Trim() ?? "", InfoUrl?.Trim() ?? "", RegistrationUrl?.Trim() ?? "");
        if (!configuration.IsConfigured)
            throw new InvalidDataException(L.T("Eine OneDrive-Bibliothek und eine Microsoft-Lists-Abstimmung sind erforderlich.", "A OneDrive library and a Microsoft Lists vote list are required."));
        foreach (var value in configuration.ResourceUrls)
        {
            if (!TrustedNavigation.TryHttps(value, out var uri) || !TrustedNavigation.IsResourceHost(uri.Host))
                throw new InvalidDataException(L.T("Verwende vollständige HTTPS-Freigabelinks von OneDrive for Business oder Microsoft Lists.", "Use full HTTPS sharing links from OneDrive for Business or Microsoft Lists."));
        }
        if (configuration.RegistrationUrl.Length != 0 && (!TrustedNavigation.TryHttps(configuration.RegistrationUrl, out var registration) || !TrustedNavigation.IsResourceHost(registration.IdnHost)))
            throw new InvalidDataException(L.T("Die Registrierung benötigt einen gültigen OneDrive-Dateianforderungslink.", "Registration needs a valid OneDrive file request link."));
        return configuration;
    }

    public static WorkspaceConfiguration Load(string path)
    {
        using var stream = File.OpenRead(path);
        return (JsonSerializer.Deserialize<WorkspaceConfiguration>(stream, Json) ??
            throw new InvalidDataException(L.T("Die DHN-Konfiguration ist leer.", "The DHN configuration is empty."))).Validate();
    }

    public static WorkspaceConfiguration? Embedded()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("DHN.Launcher.workspace.json");
        return stream == null ? null : JsonSerializer.Deserialize<WorkspaceConfiguration>(stream, Json)?.Validate();
    }

    public WorkspaceConfiguration WithEmbeddedDefaults()
    {
        var embedded = Embedded();
        bool sameWorkspace = embedded != null && Uri.TryCreate(VotesUrl, UriKind.Absolute, out var current) &&
            Uri.TryCreate(embedded.VotesUrl, UriKind.Absolute, out var reference) &&
            current.GetLeftPart(UriPartial.Path).Equals(reference.GetLeftPart(UriPartial.Path), StringComparison.OrdinalIgnoreCase);
        if (!sameWorkspace || embedded == null) return this;
        var result = RegistrationUrl.Length == 0 ? this with { RegistrationUrl = embedded.RegistrationUrl } : this;
        if (Uri.TryCreate(LibraryUrl, UriKind.Absolute, out var library) &&
            library.IdnHost.Equals(new Uri(embedded.LibraryUrl).IdnHost, StringComparison.OrdinalIgnoreCase) &&
            library.Query.TrimStart('?').Split('&').Any(part => part.StartsWith("id=", StringComparison.OrdinalIgnoreCase) &&
                Uri.UnescapeDataString(part[3..]).EndsWith("/Documents/DHN Loadout - Test", StringComparison.OrdinalIgnoreCase)))
            result = result with { LibraryUrl = embedded.LibraryUrl };
        return result;
    }

    public void Save(string path)
    {
        var validated = Validate();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(validated, Json));
        Compat.MoveOverwrite(temporary, path);
    }
}

internal sealed class TrustedNavigation
{
    private readonly HashSet<string> workspaceHosts = new(StringComparer.OrdinalIgnoreCase);

    public TrustedNavigation(WorkspaceConfiguration configuration)
    {
        foreach (var url in configuration.ResourceUrls)
        {
            if (!TryHttps(url, out var uri)) continue;
            workspaceHosts.Add(uri.IdnHost);
            // OneDrive and SharePoint often redirect between the same tenant's two hosts.
            if (uri.IdnHost.EndsWith(".sharepoint.com", StringComparison.OrdinalIgnoreCase))
            {
                var tenant = uri.IdnHost[..^".sharepoint.com".Length];
                if (!tenant.Contains('.'))
                {
                    var root = tenant.EndsWith("-my", StringComparison.OrdinalIgnoreCase) ? tenant[..^3] : tenant;
                    if (root.Length > 0)
                    {
                        workspaceHosts.Add(root + ".sharepoint.com");
                        workspaceHosts.Add(root + "-my.sharepoint.com");
                    }
                }
            }
        }
    }

    public static bool TryHttps(string? value, out Uri uri)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var parsed) && parsed.Scheme == Uri.UriSchemeHttps &&
            string.IsNullOrEmpty(parsed.UserInfo) && parsed.IsDefaultPort && parsed.HostNameType == UriHostNameType.Dns)
        {
            uri = parsed;
            return true;
        }
        uri = null!;
        return false;
    }

    private static bool IsDomain(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

    public static bool IsResourceHost(string host) => IsDomain(host, "sharepoint.com") ||
        host.Equals("lists.microsoft.com", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("1drv.ms", StringComparison.OrdinalIgnoreCase);

    private static bool IsMicrosoftAuthOrService(string host) =>
        IsDomain(host, "microsoftonline.com") || IsDomain(host, "msauth.net") ||
        IsDomain(host, "msftauth.net") || IsDomain(host, "msauthimages.net") ||
        IsDomain(host, "msftauthimages.net") || IsDomain(host, "office.com") ||
        IsDomain(host, "office365.com") || IsDomain(host, "microsoft365.com") ||
        IsDomain(host, "cloud.microsoft") || IsDomain(host, "sharepointonline.com") ||
        host.Equals("login.live.com", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("account.live.com", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("account.microsoft.com", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("login.microsoft.com", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("login.windows.net", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("lists.microsoft.com", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("1drv.ms", StringComparison.OrdinalIgnoreCase);

    // Pages where the person has to do something for the sign-in. Everything else stays hidden behind the launcher.
    public static bool IsSignInPage(string value) => TryHttps(value, out var uri) &&
        (IsDomain(uri.IdnHost, "microsoftonline.com") ||
         uri.IdnHost.ToLowerInvariant() is "login.live.com" or "account.live.com" or "account.microsoft.com" or "login.microsoft.com" or "login.windows.net");

    public bool AllowsNavigation(string value)
    {
        if (value is "about:blank" or "about:srcdoc") return true;
        return TryHttps(value, out var uri) && (workspaceHosts.Contains(uri.IdnHost) || IsMicrosoftAuthOrService(uri.IdnHost));
    }

    public bool AllowsDownload(string value)
    {
        if (value.StartsWith("blob:", StringComparison.Ordinal)) value = value[5..];
        return TryHttps(value, out var uri) && (workspaceHosts.Contains(uri.IdnHost) ||
            IsDomain(uri.IdnHost, "1drv.com") || IsDomain(uri.IdnHost, "sharepointonline.com") ||
            IsMicrosoftAuthOrService(uri.IdnHost));
    }
}
