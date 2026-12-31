using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

namespace DHN.Launcher;

internal sealed record AdminIdentity(int Id, string Name, string Email);
internal sealed record GameDetails(string Title, string Version, string Description, string Download, string Checksum, double SizeGb, string StartExe, string Cover, string InstallMode, string CoverFit = "", string CdKey = "", string KeyPath = "", string KeyName = "");
internal sealed record WorkspaceGuest(int Id, string Name, string Email);
internal sealed record ParticipantAccess(SharePointItem Item, IReadOnlyList<WorkspaceGuest> Voters);
internal sealed record UploadedFile(SharePointFile File, string Checksum);
internal sealed class GuestNotFoundException() : IOException(L.T("Dieses Konto wurde noch nicht im Workspace gefunden. Ein externer Gast muss zuerst von Microsoft eingeladen und bestätigt werden.", "This account was not found in the workspace yet. An external guest must be invited and confirmed by Microsoft first."));

internal sealed partial class SharePointClient
{
    private const string VoteRole = "DHN Abstimmen ohne Löschen";
    private const int ReadRoleId = 1073741826;
    private const ulong ManagePermissions = 1UL << 25;

    private static string WebUrl(string listUrl) => ListLocation(listUrl).Web;
    public static void ValidateAdminScope(WorkspaceConfiguration config)
    {
        string web = WebUrl(config.VotesUrl);
        if (WebUrl(config.CatalogUrl) != web) throw new InvalidDataException(L.T("Katalog und Abstimmungen müssen im selben DHN-Workspace liegen.", "Catalog and votes must be in the same DHN workspace."));
        _ = FolderPath(config.LibraryUrl, config.VotesUrl);
    }
    private static Uri WebEndpoint(string listUrl, string path) => new(WebUrl(listUrl) + "/_api/web/" + path);
    private static string FolderPath(string libraryUrl, string listUrl)
    {
        var uri = new Uri(libraryUrl);
        var web = new Uri(WebUrl(listUrl));
        string? path = uri.Query.TrimStart('?').Split('&').Select(part => part.Split(new[] { '=' }, 2))
            .Where(parts => parts.Length == 2 && parts[0] == "id").Select(parts => Uri.UnescapeDataString(parts[1])).FirstOrDefault();
        if (uri.IdnHost != web.IdnHost || path == null || !path.StartsWith(Uri.UnescapeDataString(web.AbsolutePath).TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(L.T("Der freigegebene DHN-Ordner liegt nicht in diesem Workspace.", "The shared DHN folder is not in this workspace."));
        return path.TrimEnd('/');
    }

    private async Task<string> DigestAsync(string listUrl)
    {
        var context = await RequestAsync(new Uri(WebUrl(listUrl) + "/_api/contextinfo"), "POST");
        return Text(context.GetProperty("GetContextWebInformation"), "FormDigestValue");
    }

    public async Task<AdminIdentity> ReadAdminIdentityAsync(string listUrl)
    {
        var user = await RequestAsync(WebEndpoint(listUrl, "currentuser?$select=Id,Title,Email,IsSiteAdmin"));
        var permissions = await RequestAsync(WebEndpoint(listUrl, "EffectiveBasePermissions"));
        if (permissions.TryGetProperty("EffectiveBasePermissions", out var nested)) permissions = nested;
        if (!ulong.TryParse(Text(permissions, "Low"), out ulong low) || (low & ManagePermissions) == 0)
            throw new UnauthorizedAccessException(L.T("Dieses Microsoft-Konto besitzt keine Verwaltungsrechte im DHN-Workspace.", "This Microsoft account has no admin rights in the DHN workspace."));
        return new AdminIdentity(user.GetProperty("Id").GetInt32(), Text(user, "Title"), Text(user, "Email"));
    }

    private async Task WriteItemAsync(SharePointList list, SharePointItem? item, Dictionary<string, object> values)
    {
        string type = item?.EntityType ?? Text(await RequestAsync(ListEndpoint(list.Api, "", "&$select=ListItemEntityTypeFullName")), "ListItemEntityTypeFullName");
        if (type.Length == 0) throw new InvalidDataException(L.T("Microsoft hat keinen Listenelementtyp geliefert.", "Microsoft returned no list item type."));
        values["__metadata"] = new { type };
        string digest = await DigestAsync(list.Api);
        if (item != null && (!list.Items.Contains(item) || string.IsNullOrEmpty(item.ETag))) throw new InvalidDataException(L.T("Der Datensatz muss aktualisiert werden.", "The entry needs to be refreshed."));
        await RequestAsync(ListEndpoint(list.Api, item == null ? "/items" : $"/items({item.Id})"), "POST", values, digest, item?.ETag);
    }

    public async Task SaveGameAsync(SharePointList list, SharePointItem? item, GameDetails game)
    {
        if (string.IsNullOrWhiteSpace(game.Title) || game.Title.Length > 255 || game.Version.Length > 255 || game.SizeGb < 0 || double.IsNaN(game.SizeGb) || double.IsInfinity(game.SizeGb))
            throw new InvalidDataException(L.T("Titel, Version und Dateigröße prüfen.", "Check title, version and file size."));
        if (game.Checksum.Length != 0 && (game.Checksum.Length != 64 || !game.Checksum.All(Uri.IsHexDigit)))
            throw new InvalidDataException(L.T("SHA-256 muss aus 64 Hexadezimalzeichen bestehen.", "SHA-256 must be 64 hex characters."));
        if (game.StartExe.Length > 255 || game.Cover.Length > 255 || game.CoverFit.Length > 64 || game.InstallMode is not ("" or "zip" or "setup"))
            throw new InvalidDataException(L.T("Installationsdaten prüfen.", "Check the install details."));
        if (game.StartExe.Length != 0 && (!game.StartExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || Path.IsPathRooted(game.StartExe) ||
            game.StartExe.Split('\\', '/').Any(part => part is ".." or "." or "" || part.Contains(':'))))
            throw new InvalidDataException(L.T("Bitte einen relativen EXE-Pfad innerhalb des Spielpakets eingeben.", "Enter a relative EXE path inside the game package."));
        if (game.CdKey.Length != 0 || game.KeyPath.Length != 0)
        {
            var entry = CdKeyEntry.Parse(game.KeyPath, game.KeyName, game.CdKey);
            game = game with { CdKey = entry.Key, KeyPath = entry.Path, KeyName = entry.ValueName };
        }
        list = await EnsureMetadataFieldsAsync(list);
        var fields = list.Fields;
        var values = new Dictionary<string, object> { ["Title"] = game.Title.Trim() };
        foreach (var (key, value) in new[] { ("DhnStartExe", game.StartExe), ("DhnCover", game.Cover), ("DhnInstallMode", game.InstallMode), ("DhnPackagePath", game.Download), ("DhnCoverFit", game.CoverFit), ("DhnCdKey", game.CdKey), ("DhnKeyPath", game.KeyPath), ("DhnKeyName", game.KeyName) })
        {
            var field = FindMetadataField(fields, key) ?? throw new InvalidDataException(L.T($"Microsoft hat die Katalogspalte {key} nicht bereitgestellt.", $"Microsoft did not provide the catalog column {key}."));
            if (field.Type is not ("Text" or "Note")) throw new InvalidDataException(L.T($"Die Katalogspalte {field.Title} hat einen unerwarteten Typ.", $"The catalog column {field.Title} has an unexpected type."));
            values[field.Name] = value;
        }
        void Set(string title, object value)
        {
            var field = list.Fields.FirstOrDefault(field => field.Title.Equals(title, StringComparison.OrdinalIgnoreCase));
            if (field == null) throw new InvalidDataException(L.T($"Die Katalogspalte {title} fehlt.", $"The catalog column {title} is missing."));
            if (field.Type == "Text" && value is string text && text.Length > 255) throw new InvalidDataException(L.T($"Die Katalogspalte {title} erlaubt höchstens 255 Zeichen.", $"The catalog column {title} allows at most 255 characters."));
            values[field.Name] = value;
        }
        Set("Version", game.Version); Set("Beschreibung", game.Description); Set("SHA256", game.Checksum); Set("GroesseGB", game.SizeGb);
        if (!string.IsNullOrEmpty(game.Download))
        {
            if (!TrustedNavigation.TryHttps(game.Download, out var link) || link.IdnHost != new Uri(WebUrl(list.Api)).IdnHost)
                throw new InvalidDataException(L.T("Der Downloadlink muss auf die konfigurierte Datei im DHN-Workspace verweisen.", "The download link must point to the configured file in the DHN workspace."));
            // SharePoint hyperlink columns have a 255-character URL limit; retain the complete link in the note field.
            if (game.Download.Length <= 255) Set("Download", new { __metadata = new { type = "SP.FieldUrlValue" }, Url = game.Download, Description = "Datei herunterladen" });
            else Set("Download", null!);
        }
        else Set("Download", null!);
        try { await WriteItemAsync(list, item, values); }
        catch (SharePointRequestException ex) { throw new IOException(L.T($"Der Spieleintrag konnte nicht gespeichert werden. {ex.Message}", $"The game entry could not be saved. {ex.Message}"), ex); }
    }

    // Reads the actual server schema, including columns created by an earlier interrupted save, and adds missing columns.
    private async Task<SharePointList> EnsureMetadataFieldsAsync(SharePointList list)
    {
        var fields = await ReadFieldsAsync(list.Api);
        foreach (var (key, title) in CatalogMetadataFields)
        {
            if (FindMetadataField(fields, key) != null) continue;
            try
            {
                // Stable, ASCII title and static name avoid SharePoint generating a different internal field name.
                await RequestAsync(ListEndpoint(list.Api, "/fields"), "POST",
                    new { __metadata = new { type = "SP.Field" }, Title = key, StaticName = key, FieldTypeKind = key is "DhnPackagePath" or "DhnPatches" ? 3 : 2, Required = false }, await DigestAsync(list.Api));
            }
            catch (SharePointRequestException ex) when (ex.StatusCode == 400)
            {
                // A concurrent/partially successful field creation can return 400; recover by reading its real name.
                fields = await ReadFieldsAsync(list.Api);
                if (FindMetadataField(fields, key) != null) continue;
                throw new IOException(L.T($"Die Katalogspalte '{title}' konnte nicht erstellt werden. {ex.Message}", $"The catalog column '{title}' could not be created. {ex.Message}"), ex);
            }
            fields = await ReadFieldsAsync(list.Api);
        }
        return list with { Fields = fields };
    }

    public async Task SavePatchesAsync(SharePointList list, SharePointItem item, IReadOnlyList<GamePatch> patches)
    {
        string text = GamePatch.Serialize(patches);
        var extended = await EnsureMetadataFieldsAsync(list);
        var field = FindMetadataField(extended.Fields, "DhnPatches")!;
        if (field.Type != "Note") throw new InvalidDataException(L.T($"Die Katalogspalte {field.Title} hat einen unerwarteten Typ.", $"The catalog column {field.Title} has an unexpected type."));
        await WriteItemAsync(extended, item, new Dictionary<string, object> { [field.Name] = text });
    }

    public async Task RecycleItemAsync(SharePointList list, SharePointItem item)
    {
        if (!list.Items.Contains(item)) throw new InvalidDataException(L.T("Der Eintrag gehört nicht zur aktuellen Liste.", "The entry does not belong to the current list."));
        await RequestAsync(ListEndpoint(list.Api, $"/items({item.Id})/recycle()"), "POST", digest: await DigestAsync(list.Api));
    }

    public Task RenameParticipantAsync(SharePointList list, SharePointItem item, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255) throw new InvalidDataException(L.T("Teilnehmername erforderlich.", "Participant name required."));
        return WriteItemAsync(list, item, new Dictionary<string, object> { ["Title"] = name.Trim() });
    }

    public async Task<SharePointItem> CreateParticipantAsync(SharePointList list, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255) throw new InvalidDataException(L.T("Teilnehmername erforderlich.", "Participant name required."));
        if (list.Items.Any(row => row.Title.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException(L.T("Der Teilnehmername existiert bereits.", "That participant name already exists."));
        var values = new Dictionary<string, object> { ["Title"] = name.Trim() };
        foreach (var field in list.Fields.Where(field => field.Type == "Number")) values[field.Name] = 0;
        await WriteItemAsync(list, null, values);
        var refreshed = await ReadListAsync(list.Api);
        return refreshed.Items.Single(row => row.Title.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private static Uri FileEndpoint(string listUrl, string path, string suffix) => new(WebUrl(listUrl) + "/_api/web/GetFileByServerRelativePath(decodedurl=@p)" + suffix + "?@p=" + Parameter(path));

    public Task<UploadedFile> UploadFileAsync(string listUrl, string libraryUrl, string localPath, IProgress<double> progress, CancellationToken cancellationToken) =>
        UploadToFolderAsync(listUrl, FolderPath(libraryUrl, listUrl), localPath, progress, cancellationToken, overwrite: false);

    public Task<UploadedFile> UploadPatchAsync(string listUrl, string libraryUrl, string localPath, IProgress<double> progress, CancellationToken cancellationToken) =>
        UploadToFolderAsync(listUrl, FolderPath(libraryUrl, listUrl), localPath, progress, cancellationToken, overwrite: true);

    // Chunked upload into a folder of the workspace. Large files are staged under a temporary name and moved
    // into place at the end, so an interrupted upload never leaves a half-written file under the real name.
    public async Task<UploadedFile> UploadToFolderAsync(string listUrl, string folder, string localPath, IProgress<double> progress, CancellationToken cancellationToken, bool overwrite)
    {
        string name = Path.GetFileName(localPath);
        if (name.Length == 0 || name.StartsWith(".dhn-upload-", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(L.T("Ungültiger Dateiname.", "Invalid file name."));
        if (!folder.StartsWith(Uri.UnescapeDataString(new Uri(WebUrl(listUrl)).AbsolutePath).TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(L.T("Der Zielordner liegt außerhalb des DHN-Workspaces.", "The target folder is outside the DHN workspace."));
        using var stream = File.OpenRead(localPath);
        const int chunkSize = 4 * 1024 * 1024;
        using var hash = new IncrementalSha256();
        string digest = await DigestAsync(listUrl);
        string target = folder + "/" + name;
        Uri Add(string fileName) => new(WebUrl(listUrl) + "/_api/web/GetFolderByServerRelativePath(decodedurl=@p)/Files/AddUsingPath(decodedurl=@n,overwrite=" + (overwrite ? "true" : "false") + ")?@p=" + Parameter(folder) + "&@n=" + Parameter(fileName));
        if (stream.Length <= chunkSize)
        {
            var bytes = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(bytes, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            hash.AppendData(bytes);
            await RequestAsync(Add(name), "POST", digest: digest, binary: bytes);
        }
        else
        {
            string temporaryName = ".dhn-upload-" + Guid.NewGuid().ToString("N") + ".tmp";
            string temporary = folder + "/" + temporaryName;
            Guid uploadId = Guid.NewGuid();
            bool staged = false;
            try
            {
                await RequestAsync(Add(temporaryName), "POST", digest: digest, binary: Array.Empty<byte>());
                staged = true;
                long offset = 0;
                while (offset < stream.Length)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var bytes = new byte[(int)Math.Min(chunkSize, stream.Length - offset)];
                    await stream.ReadExactlyAsync(bytes, cancellationToken);
                    hash.AppendData(bytes);
                    bool final = offset + bytes.Length == stream.Length;
                    string op = offset == 0 ? $"/StartUpload(uploadId=guid'{uploadId}')" :
                        $"/{(final ? "FinishUpload" : "ContinueUpload")}(uploadId=guid'{uploadId}',fileOffset={offset.ToString(CultureInfo.InvariantCulture)})";
                    digest = await DigestAsync(listUrl);
                    var result = await RequestAsync(FileEndpoint(listUrl, temporary, op), "POST", digest: digest, binary: bytes);
                    offset += bytes.Length;
                    if (!final && (!long.TryParse(Text(result, offset == bytes.Length ? "StartUpload" : "ContinueUpload"), out long confirmed) || confirmed != offset))
                        throw new IOException(L.T("Microsoft hat den erwarteten Upload-Fortschritt nicht bestätigt.", "Microsoft did not confirm the expected upload progress."));
                    progress.Report(100d * offset / stream.Length);
                }
                cancellationToken.ThrowIfCancellationRequested();
                string destination = WebUrl(listUrl) + "/_api/web/GetFileByServerRelativePath(decodedurl=@p)/MoveTo(newurl=@n,flags=" + (overwrite ? "1" : "0") + ")?@p=" + Parameter(temporary) + "&@n=" + Parameter(target);
                await RequestAsync(new Uri(destination), "POST", digest: await DigestAsync(listUrl));
                staged = false;
            }
            catch
            {
                if (staged)
                {
                    try { await RequestAsync(FileEndpoint(listUrl, temporary, "/CancelUpload(uploadId=guid'" + uploadId + "')"), "POST", digest: await DigestAsync(listUrl)); } catch (Exception) { }
                    try { await RequestAsync(FileEndpoint(listUrl, temporary, "/Recycle()"), "POST", digest: await DigestAsync(listUrl)); }
                    catch (Exception) { throw new IOException(L.T("Der Upload wurde unterbrochen. Die temporäre DHN-Datei muss in der Dateiverwaltung überprüft werden.", "The upload was interrupted. Check the temporary DHN file in the file manager.")); }
                }
                throw;
            }
        }
        progress.Report(100);
        return new UploadedFile(new SharePointFile(name, target, stream.Length), Compat.ToHex(hash.GetHashAndReset()));
    }

    public async Task RecycleFileAsync(string listUrl, string libraryUrl, SharePointFile file)
    {
        string expected = FolderPath(libraryUrl, listUrl) + "/" + file.Name;
        if (!expected.Equals(file.ServerPath, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(L.T("Die Datei liegt außerhalb des DHN-Ordners.", "The file is outside the DHN folder."));
        await RequestAsync(FileEndpoint(listUrl, file.ServerPath, "/Recycle()"), "POST", digest: await DigestAsync(listUrl));
    }

    private async Task<int> VoteRoleIdAsync(string listUrl)
    {
        var role = await RequestAsync(WebEndpoint(listUrl, "roledefinitions/getbyname(@p)?@p=" + Parameter(VoteRole) + "&$select=Id,BasePermissions"));
        var low = role.GetProperty("BasePermissions");
        if (!ulong.TryParse(Text(low, "Low"), out ulong mask) || (mask & 4) == 0 || (mask & (2 | 8 | ManagePermissions)) != 0)
            throw new InvalidDataException(L.T("Die DHN-Abstimmungsrolle ist nicht sicher konfiguriert.", "The DHN voting role is not configured safely."));
        return role.GetProperty("Id").GetInt32();
    }

    private static string AppendQuery(Uri endpoint, string query) => endpoint.AbsoluteUri + (endpoint.Query.Length == 0 ? "?" : "&") + query;
    private static Uri Child(Uri endpoint, string suffix) => new(endpoint.GetLeftPart(UriPartial.Path) + suffix + endpoint.Query);
    private async Task<JsonElement[]> ReadAssignmentsAsync(Uri resource)
    {
        var data = await RequestAsync(new Uri(AppendQuery(Child(resource, "/roleassignments"), "$expand=Member,RoleDefinitionBindings&$select=PrincipalId,Member/Id,Member/Title,Member/Email,RoleDefinitionBindings/Id,RoleDefinitionBindings/Name")));
        return data.GetProperty("results").EnumerateArray().Select(entry => entry.Clone()).ToArray();
    }

    private static WorkspaceGuest Guest(JsonElement assignment)
    {
        var member = assignment.GetProperty("Member");
        return new WorkspaceGuest(member.GetProperty("Id").GetInt32(), Text(member, "Title"), Text(member, "Email"));
    }
    private static IEnumerable<int> Roles(JsonElement assignment) => assignment.GetProperty("RoleDefinitionBindings").GetProperty("results")
        .EnumerateArray().Select(role => role.GetProperty("Id").GetInt32());

    public async Task<IReadOnlyList<ParticipantAccess>> ReadParticipantsAsync(SharePointList list)
    {
        int voteRole = await VoteRoleIdAsync(list.Api);
        var result = new List<ParticipantAccess>();
        foreach (var item in list.Items)
        {
            var assignments = await ReadAssignmentsAsync(ListEndpoint(list.Api, $"/items({item.Id})"));
            var voters = assignments.Where(assignment => Roles(assignment).Contains(voteRole) || Roles(assignment).Contains(1073741827))
                .Select(Guest).ToArray();
            result.Add(new ParticipantAccess(item, voters));
        }
        return result;
    }

    public async Task<WorkspaceGuest> FindGuestAsync(string listUrl, string email)
    {
        if (!Compat.TryCreateMail(email, out var address) || !address.Address.Equals(email, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(L.T("Gültige E-Mail-Adresse eingeben.", "Enter a valid email address."));
        try
        {
            var data = await RequestAsync(WebEndpoint(listUrl, "siteusers/getbyemail(@p)?@p=" + Parameter(email) + "&$select=Id,Title,Email,IsSiteAdmin"));
            if (data.GetProperty("IsSiteAdmin").GetBoolean()) throw new UnauthorizedAccessException(L.T("Der Workspace-Besitzer kann nicht als Teilnehmer berechtigt werden.", "The workspace owner cannot be added as a participant."));
            if (!Text(data, "Email").Equals(email, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(L.T("Microsoft hat eine abweichende Identität geliefert.", "Microsoft returned a different identity."));
            return new WorkspaceGuest(data.GetProperty("Id").GetInt32(), Text(data, "Title"), Text(data, "Email"));
        }
        catch (SharePointRequestException ex) when (ex.StatusCode is 400 or 404) { throw new GuestNotFoundException(); }
    }

    public async Task InviteGuestAsync(WorkspaceConfiguration config, string email)
    {
        if (!Compat.TryCreateMail(email, out var address) || !address.Address.Equals(email, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(L.T("Gültige E-Mail-Adresse eingeben.", "Enter a valid email address."));
        string web = WebUrl(config.VotesUrl);
        string folder = FolderPath(config.LibraryUrl, config.VotesUrl);
        var folderInfo = await RequestAsync(new Uri(web + "/_api/web/GetFolderByServerRelativePath(decodedurl=@p)/ListItemAllFields?@p=" + Parameter(folder) + "&$select=Id,FileRef"));
        string prefix = Uri.UnescapeDataString(new Uri(web).AbsolutePath) + "/Documents/";
        if (!folder.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(L.T("Einladungen sind für den persönlichen OneDrive-Spieleordner vorgesehen.", "Invitations are meant for the personal OneDrive games folder."));
        if (!Text(folderInfo, "FileRef").Equals(folder, StringComparison.OrdinalIgnoreCase) || Text(folderInfo, "Id").Length == 0)
            throw new InvalidDataException(L.T("Die eindeutige Identität des DHN-Ordners konnte nicht bestätigt werden.", "The identity of the DHN folder could not be confirmed."));
        string folderUrl = new Uri(new Uri(web).GetLeftPart(UriPartial.Authority) + string.Join("/", folder.Split('/').Select(Uri.EscapeDataString))).AbsoluteUri;
        // ShareObject uses the signed-in owner's existing SharePoint session and its external-sharing policies.
        // An unresolved email recipient is intentionally left for Microsoft to resolve and verify.
        string peoplePicker = JsonSerializer.Serialize(new[] { new { Key = email, Description = email, DisplayText = email,
            EntityType = "User", ProviderDisplayName = "Tenant", ProviderName = "Tenant", IsResolved = false,
            EntityData = new { Email = email }, MultipleMatches = Array.Empty<object>() } });
        string digest = await DigestAsync(config.VotesUrl);
        string resolved = "";
        try
        {
            var picker = await RequestAsync(new Uri(web + "/_api/SP.UI.ApplicationPages.ClientPeoplePickerWebServiceInterface.ClientPeoplePickerResolveUser"), "POST",
                new { queryParams = new { __metadata = new { type = "SP.UI.ApplicationPages.ClientPeoplePickerQueryParameters" }, AllowEmailAddresses = true,
                    AllowMultipleEntities = false, PrincipalType = 1, PrincipalSource = 15, QueryString = email, MaximumEntitySuggestions = 5, SharePointGroupID = 0 } }, digest);
            if (picker.ValueKind == JsonValueKind.Object) resolved = Text(picker, "ClientPeoplePickerResolveUser");
        }
        catch (SharePointRequestException ex) when (ex.StatusCode is 400 or 404) { /* ShareObject can resolve an explicit email itself. */ }
        if (resolved.Length != 0)
        {
            using var document = JsonDocument.Parse(resolved);
            var entity = document.RootElement;
            if (entity.ValueKind == JsonValueKind.Object)
            {
                bool exactEmail = entity.TryGetProperty("EntityData", out var entityData) && entityData.ValueKind == JsonValueKind.Object &&
                    Text(entityData, "Email").Equals(email, StringComparison.OrdinalIgnoreCase);
                bool exactKey = Text(entity, "Key").Equals(email, StringComparison.OrdinalIgnoreCase);
                if (exactEmail || exactKey) peoplePicker = "[" + entity.GetRawText() + "]";
                else if (entity.TryGetProperty("IsResolved", out var isResolved) && isResolved.ValueKind == JsonValueKind.True)
                    throw new InvalidDataException(L.T("Microsoft hat eine andere Empfängeridentität aufgelöst. Die Einladung wurde nicht gesendet.", "Microsoft resolved a different recipient. The invitation was not sent."));
            }
        }
        var result = await RequestAsync(new Uri(web + "/_api/SP.Web.ShareObject"), "POST", new
        {
            url = folderUrl, peoplePickerInput = peoplePicker, roleValue = "role:" + ReadRoleId.ToString(CultureInfo.InvariantCulture),
            groupId = 0, propagateAcl = false, sendEmail = true, includeAnonymousLinkInEmail = false,
            emailSubject = L.T("Einladung zu DHN Loadout", "Invitation to DHN Loadout"), emailBody = L.T("Deine Anfrage für DHN Loadout ist freigegeben. 1. Diese Einladung annehmen und dich mit genau dieser E-Mail-Adresse bei Microsoft anmelden. 2. Im Browser öffnet sich dabei eine OneDrive-Seite. Sie ist nicht das Programm und kann geschlossen werden. 3. DHN Loadout auf dem PC öffnen und auf „Mit Microsoft anmelden“ klicken.", "Your DHN Loadout request has been approved. 1. Accept this invitation and sign in to Microsoft with exactly this email address. 2. A OneDrive page opens in your browser. It is not the app and can be closed. 3. Open DHN Loadout on your PC and click “Sign in with Microsoft”."), useSimplifiedRoles = false
        }, digest);
        if (result.ValueKind != JsonValueKind.Object) throw new IOException(L.T("Microsoft hat kein Ergebnis zur Einladung zurückgegeben.", "Microsoft returned no result for the invitation."));
        if (result.TryGetProperty("ShareObject", out var wrapped)) result = wrapped;
        string status = Text(result, "StatusCode");
        string error = Text(result, "ErrorMessage");
        if (error.Length != 0) throw new IOException(L.T($"SharePoint-Freigabe (Status {status}): {error}", $"SharePoint sharing (status {status}): {error}"));
        if (status != "0" && (!result.TryGetProperty("InvitedUsers", out var invited) || invited.ValueKind == JsonValueKind.Null ||
            !invited.ToString().Contains(email, StringComparison.OrdinalIgnoreCase)))
            throw new IOException(L.T($"SharePoint hat die Einladung nicht eindeutig bestätigt (Status {status}).", $"SharePoint did not clearly confirm the invitation (status {status})."));
    }

    private async Task EnsureUniqueAsync(string listUrl, Uri resource)
    {
        var info = await RequestAsync(new Uri(AppendQuery(resource, "$select=HasUniqueRoleAssignments")));
        if (!info.GetProperty("HasUniqueRoleAssignments").GetBoolean())
            await RequestAsync(Child(resource, "/breakroleinheritance(copyRoleAssignments=true,clearSubscopes=false)"), "POST", digest: await DigestAsync(listUrl));
    }

    private async Task GrantRoleAsync(string listUrl, Uri resource, int principal, int role)
    {
        await EnsureUniqueAsync(listUrl, resource);
        var existing = (await ReadAssignmentsAsync(resource)).FirstOrDefault(assignment => assignment.GetProperty("PrincipalId").GetInt32() == principal);
        if (existing.ValueKind != JsonValueKind.Undefined && Roles(existing).Contains(role)) return;
        await RequestAsync(Child(resource, $"/roleassignments/addroleassignment(principalid={principal},roledefid={role})"), "POST", digest: await DigestAsync(listUrl));
    }

    private static Uri FolderItem(string listUrl, string libraryUrl) => new(WebUrl(listUrl) + "/_api/web/GetFolderByServerRelativePath(decodedurl=@p)/ListItemAllFields?@p=" + Parameter(FolderPath(libraryUrl, listUrl)));

    public async Task AssignGuestAsync(WorkspaceConfiguration config, SharePointList votes, SharePointItem row, WorkspaceGuest guest)
    {
        var participants = await ReadParticipantsAsync(votes);
        if (participants.Any(participant => participant.Item.Id != row.Id && participant.Voters.Any(voter => voter.Id == guest.Id)) ||
            participants.Any(participant => participant.Item.Id == row.Id && participant.Voters.Any(voter => voter.Id != guest.Id)))
            throw new InvalidDataException(L.T("Jeder Teilnehmer benötigt genau eine eigene Zeile. Bestehende Zuordnung zuerst auflösen.", "Every participant needs exactly one row. Remove the existing assignment first."));
        int voteRole = await VoteRoleIdAsync(votes.Api);
        var rowResource = ListEndpoint(votes.Api, $"/items({row.Id})");
        var previous = (await ReadAssignmentsAsync(rowResource)).FirstOrDefault(assignment => assignment.GetProperty("PrincipalId").GetInt32() == guest.Id);
        if (previous.ValueKind != JsonValueKind.Undefined && Roles(previous).Any(role => role != ReadRoleId && role != voteRole && role != 1073741825))
            throw new InvalidDataException(L.T("Dieser Gast hat bereits weitergehende Rechte an der Teilnehmerzeile. Entferne den bisherigen DHN-Zugriff und weise ihn anschließend neu zu.", "This guest already has wider rights on the participant row. Revoke the existing DHN access, then assign again."));
        await GrantRoleAsync(votes.Api, ListEndpoint(config.CatalogUrl, ""), guest.Id, ReadRoleId);
        await GrantRoleAsync(votes.Api, FolderItem(votes.Api, config.LibraryUrl), guest.Id, ReadRoleId);
        await GrantRoleAsync(votes.Api, ListEndpoint(votes.Api, ""), guest.Id, ReadRoleId);
        await GrantRoleAsync(votes.Api, rowResource, guest.Id, voteRole);
        await GrantCommunityAsync(config, guest);
        await SetNameAsync(config, guest.Id, row.Title);
    }

    private async Task RevokeAtAsync(string listUrl, Uri resource, int principal)
    {
        var info = await RequestAsync(new Uri(AppendQuery(resource, "$select=HasUniqueRoleAssignments")));
        if (!info.GetProperty("HasUniqueRoleAssignments").GetBoolean()) return;
        var assignments = await ReadAssignmentsAsync(resource);
        if (!assignments.Any(assignment => assignment.GetProperty("PrincipalId").GetInt32() == principal)) return;
        await RequestAsync(Child(resource, $"/roleassignments/getbyprincipalid({principal})"), "POST",
            digest: await DigestAsync(listUrl), methodOverride: "DELETE");
    }

    public async Task RevokeGuestAsync(WorkspaceConfiguration config, SharePointList votes, WorkspaceGuest guest)
    {
        var identity = await ReadAdminIdentityAsync(votes.Api);
        if (guest.Id == identity.Id) throw new UnauthorizedAccessException(L.T("Der Besitzer kann nicht gesperrt werden.", "The owner cannot be locked out."));
        foreach (var row in votes.Items) await RevokeAtAsync(votes.Api, ListEndpoint(votes.Api, $"/items({row.Id})"), guest.Id);
        await RevokeAtAsync(votes.Api, ListEndpoint(votes.Api, ""), guest.Id);
        await RevokeAtAsync(votes.Api, ListEndpoint(config.CatalogUrl, ""), guest.Id);
        await RevokeAtAsync(votes.Api, FolderItem(votes.Api, config.LibraryUrl), guest.Id);
        foreach (var (kind, _) in CommunityLists)
        {
            string url = CommunityListUrl(config, kind);
            if (await CommunityListExistsAsync(url)) await RevokeAtAsync(votes.Api, ListEndpoint(url, ""), guest.Id);
        }
    }

    private const string SuggestionRole = "DHN Vorschlaege ohne Loeschen";

    public async Task<bool> CommunityListExistsAsync(string url)
    {
        try { await RequestAsync(ListEndpoint(url, "", "&$select=Id")); return true; }
        catch (SharePointRequestException ex) when (ex.StatusCode is 400 or 404) { return false; }
    }

    private async Task<int> SuggestionRoleIdAsync(string listUrl)
    {
        var rolesUrl = WebEndpoint(listUrl, "roledefinitions?$select=Id,Name,BasePermissions");
        var roles = await RequestAsync(rolesUrl);
        var role = roles.GetProperty("results").EnumerateArray().FirstOrDefault(candidate => Text(candidate, "Name") == SuggestionRole);
        if (role.ValueKind == JsonValueKind.Undefined)
        {
            var read = roles.GetProperty("results").EnumerateArray().Single(candidate => Text(candidate, "Id") == ReadRoleId.ToString(CultureInfo.InvariantCulture));
            var permissions = read.GetProperty("BasePermissions");
            ulong low = ulong.Parse(Text(permissions, "Low"), CultureInfo.InvariantCulture) | 2;
            await RequestAsync(WebEndpoint(listUrl, "roledefinitions"), "POST", new { __metadata = new { type = "SP.RoleDefinition" }, Name = SuggestionRole,
                Description = "DHN-Spielvorschläge lesen und einreichen", BasePermissions = new { __metadata = new { type = "SP.BasePermissions" }, High = Text(permissions, "High"), Low = low.ToString(CultureInfo.InvariantCulture) }, Order = 1000 }, await DigestAsync(listUrl));
            roles = await RequestAsync(rolesUrl);
            role = roles.GetProperty("results").EnumerateArray().Single(candidate => Text(candidate, "Name") == SuggestionRole);
        }
        var mask = role.GetProperty("BasePermissions");
        if (!ulong.TryParse(Text(mask, "Low"), out ulong effective) || (effective & 3) != 3 || (effective & (4 | 8 | ManagePermissions)) != 0)
            throw new InvalidDataException(L.T("Die Berechtigungsrolle für Spielvorschläge ist ungültig.", "The permission role for suggestions is invalid."));
        return role.GetProperty("Id").GetInt32();
    }

    // Text columns each community list needs. FieldTypeKind 2 = single line, 3 = multiple lines.
    private static (string Name, int Kind)[] CommunityFields(CommunityKind kind) => kind switch
    {
        CommunityKind.Installations => new[] { ("DhnGameId", 2), ("DhnVersion", 2), ("DhnSource", 2) },
        CommunityKind.Votes => new[] { ("DhnGameId", 2) },
        CommunityKind.Comments => new[] { ("DhnGameId", 2), ("DhnDescription", 3) },
        CommunityKind.Requests => new[] { ("DhnGameId", 2), ("DhnTarget", 2), ("DhnFolder", 3), ("DhnDescription", 3) },
        CommunityKind.Names => new[] { ("DhnTarget", 2) },
        CommunityKind.Presence => new[] { ("DhnGameId", 2) },
        _ => new[] { ("DhnDescription", 3) }
    };

    // LAN-Infos are read-only for guests. Everything else may be read and added to, never changed or deleted,
    // so the server-stamped author of every entry stays trustworthy.
    private async Task<int> CommunityRoleAsync(WorkspaceConfiguration config, CommunityKind kind) =>
        kind is CommunityKind.Info or CommunityKind.Requests or CommunityKind.Names ? ReadRoleId : await SuggestionRoleIdAsync(config.VotesUrl);

    public async Task SetupCommunityAsync(WorkspaceConfiguration config, IReadOnlyList<WorkspaceGuest> guests)
    {
        foreach (var (kind, name) in CommunityLists)
        {
            string url = CommunityListUrl(config, kind);
            if (WebUrl(url) != WebUrl(config.VotesUrl)) throw new InvalidDataException(L.T("Community-Listen müssen im DHN-Workspace liegen.", "Community lists must be in the DHN workspace."));
            if (!await CommunityListExistsAsync(url))
            {
                if (!url.EndsWith("/Lists/" + name + "/AllItems.aspx", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(L.T("Die angegebene Community-Liste existiert noch nicht.", "The given community list does not exist yet."));
                await RequestAsync(WebEndpoint(config.VotesUrl, "lists"), "POST", new { __metadata = new { type = "SP.List" }, Title = name, BaseTemplate = 100, Description = "DHN Loadout" }, await DigestAsync(config.VotesUrl));
            }
            var fields = await ReadFieldsAsync(url);
            var existing = await RequestAsync(ListEndpoint(url, "/fields", "&$select=InternalName"));
            var names = existing.GetProperty("results").EnumerateArray().Select(field => Text(field, "InternalName")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (field, type) in CommunityFields(kind))
            {
                if (names.Contains(field) || (field == "DhnDescription" && fields.Any(entry => entry.Title == "Beschreibung"))) continue;
                await RequestAsync(ListEndpoint(url, "/fields"), "POST", new { __metadata = new { type = "SP.Field" }, Title = field, StaticName = field, FieldTypeKind = type, Required = false }, await DigestAsync(url));
            }
            int role = await CommunityRoleAsync(config, kind);
            foreach (var guest in guests.DistinctBy(guest => guest.Id)) await GrantRoleAsync(config.VotesUrl, ListEndpoint(url, ""), guest.Id, role);
        }
    }

    private async Task GrantCommunityAsync(WorkspaceConfiguration config, WorkspaceGuest guest)
    {
        foreach (var (kind, _) in CommunityLists)
        {
            string url = CommunityListUrl(config, kind);
            if (!await CommunityListExistsAsync(url)) continue;
            await GrantRoleAsync(config.VotesUrl, ListEndpoint(url, ""), guest.Id, await CommunityRoleAsync(config, kind));
        }
    }

    // Moves every entry of the vote list to the recycle bin, so the next round starts empty.
    public async Task ResetAllVotesAsync(WorkspaceConfiguration config)
    {
        string url = CommunityListUrl(config, CommunityKind.Votes);
        while (true)
        {
            var entries = await ReadEntriesAsync(url, CommunityKind.Votes, 500);
            if (entries.Count == 0) return;
            foreach (var entry in entries) await RecycleEntryAsync(url, entry.Id);
        }
    }

    public async Task SaveCommunityItemAsync(SharePointList list, SharePointItem? item, string title, string description)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Length > 255 || description.Length > 4000) throw new InvalidDataException(L.T("Titel und Beschreibung prüfen.", "Check title and description."));
        var field = list.Fields.FirstOrDefault(field => field.Name == "DhnDescription" || field.Title == "Beschreibung") ?? throw new InvalidDataException(L.T("Beschreibungsspalte fehlt.", "Description column missing."));
        await WriteItemAsync(list, item, new Dictionary<string, object> { ["Title"] = title.Trim(), [field.Name] = description });
    }

    // ---- Accepted suggestions: a personal upload folder per request ----
    // Only the chosen person gets "Contribute" on exactly this folder. There is no sharing link: the
    // launcher uploads through the person's own Microsoft session, so nobody ever sees or forwards a URL.
    private const int ContributeRoleId = 1073741827;

    public static string InboxRoot(WorkspaceConfiguration config)
    {
        string games = FolderPath(config.LibraryUrl, config.VotesUrl);
        return games[..games.LastIndexOf('/')] + "/DHN-Eingang";
    }

    private static Uri FolderItemAt(string listUrl, string path) => new(WebUrl(listUrl) + "/_api/web/GetFolderByServerRelativePath(decodedurl=@p)/ListItemAllFields?@p=" + Parameter(path));

    private async Task<bool> FolderExistsAsync(string listUrl, string path)
    {
        try
        {
            var data = await RequestAsync(new Uri(WebUrl(listUrl) + "/_api/web/GetFolderByServerRelativePath(decodedurl=@p)?@p=" + Parameter(path) + "&$select=Exists"));
            return Text(data, "Exists").Equals("true", StringComparison.OrdinalIgnoreCase);
        }
        catch (SharePointRequestException ex) when (ex.StatusCode is 400 or 404) { return false; }
    }

    public async Task EnsureFolderAsync(string listUrl, string path)
    {
        if (await FolderExistsAsync(listUrl, path)) return;
        int cut = path.LastIndexOf('/');
        await RequestAsync(new Uri(WebUrl(listUrl) + "/_api/web/GetFolderByServerRelativePath(decodedurl=@p)/Folders/AddUsingPath(decodedurl=@n)?@p=" +
            Parameter(path[..cut]) + "&@n=" + Parameter(path[(cut + 1)..])), "POST", digest: await DigestAsync(listUrl));
    }

    public async Task<long?> RemoteFileLengthAsync(string listUrl, string path)
    {
        try
        {
            var data = await RequestAsync(new Uri(FileEndpoint(listUrl, path, "").AbsoluteUri + "&$select=Exists,Length"));
            return Text(data, "Exists").Equals("false", StringComparison.OrdinalIgnoreCase) ? null : long.TryParse(Text(data, "Length"), out long length) ? length : null;
        }
        catch (SharePointRequestException ex) when (ex.StatusCode is 400 or 404) { return null; }
    }

    public async Task<string> AcceptSuggestionAsync(WorkspaceConfiguration config, SharePointItem suggestion, WorkspaceGuest guest)
    {
        string requestsUrl = CommunityListUrl(config, CommunityKind.Requests);
        if (!await CommunityListExistsAsync(requestsUrl)) throw new InvalidDataException(L.T("Zuerst oben auf ZUGRIFF SYNCHRONISIEREN klicken, damit die neuen Listen angelegt werden.", "Click SYNC ACCESS above first so the new lists get created."));
        string root = InboxRoot(config);
        await EnsureFolderAsync(config.VotesUrl, root);
        var invalid = Path.GetInvalidFileNameChars().Concat("#%*:<>?/\\|\"~").ToHashSet();
        string safe = new string(suggestion.Title.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        if (safe.Length > 60) safe = safe[..60].TrimEnd();
        string folder = (root + "/" + suggestion.Id.ToString(CultureInfo.InvariantCulture) + " " + safe).TrimEnd();
        await EnsureFolderAsync(config.VotesUrl, folder);
        await GrantRoleAsync(config.VotesUrl, FolderItemAt(config.VotesUrl, folder), guest.Id, ContributeRoleId);
        await AddEntryAsync(requestsUrl, CommunityKind.Requests, suggestion.Title, new Dictionary<string, string>
        {
            ["DhnGameId"] = suggestion.Id.ToString(CultureInfo.InvariantCulture), ["DhnTarget"] = guest.Id.ToString(CultureInfo.InvariantCulture),
            ["DhnFolder"] = folder, ["DhnDescription"] = guest.Name.Length != 0 ? guest.Name : guest.Email
        });
        return folder;
    }

    // Removes the upload right again and closes the request. The uploaded files stay in the folder.
    public async Task CloseRequestAsync(WorkspaceConfiguration config, CommunityEntry request)
    {
        if (!request.Folder.StartsWith(InboxRoot(config) + "/", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(L.T("Der Auftrag verweist auf einen unerwarteten Ordner.", "The request points to an unexpected folder."));
        if (int.TryParse(request.Target, out int guest) && await FolderExistsAsync(config.VotesUrl, request.Folder))
            await RevokeAtAsync(config.VotesUrl, FolderItemAt(config.VotesUrl, request.Folder), guest);
        await RecycleEntryAsync(CommunityListUrl(config, CommunityKind.Requests), request.Id);
    }

    public static string FolderBrowserUrl(WorkspaceConfiguration config, string folder)
    {
        var uri = new Uri(config.LibraryUrl);
        var parts = uri.Query.TrimStart('?').Split('&').Where(part => part.Length != 0 && !part.StartsWith("id=", StringComparison.OrdinalIgnoreCase));
        return uri.GetLeftPart(UriPartial.Path) + "?" + string.Join("&", new[] { "id=" + Uri.EscapeDataString(folder) }.Concat(parts));
    }

    // Writes a crew name only when it changed. Missing list (not synced yet) is skipped silently.
    public async Task SetNameAsync(WorkspaceConfiguration config, int userId, string name, IReadOnlyDictionary<int, string>? known = null)
    {
        name = name.Trim();
        if (name.Length == 0) return;
        string url = CommunityListUrl(config, CommunityKind.Names);
        if (!await CommunityListExistsAsync(url)) return;
        known ??= await ReadNamesAsync(config);
        if (known.TryGetValue(userId, out var current) && current == name) return;
        await AddEntryAsync(url, CommunityKind.Names, name, new Dictionary<string, string> { ["DhnTarget"] = userId.ToString(CultureInfo.InvariantCulture) });
    }
}
