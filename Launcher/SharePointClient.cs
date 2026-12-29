using System.IO;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace DHN.Launcher;

internal sealed record SharePointField(string Name, string Title, string Type);
internal sealed record SharePointItem(int Id, string Title, string ETag, string EntityType, JsonElement Data);
internal sealed record SharePointList(string Api, IReadOnlyList<SharePointField> Fields, IReadOnlyList<SharePointItem> Items);
internal sealed record SharePointFile(string Name, string ServerPath, long Length);
internal sealed record SharePointItemRights(bool CanEdit, bool CanDelete, bool Verified);
internal enum CommunityKind { Suggestions, Info, Installations, Chat, Votes, Comments, Requests, Names, Presence }
// Author and Created are stamped by SharePoint and cannot be chosen by the participant who writes the entry.
internal sealed record CommunityEntry(int Id, string Title, string Text, string GameId, string Version, string Source, int AuthorId, string AuthorName, DateTime CreatedUtc, string Target = "", string Folder = "");
internal sealed class SharePointRequestException(int status, string detail = "") : IOException(L.T($"Der Workspace konnte nicht geladen werden (REST-Status {status}).", $"The workspace could not be loaded (REST status {status}).") + (detail.Length == 0 ? "" : " " + detail))
{
    public int StatusCode { get; } = status;
}

// The authenticated Microsoft session remains inside WebView2. REST calls target only
// the configured SharePoint origin, and neither cookies nor access tokens are exported.
internal sealed partial class SharePointClient(CoreWebView2 browser)
{
    private readonly SemaphoreSlim requestGate = new(1, 1);

    private async Task<JsonElement> RequestAsync(Uri endpoint, string method = "GET", object? body = null,
        string? digest = null, string? etag = null, byte[]? binary = null, string? methodOverride = null, bool graphJson = false, bool readImage = false)
    {
        await requestGate.WaitAsync();
        try
        {
            if (!TrustedNavigation.TryHttps(browser.Source, out Uri source) ||
                source.IdnHost != endpoint.IdnHost || !endpoint.IdnHost.EndsWith(".sharepoint.com", StringComparison.OrdinalIgnoreCase) ||
                !endpoint.AbsolutePath.Contains("/_api/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(L.T("Die Anmeldung beim DHN-Workspace fehlt.", "Not signed in to the DHN workspace."));

            string nonce = Guid.NewGuid().ToString("N");
            var result = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Receive(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
            {
                if (!TrustedNavigation.TryHttps(args.Source, out Uri from) || from.IdnHost != endpoint.IdnHost) return;
                try
                {
                    using var document = JsonDocument.Parse(args.WebMessageAsJson);
                    var message = document.RootElement;
                    if (!message.TryGetProperty("nonce", out var key) || key.GetString() != nonce) return;
                    result.TrySetResult(message.Clone());
                }
                catch (JsonException) { }
            }
            browser.WebMessageReceived += Receive;
            browser.Settings.IsWebMessageEnabled = true;
            try
            {
                string payload = JsonSerializer.Serialize(new { nonce, url = endpoint.AbsoluteUri, method, body, digest, etag,
                    binary = binary == null ? null : Convert.ToBase64String(binary), methodOverride, graphJson, readImage });
                string script = """
                    (async (request) => {
                      const send = value => window.chrome.webview.postMessage({nonce: request.nonce, ...value});
                      if (location.origin !== new URL(request.url).origin) { send({status: 0}); return; }
                      try {
                        const headers = {Accept: request.graphJson ? 'application/json' : 'application/json;odata=verbose'};
                        if (request.body !== null) headers['Content-Type'] = request.graphJson ? 'application/json' : 'application/json;odata=verbose';
                        if (request.binary !== null) headers['Content-Type'] = 'application/octet-stream';
                        if (request.digest !== null) headers['X-RequestDigest'] = request.digest;
                        if (request.etag !== null) headers['IF-MATCH'] = request.etag;
                        if (request.methodOverride !== null || request.etag !== null) headers['X-HTTP-Method'] = request.methodOverride ?? 'MERGE';
                        const response = await fetch(request.url, {method:request.method, headers, credentials:'same-origin',
                            redirect:'error', body:request.binary !== null ? Uint8Array.from(atob(request.binary), c => c.charCodeAt(0)) :
                            request.body === null ? undefined : JSON.stringify(request.body)});
                        if (request.readImage && response.ok) {
                          const bytes = new Uint8Array(await response.arrayBuffer());
                          if (bytes.length > 1048576) { send({status:413}); return; }
                          let binary = '';
                          for (let i=0; i<bytes.length; i+=8192) binary += String.fromCharCode(...bytes.subarray(i,i+8192));
                          send({status:response.status, data:JSON.stringify({image:btoa(binary)})}); return;
                        }
                        const data = await response.text();
                        if (data.length > 2000000) { send({status: 413}); return; }
                        send({status:response.status, data});
                      } catch { send({status:0}); }
                    })
                    """ + "(" + payload + ");";
                await browser.ExecuteScriptAsync(script);
                var response = await result.Task.WaitAsync(binary == null ? TimeSpan.FromSeconds(25) : TimeSpan.FromMinutes(3));
                int status = response.GetProperty("status").GetInt32();
                if (status is 401 or 403) throw new UnauthorizedAccessException(L.T($"Microsoft verweigert den Zugriff auf diese Ressource (HTTP {status}).", $"Microsoft denies access to this resource (HTTP {status})."));
                if (status == 412) throw new IOException(L.T("Der Datensatz wurde inzwischen geändert. Bitte aktualisieren.", "The entry has changed in the meantime. Please refresh."));
                string data = response.TryGetProperty("data", out var rawData) ? rawData.GetString() ?? "" : "";
                if (status is < 200 or >= 300) throw new SharePointRequestException(status, ReadError(data));
                if (data.Length == 0) return default;
                using var json = JsonDocument.Parse(data);
                return (json.RootElement.TryGetProperty("d", out var wrapped) ? wrapped : json.RootElement).Clone();
            }
            finally
            {
                browser.WebMessageReceived -= Receive;
                browser.Settings.IsWebMessageEnabled = false;
            }
        }
        finally { requestGate.Release(); }
    }

    private static string ReadError(string data)
    {
        try
        {
            using var json = JsonDocument.Parse(data);
            if (!json.RootElement.TryGetProperty("error", out var error) && !json.RootElement.TryGetProperty("odata.error", out error)) return "";
            string detail = error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object ? Text(message, "value") : Text(error, "message");
            detail = string.Join(" ", detail.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
            return detail.Length <= 500 ? detail : detail[..500];
        }
        catch (JsonException) { return ""; }
    }

    private static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
    private static string Parameter(string value) => Uri.EscapeDataString(Quote(value));
    private static (string Web, string Path) ListLocation(string url)
    {
        if (!TrustedNavigation.TryHttps(url, out Uri uri)) throw new InvalidDataException(L.T("Ungültiger Listenlink.", "Invalid list link."));
        string path = Uri.UnescapeDataString(uri.AbsolutePath);
        int listMarker = path.IndexOf("/Lists/", StringComparison.OrdinalIgnoreCase);
        int end = listMarker < 0 ? -1 : path.IndexOf('/', listMarker + 7);
        if (listMarker < 0 || end < 0) throw new InvalidDataException(L.T("Bitte den vollständigen Link zur Listenansicht hinterlegen.", "Please enter the full link to the list view."));
        return (uri.GetLeftPart(UriPartial.Authority) + path[..listMarker], path[..end]);
    }

    private static Uri ListEndpoint(string url, string suffix, string query = "")
    {
        var (web, path) = ListLocation(url);
        string title = path[(path.LastIndexOf('/') + 1)..];
        if (CommunityLists.Any(entry => entry.Name == title))
            return new Uri(web + "/_api/web/lists/GetByTitle(@p)" + suffix + "?@p=" + Parameter(title) + query);
        return new Uri(web + "/_api/web/GetList(@p)" + suffix + "?@p=" + Parameter(path) + query);
    }

    internal static readonly (CommunityKind Kind, string Name)[] CommunityLists =
    {
        (CommunityKind.Suggestions, "DHN-Spielvorschlaege"), (CommunityKind.Info, "DHN-LAN-Infos"),
        (CommunityKind.Installations, "DHN-Installationen"), (CommunityKind.Chat, "DHN-Chat"), (CommunityKind.Votes, "DHN-Stimmen"),
        (CommunityKind.Comments, "DHN-Kommentare"), (CommunityKind.Requests, "DHN-Dateiauftraege"), (CommunityKind.Names, "DHN-Namen"), (CommunityKind.Presence, "DHN-Online")
    };

    public static string CommunityListName(CommunityKind kind) => CommunityLists.Single(entry => entry.Kind == kind).Name;

    public static string CommunityListUrl(WorkspaceConfiguration config, CommunityKind kind)
    {
        string configured = kind switch { CommunityKind.Suggestions => config.SuggestionsUrl, CommunityKind.Info => config.InfoUrl, _ => "" };
        if (configured.Length != 0) return configured;
        var (web, _) = ListLocation(config.VotesUrl);
        return web + "/Lists/" + CommunityListName(kind) + "/AllItems.aspx";
    }

    private async Task<IReadOnlyList<SharePointField>> ReadFieldsAsync(string url)
    {
        var fieldData = await RequestAsync(ListEndpoint(url, "/fields", "&$select=Title,InternalName,TypeAsString,Hidden"));
        return fieldData.GetProperty("results").EnumerateArray()
            .Where(field => !field.GetProperty("Hidden").GetBoolean() || CatalogMetadataFields.Any(entry =>
                entry.Key.Equals(Text(field, "InternalName"), StringComparison.OrdinalIgnoreCase) || entry.Title.Equals(Text(field, "Title"), StringComparison.OrdinalIgnoreCase) || entry.Key.Equals(Text(field, "Title"), StringComparison.OrdinalIgnoreCase)))
            .Select(field => new SharePointField(Text(field, "InternalName"), Text(field, "Title"), Text(field, "TypeAsString")))
            .Where(field => field.Name == "Title" || System.Text.RegularExpressions.Regex.IsMatch(field.Name, "^field_[0-9]+$") ||
                System.Text.RegularExpressions.Regex.IsMatch(field.Name, "^Game[0-9]{2}$") || field.Name == "DhnDescription" ||
                CatalogMetadataFields.Any(entry => entry.Key.Equals(field.Name, StringComparison.OrdinalIgnoreCase) || entry.Title.Equals(field.Title, StringComparison.OrdinalIgnoreCase) || entry.Key.Equals(field.Title, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    private static readonly (string Key, string Title)[] CatalogMetadataFields =
        { ("DhnStartExe", "Start-EXE"), ("DhnCover", "DHN Cover"), ("DhnInstallMode", "Installationsart"), ("DhnPackagePath", "DHN Paketpfad"), ("DhnCoverFit", "DHN Bildausschnitt"), ("DhnCdKey", "DHN CD-Key"), ("DhnKeyPath", "DHN Registry-Pfad"), ("DhnKeyName", "DHN Registry-Wert"), ("DhnPatches", "DHN Patches") };

    private static SharePointField? FindMetadataField(IReadOnlyList<SharePointField> fields, string key)
    {
        var metadata = CatalogMetadataFields.Single(entry => entry.Key == key);
        return fields.FirstOrDefault(field => field.Name.Equals(key, StringComparison.OrdinalIgnoreCase)) ??
            fields.FirstOrDefault(field => field.Title.Equals(metadata.Title, StringComparison.OrdinalIgnoreCase) || field.Title.Equals(key, StringComparison.OrdinalIgnoreCase));
    }

    public static string Metadata(SharePointItem item, SharePointList list, string key)
    {
        var field = FindMetadataField(list.Fields, key);
        return field == null ? "" : Text(item.Data, field.Name);
    }

    public async Task<SharePointList> ReadListAsync(string url)
    {
        var fields = await ReadFieldsAsync(url);
        string query = "&$top=500&$select=Id," + string.Join(",", fields.Select(field => field.Name));
        var listData = await RequestAsync(ListEndpoint(url, "/items", query));
        if (listData.TryGetProperty("__next", out _)) throw new InvalidDataException(L.T("Der DHN-Katalog enthält mehr als 500 Einträge.", "The DHN catalog has more than 500 entries."));
        var items = listData.GetProperty("results").EnumerateArray().Select(item => new SharePointItem(
            item.GetProperty("Id").GetInt32(), Text(item, "Title"), Text(item.GetProperty("__metadata"), "etag"),
            Text(item.GetProperty("__metadata"), "type"), item.Clone())).ToArray();
        return new SharePointList(url, fields, items);
    }

    public async Task<SharePointItemRights> GetItemRightsAsync(string url, int id)
    {
        try
        {
            var data = await RequestAsync(ListEndpoint(url, $"/items({id})/EffectiveBasePermissions"));
            if (data.TryGetProperty("EffectiveBasePermissions", out var nested)) data = nested;
            if (!ulong.TryParse(Text(data, "Low"), out ulong low)) throw new InvalidDataException(L.T("Microsoft hat keine auswertbaren Elementrechte übermittelt.", "Microsoft returned no usable item permissions."));
            return new SharePointItemRights((low & 4) != 0, (low & 8) != 0, true);
        }
        catch (UnauthorizedAccessException) { return new SharePointItemRights(false, false, false); }
    }

    public async Task<int> ReadCurrentUserIdAsync(string listUrl)
    {
        var (web, _) = ListLocation(listUrl);
        var user = await RequestAsync(new Uri(web + "/_api/web/currentuser?$select=Id"));
        return user.GetProperty("Id").GetInt32();
    }

    // One vote per person: only the newest entry of each author counts, an entry without game withdraws the vote.
    // Because SharePoint stamps the author, adding several entries never yields more than one vote.
    public static IReadOnlyDictionary<int, CommunityEntry> CurrentVotes(IEnumerable<CommunityEntry> entries) => entries
        .Where(entry => entry.AuthorId != 0).GroupBy(entry => entry.AuthorId).Select(group => group.MaxBy(entry => entry.Id)!)
        .Where(entry => entry.GameId.Length != 0).ToDictionary(entry => entry.AuthorId);

    // Crew names: the admin keeps one entry per Microsoft account (newest wins), so everyone sees the
    // participant name instead of the Microsoft account name. Guests can only read this list.
    // The admin writes this name when someone leaves the crew; the list is append-only, so the newest entry wins.
    public const string RemovedName = "~";

    public static Dictionary<int, string> CurrentNames(IEnumerable<CommunityEntry> entries) => entries
        .Where(entry => int.TryParse(entry.Target, out _))
        .GroupBy(entry => int.Parse(entry.Target)).Select(group => (group.Key, Name: group.MaxBy(entry => entry.Id)!.Title.Trim()))
        .Where(entry => entry.Name.Length != 0 && entry.Name != RemovedName).ToDictionary(entry => entry.Key, entry => entry.Name);

    public async Task<Dictionary<int, string>> ReadNamesAsync(WorkspaceConfiguration config)
    {
        try { return CurrentNames(await ReadEntriesAsync(CommunityListUrl(config, CommunityKind.Names), CommunityKind.Names, 500)); }
        catch (Exception ex) when (ex is SharePointRequestException or UnauthorizedAccessException) { return new Dictionary<int, string>(); }
    }

    public async Task AddSuggestionAsync(SharePointList list, string title, string description)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Length > 255 || description.Length > 4000) throw new InvalidDataException(L.T("Bitte Titel und Beschreibung prüfen.", "Please check title and description."));
        string type = Text(await RequestAsync(ListEndpoint(list.Api, "", "&$select=ListItemEntityTypeFullName")), "ListItemEntityTypeFullName");
        var field = list.Fields.FirstOrDefault(field => field.Title == "Beschreibung" || field.Name == "DhnDescription");
        if (field == null) throw new InvalidDataException(L.T("Die Vorschlagsliste ist noch nicht eingerichtet.", "The suggestion list is not set up yet."));
        var (web, _) = ListLocation(list.Api);
        var context = await RequestAsync(new Uri(web + "/_api/contextinfo"), "POST");
        await RequestAsync(ListEndpoint(list.Api, "/items"), "POST", new Dictionary<string, object> { ["__metadata"] = new { type }, ["Title"] = title, [field.Name] = description }, Text(context.GetProperty("GetContextWebInformation"), "FormDigestValue"));
    }

    private static string[] EntryFields(CommunityKind kind) => kind switch
    {
        CommunityKind.Installations => new[] { "DhnGameId", "DhnVersion", "DhnSource" },
        CommunityKind.Votes => new[] { "DhnGameId" },
        CommunityKind.Comments => new[] { "DhnGameId", "DhnDescription" },
        CommunityKind.Requests => new[] { "DhnGameId", "DhnTarget", "DhnFolder", "DhnDescription" },
        CommunityKind.Names => new[] { "DhnTarget" },
        CommunityKind.Presence => new[] { "DhnGameId" },
        CommunityKind.Suggestions => Array.Empty<string>(), // its description field may carry another internal name
        _ => new[] { "DhnDescription" }
    };

    public async Task<IReadOnlyList<CommunityEntry>> ReadEntriesAsync(string url, CommunityKind kind, int top = 200, int afterId = 0, int beforeId = 0)
    {
        string select = string.Join(",", new[] { "Id", "Title", "Created", "Author/Id", "Author/Title" }.Concat(EntryFields(kind)));
        string query = $"&$select={select}&$expand=Author&$orderby=Id desc&$top={Compat.Clamp(top, 1, 500)}" + (afterId > 0 ? $"&$filter=Id gt {afterId}" : beforeId > 0 ? $"&$filter=Id lt {beforeId}" : "");
        var data = await RequestAsync(ListEndpoint(url, "/items", query));
        return data.GetProperty("results").EnumerateArray().Select(item =>
        {
            var author = item.TryGetProperty("Author", out var value) ? value : default;
            return new CommunityEntry(item.GetProperty("Id").GetInt32(), Text(item, "Title"), Text(item, "DhnDescription"),
                Text(item, "DhnGameId"), Text(item, "DhnVersion"), Text(item, "DhnSource"),
                author.ValueKind == JsonValueKind.Object && int.TryParse(Text(author, "Id"), out int authorId) ? authorId : 0,
                author.ValueKind == JsonValueKind.Object ? Text(author, "Title") : "",
                DateTime.TryParse(Text(item, "Created"), null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var created) ? created : DateTime.MinValue,
                Text(item, "DhnTarget"), Text(item, "DhnFolder"));
        }).ToArray();
    }

    public async Task AddEntryAsync(string url, CommunityKind kind, string title, IReadOnlyDictionary<string, string> values)
    {
        if (string.IsNullOrWhiteSpace(title) || values.Keys.Any(key => !EntryFields(kind).Contains(key)) || values.Values.Any(value => value.Length > 4000))
            throw new InvalidDataException(L.T("Ungültiger Eintrag.", "Invalid entry."));
        string type = Text(await RequestAsync(ListEndpoint(url, "", "&$select=ListItemEntityTypeFullName")), "ListItemEntityTypeFullName");
        if (type.Length == 0) throw new InvalidDataException(L.T("Diese Liste ist noch nicht eingerichtet.", "This list is not set up yet."));
        var (web, _) = ListLocation(url);
        var context = await RequestAsync(new Uri(web + "/_api/contextinfo"), "POST");
        title = title.Trim();
        var body = new Dictionary<string, object> { ["__metadata"] = new { type }, ["Title"] = title.Length <= 255 ? title : title[..255] };
        foreach (var (key, value) in values) body[key] = value;
        await RequestAsync(ListEndpoint(url, "/items"), "POST", body, Text(context.GetProperty("GetContextWebInformation"), "FormDigestValue"));
    }

    // Moves an entry to the recycle bin. SharePoint refuses this for anyone without delete rights on the list.
    public async Task RecycleEntryAsync(string url, int id)
    {
        var (web, _) = ListLocation(url);
        var context = await RequestAsync(new Uri(web + "/_api/contextinfo"), "POST");
        await RequestAsync(ListEndpoint(url, $"/items({id})/recycle"), "POST", digest: Text(context.GetProperty("GetContextWebInformation"), "FormDigestValue"));
    }

    public static string Text(JsonElement element, string property) => element.TryGetProperty(property, out var value) &&
        value.ValueKind != JsonValueKind.Null ? value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ToString() : "";

    public static string Value(SharePointItem item, SharePointList list, string title)
    {
        var field = list.Fields.FirstOrDefault(field => field.Title.Equals(title, StringComparison.OrdinalIgnoreCase) || (title == "Beschreibung" && field.Name == "DhnDescription"));
        return field == null ? "" : Text(item.Data, field.Name);
    }

    public async Task<IReadOnlyList<SharePointFile>> ReadFilesAsync(string libraryUrl, string listUrl)
    {
        var (web, _) = ListLocation(listUrl);
        var uri = new Uri(libraryUrl);
        string? folder = uri.Query.TrimStart('?').Split('&').Select(part => part.Split(new[] { '=' }, 2))
            .Where(parts => parts.Length == 2 && parts[0] == "id").Select(parts => Uri.UnescapeDataString(parts[1])).FirstOrDefault();
        if (folder == null || !folder.StartsWith(new Uri(web).AbsolutePath.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase) ||
            uri.IdnHost != new Uri(web).IdnHost) throw new InvalidDataException(L.T("Der OneDrive-Link muss den freigegebenen Ordnerpfad enthalten.", "The OneDrive link must contain the shared folder path."));
        var data = await RequestAsync(new Uri(web + "/_api/web/GetFolderByServerRelativePath(decodedurl=@p)/Files?@p=" +
            Parameter(folder) + "&$select=Name,ServerRelativeUrl,Length&$top=500"));
        if (data.TryGetProperty("__next", out _)) throw new InvalidDataException(L.T("Der Spieleordner enthält mehr als 500 Dateien.", "The games folder has more than 500 files."));
        return data.GetProperty("results").EnumerateArray().Select(item => new SharePointFile(Text(item, "Name"),
            Text(item, "ServerRelativeUrl"), long.TryParse(Text(item, "Length"), out long size) ? size : 0)).ToArray();
    }

    public static Uri DownloadUrl(string listUrl, SharePointFile file)
    {
        var (web, _) = ListLocation(listUrl);
        if (!file.ServerPath.StartsWith(new Uri(web).AbsolutePath.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(L.T("Die Datei liegt außerhalb des DHN-Workspaces.", "The file is outside the DHN workspace."));
        return new Uri(web + "/_layouts/15/download.aspx?SourceUrl=" + Uri.EscapeDataString(file.ServerPath));
    }

    public static Uri DownloadContentUrl(string listUrl, SharePointFile file)
    {
        var (web, _) = ListLocation(listUrl);
        if (!file.ServerPath.StartsWith(new Uri(web).AbsolutePath.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(L.T("Die Datei liegt außerhalb des DHN-Workspaces.", "The file is outside the DHN workspace."));
        return new Uri(web + "/_api/web/GetFileByServerRelativePath(decodedurl=@p)/$value?@p=" + Parameter(file.ServerPath));
    }

    public async Task<byte[]> ReadCoverAsync(string listUrl, SharePointFile file)
    {
        if (file.Length is <= 0 or > 1048576 || !IsCover(file.Name)) throw new InvalidDataException(L.T("Ungültiges Vorschaubild.", "Invalid cover image."));
        var (web, _) = ListLocation(listUrl);
        var data = await RequestAsync(new Uri(web + "/_api/web/GetFileByServerRelativePath(decodedurl=@p)/$value?@p=" + Parameter(file.ServerPath)), readImage: true);
        return Convert.FromBase64String(Text(data, "image"));
    }

    public static bool IsCover(string name) => name.StartsWith("dhn-cover-", StringComparison.OrdinalIgnoreCase) &&
        Path.GetExtension(name).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png";

    public static string FileLink(string listUrl, SharePointFile file) => new Uri(new Uri(listUrl).GetLeftPart(UriPartial.Authority) + string.Join("/", file.ServerPath.Split('/').Select(Uri.EscapeDataString))).AbsoluteUri;

    public static string DownloadLink(SharePointItem item, SharePointList list)
    {
        string package = Metadata(item, list, "DhnPackagePath");
        if (package.Length != 0) return package;
        var field = list.Fields.FirstOrDefault(field => field.Title == "Download");
        return field != null && item.Data.TryGetProperty(field.Name, out var value) && value.ValueKind == JsonValueKind.Object ? Text(value, "Url") : "";
    }
}
