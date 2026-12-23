using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DHN.Launcher;
using Microsoft.Win32;

namespace DHN.Admin;

public partial class AdminWindow
{
    private const string DefaultRegistrationFolder = "";
    private sealed record RegistrationOptions(string Folder = "", string Code = "", bool Open = false, bool Automatic = false, string Workspace = "");
    private sealed record RequestState(string Email, string Status, int? RowId = null, string? Detail = null);
    private RegistrationOptions registrationOptions = new(DefaultRegistrationFolder);
    private Dictionary<string, RequestState> requestStates = new();
    private string RegistrationSettingsPath => Path.Combine(root, "registration-admin.json");
    private string RegistrationStatePath => Path.Combine(root, "registration-requests.json");

    private void InitializeRegistration()
    {
        try
        {
            if (File.Exists(RegistrationSettingsPath)) registrationOptions = JsonSerializer.Deserialize<RegistrationOptions>(File.ReadAllText(RegistrationSettingsPath), WorkspaceConfiguration.Json) ?? new();
            if (File.Exists(RegistrationStatePath)) requestStates = JsonSerializer.Deserialize<Dictionary<string, RequestState>>(File.ReadAllText(RegistrationStatePath), WorkspaceConfiguration.Json) ?? new();
        }
        catch { registrationOptions = new(DefaultRegistrationFolder); requestStates = new(); }
        if (string.IsNullOrWhiteSpace(registrationOptions.Folder)) registrationOptions = registrationOptions with { Folder = DefaultRegistrationFolder };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        timer.Tick += async (_, _) => { await AssignAcceptedInvitesAsync(); await AutoApproveAsync(); };
        timer.Start(); Closing += (_, _) => timer.Stop();
    }

    // Invitations sent by hand from Users, per participant slot. Once Microsoft knows the guest (invitation accepted),
    // the slot is assigned automatically, so step 2 needs no click.
    private sealed record PendingInvite(string Email, DateTime InvitedUtc);
    private Dictionary<int, PendingInvite>? pendingInvites;
    private string PendingInvitesPath => Path.Combine(root, "admin-invitations.json");
    private Dictionary<int, PendingInvite> PendingInvites
    {
        get
        {
            if (pendingInvites != null) return pendingInvites;
            try { pendingInvites = File.Exists(PendingInvitesPath) ? JsonSerializer.Deserialize<Dictionary<int, PendingInvite>>(File.ReadAllText(PendingInvitesPath), WorkspaceConfiguration.Json) ?? new() : new(); }
            catch { pendingInvites = new(); }
            return pendingInvites;
        }
    }
    private void SetPendingInvite(int rowId, PendingInvite? invite)
    {
        if (invite == null) PendingInvites.Remove(rowId); else PendingInvites[rowId] = invite;
        WriteLocalJson(PendingInvitesPath, PendingInvites);
    }

    private async Task AssignAcceptedInvitesAsync()
    {
        if (PendingInvites.Count == 0 || identity == null || client == null || busy || connecting) return;
        await RunAsync(async () =>
        {
            var roster = await client.ReadListAsync(config.VotesUrl);
            var participants = await client.ReadParticipantsAsync(roster);
            bool changed = false;
            foreach (var pair in PendingInvites.ToArray())
            {
                int rowId = pair.Key; var invite = pair.Value;
                var slot = participants.SingleOrDefault(entry => entry.Item.Id == rowId);
                if (slot == null) { SetPendingInvite(rowId, null); changed = true; continue; }
                if (slot.Voters.Any(voter => voter.Email.Equals(invite.Email, StringComparison.OrdinalIgnoreCase))) { SetPendingInvite(rowId, null); changed = true; continue; }
                WorkspaceGuest guest;
                try { guest = await client.FindGuestAsync(config.VotesUrl, invite.Email); }
                catch (GuestNotFoundException) { continue; }
                await client.AssignGuestAsync(config, roster, slot.Item, guest);
                SetPendingInvite(rowId, null); changed = true;
                Status.Text = L.T($"{slot.Item.Title} hat die Einladung angenommen und ist jetzt freigegeben.", $"{slot.Item.Title} accepted the invitation and now has access.");
            }
            if (changed && page == "users") await LoadPageAsync("users");
        });
    }

    private readonly Dictionary<string, (DateTime At, int Count)> lastRetry = new();
    private DateTime? lastAutoCheck;
    private string lastAutoResult = "";

    // Runs every 30 seconds while the admin window is open and signed in. A failed invitation is retried on its own
    // up to three times, 15 minutes apart, instead of waiting for a click (so nobody gets a flood of invitation mails).
    private async Task AutoApproveAsync()
    {
        if (!registrationOptions.Open || identity == null || client == null || busy || connecting || page == "settings") return;
        if (!registrationOptions.Automatic) return;
        lastAutoCheck = DateTime.Now;
        if (!Directory.Exists(registrationOptions.Folder)) { lastAutoResult = L.T("Registrierungsordner nicht gefunden.", "Registration folder not found."); return; }
        var now = DateTime.UtcNow;
        bool Retry(string id) => !lastRetry.TryGetValue(id, out var last) || (last.Count < 3 && now - last.At > TimeSpan.FromMinutes(15));
        var requests = ReadRegistrationRequests().Where(request => !requestStates.TryGetValue(request.Id, out var state)
            || state.Status is "invited" or "row" || (state.Status is "manual" or "share-error" or "sending" && Retry(request.Id))).ToArray();
        if (requests.Length == 0) { lastAutoResult = L.T("Keine offenen Anfragen.", "No open requests."); return; }
        await RunAsync(async () =>
        {
            var previous = requests.ToDictionary(request => request.Id, request => requestStates.GetValueOrDefault(request.Id));
            var results = new List<string>();
            foreach (var request in requests)
            {
                bool retry = previous[request.Id]?.Status is "manual" or "share-error" or "sending";
                if (retry) lastRetry[request.Id] = (now, lastRetry.TryGetValue(request.Id, out var last) ? last.Count + 1 : 1);
                try { await ApproveRegistrationAsync(request, retryInvitation: retry); results.Add(request.Name + ": " + StateText(requestStates.GetValueOrDefault(request.Id)?.Status)); }
                catch (Exception ex) { results.Add(request.Name + ": " + ex.Message); Status.Text = ex.Message; }
            }
            lastAutoResult = string.Join(" · ", results);
            if (page == "users" && requests.Any(request => !Equals(previous[request.Id], requestStates.GetValueOrDefault(request.Id)))) await LoadPageAsync("users");
        });
    }

    private static string StateText(string? status) => status switch
    {
        "approved" => L.T("Freigegeben", "Approved"), "duplicate" => L.T("E-Mail schon vergeben", "Email already used"), "rejected" => L.T("Abgelehnt", "Rejected"),
        "invited" => L.T("Microsoft-Einladung gesendet – warte auf Annahme", "Microsoft invitation sent – waiting for acceptance"),
        "manual" => L.T("Vorherige Einladung fehlgeschlagen – erneut freigeben", "Previous invitation failed – approve again"),
        "share-error" or "sending" => L.T("Microsoft-Freigabe konnte nicht bestätigt werden", "Microsoft approval could not be confirmed"),
        "row" => L.T("Platz angelegt – warte auf Microsoft-Konto", "Slot created – waiting for the Microsoft account"),
        _ => L.T("Offen", "Open")
    };

    private readonly Dictionary<string, string> requestFiles = new();

    // Without "all", one request per email address (the one already being processed, otherwise the first).
    private IReadOnlyList<RegistrationRequest> ReadRegistrationRequests(bool all = false)
    {
        if (!Directory.Exists(registrationOptions.Folder) || registrationOptions.Code.Length == 0) return Array.Empty<RegistrationRequest>();
        var requests = new List<RegistrationRequest>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(registrationOptions.Folder, "*.json", SearchOption.TopDirectoryOnly).Take(500))
            {
                try
                {
                    var request = RegistrationRequest.Read(file);
                    requestFiles[request.Id] = file;
                    if (all || request.Code.Equals(registrationOptions.Code, StringComparison.Ordinal)) requests.Add(request);
                }
                catch { /* Invalid or incompletely synchronized files remain unprocessed. */ }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        if (all) return requests.OrderBy(request => File.GetCreationTimeUtc(requestFiles[request.Id])).ToArray();
        return requests.GroupBy(request => request.Email, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.FirstOrDefault(request => requestStates.ContainsKey(request.Id)) ?? group.First()).ToArray();
    }

    private void WriteLocalJson<T>(string path, T value)
    {
        Directory.CreateDirectory(root);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value, WorkspaceConfiguration.Json));
        Compat.MoveOverwrite(temporary, path);
    }

    private void SetRequestState(RegistrationRequest request, string status, int? rowId = null, string? detail = null)
    {
        requestStates[request.Id] = new RequestState(request.Email, status, rowId, detail);
        WriteLocalJson(RegistrationStatePath, requestStates);
    }

    private async Task ApproveRegistrationAsync(RegistrationRequest request, bool retryInvitation = false)
    {
        if (!registrationOptions.Open || !request.Code.Equals(registrationOptions.Code, StringComparison.Ordinal)) throw new InvalidOperationException(L.T("Die Registrierung ist geschlossen oder der Code wurde geändert.", "Registration is closed or the code has changed."));
        if (client == null || identity == null) throw new UnauthorizedAccessException(L.T("Admin-Anmeldung erforderlich.", "Admin sign-in required."));
        requestStates.TryGetValue(request.Id, out var state);
        if (state != null && !state.Email.Equals(request.Email, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(L.T("Die Anfrage-ID gehört zu einer anderen E-Mail-Adresse.", "The request ID belongs to a different email address."));
        if (state?.Status is "approved" or "rejected" or "duplicate") return;
        WorkspaceGuest guest;
        try { guest = await client.FindGuestAsync(config.VotesUrl, request.Email); }
        catch (GuestNotFoundException)
        {
            if (state?.Status == "invited") { Status.Text = L.T("Warte auf die Annahme der Microsoft-Einladung.", "Waiting for the Microsoft invitation to be accepted."); return; }
            if ((state?.Status is "share-error" or "sending" or "row") && !retryInvitation)
                throw new InvalidOperationException(L.T("Gast wartet auf die Microsoft-Freigabe. Bitte nach Annahme erneut prüfen.", "Guest is waiting for Microsoft approval. Check again after it has been accepted."));
            SetRequestState(request, "sending");
            try { await client.InviteGuestAsync(config, request.Email); SetRequestState(request, "invited"); }
            catch (Exception ex) { SetRequestState(request, "share-error", detail: ex.Message); throw; }
            return;
        }
        var roster = await client.ReadListAsync(config.VotesUrl);
        var participants = await client.ReadParticipantsAsync(roster);
        var existing = participants.SingleOrDefault(entry => entry.Voters.Any(voter => voter.Id == guest.Id));
        if (existing != null)
        {
            // One Microsoft account is one participant. A second request with the same address does not create
            // a new participant; it only confirms the existing one.
            await client.AssignGuestAsync(config, roster, existing.Item, guest);
            bool sameName = existing.Item.Title.Equals(request.Name, StringComparison.CurrentCultureIgnoreCase);
            SetRequestState(request, sameName ? "approved" : "duplicate", detail: sameName ? null : L.T(
                $"Diese E-Mail-Adresse gehört schon zu „{existing.Item.Title}“. Pro Microsoft-Konto gibt es nur einen Teilnehmer; für eine weitere Person wird eine eigene E-Mail-Adresse gebraucht.",
                $"This email address already belongs to “{existing.Item.Title}”. There is one participant per Microsoft account; another person needs their own email address."));
            return;
        }
        SharePointItem row;
        if (state?.RowId is int rowId) row = roster.Items.SingleOrDefault(item => item.Id == rowId) ?? throw new InvalidOperationException(L.T("Der zuvor angelegte Teilnehmer fehlt. Bitte manuell zuweisen.", "The participant created earlier is missing. Please assign manually."));
        else
        {
            row = await client.CreateParticipantAsync(roster, request.Name);
            SetRequestState(request, "row", row.Id);
            roster = await client.ReadListAsync(config.VotesUrl);
            row = roster.Items.Single(item => item.Id == row.Id);
        }
        await client.AssignGuestAsync(config, roster, row, guest);
        SetRequestState(request, "approved");
    }

    // Automatic approval is meant only for the time while the crew registers. Remind the admin while it is on.
    private void AddAutoApprovalReminder()
    {
        if (!registrationOptions.Open || !registrationOptions.Automatic) return;
        var card = Card(L.T("Automatische Freigabe ist aktiv", "Automatic approval is on"), L.T("Jeder mit der EXE und dem Einladungscode erhält automatisch Zugang. Sind alle registriert, unter Benutzer → Registrierung die automatische Freigabe abschalten oder die Registrierung schließen.", "Anyone with the EXE and the invite code gets access automatically. Once everyone is registered, turn off automatic approval or close registration under Users → Registration."));
    }

    private void ShowRegistrationAdmin()
    {
        var card = Card(L.T("Registrierung", "Registration"), L.T("Anfragen werden aus einem separaten, lokalen OneDrive-Dateianforderungsordner gelesen. Automatik arbeitet nur bei geöffneter Admin-App.", "Requests are read from a separate, locally synced OneDrive file request folder. Automatic approval only runs while the admin window is open."));
        var folder = Field(card, L.T("Synchronisierter Registrierungsordner", "Synced registration folder"), registrationOptions.Folder);
        Button(card, L.T("ORDNER AUSWÄHLEN", "CHOOSE FOLDER"), (_, _) => { var dialog = new OpenFolderDialog { Title = L.T("Synchronisierten Registrierungsordner auswählen", "Choose the synced registration folder") }; if (dialog.ShowDialog(this) == true) folder.Text = dialog.FolderName; }, true);
        var code = Field(card, L.T("Einladungscode (mindestens 4 Ziffern)", "Invite code (at least 4 digits)"), registrationOptions.Code);
        var open = new CheckBox { Content = L.T("Registrierung geöffnet", "Registration open"), IsChecked = registrationOptions.Open, Foreground = Accent, Margin = new Thickness(0, 10, 0, 5) };
        var auto = new CheckBox { Content = L.T("Gültige Anfragen automatisch freigeben", "Approve valid requests automatically"), IsChecked = registrationOptions.Automatic, Foreground = Accent, Margin = new Thickness(0, 0, 0, 10) };
        card.Children.Add(open); card.Children.Add(auto);
        if (registrationOptions.Open && registrationOptions.Automatic)
            card.Children.Add(Label(lastAutoCheck is { } checkedAt ? L.T($"Automatik zuletzt geprüft um {checkedAt:HH:mm:ss}: {lastAutoResult}", $"Last automatic check at {checkedAt:HH:mm:ss}: {lastAutoResult}")
                : L.T("Automatik wartet auf die erste Prüfung (alle 30 Sekunden, nur solange dieses Fenster offen ist).", "Automatic approval waits for its first check (every 30 seconds, only while this window is open)."), 13, Muted));
        Button(card, L.T("REGISTRIERUNG SPEICHERN", "SAVE REGISTRATION"), async (_, _) =>
        {
            try
            {
                if (open.IsChecked == true && (!Directory.Exists(folder.Text) || !RegistrationRequest.IsValidCode(code.Text.Trim()))) throw new InvalidOperationException(L.T("Registrierungsordner und einen Einladungscode mit mindestens 4 Ziffern angeben.", "Enter the registration folder and an invite code with at least 4 digits."));
                if (open.IsChecked == true && auto.IsChecked == true && !registrationOptions.Automatic && !Confirm(L.T("Automatische Freigabe für Registrierungsanfragen mit diesem Einladungscode einschalten?", "Turn on automatic approval for registration requests with this invite code?"))) return;
                registrationOptions = new(folder.Text.Trim(), code.Text.Trim(), open.IsChecked == true, auto.IsChecked == true, config.VotesUrl);
                WriteLocalJson(RegistrationSettingsPath, registrationOptions);
                await RenderPageAsync("users");
            }
            catch (Exception ex) { Status.Text = ex.Message; }
        });
        var requests = Card(L.T("Registrierungsanfragen", "Registration requests"));
        var all = ReadRegistrationRequests(all: true);
        if (all.Count == 0) requests.Children.Add(Label(L.T("Keine Anfragen im Registrierungsordner.", "No requests in the registration folder."), 14, Muted));
        foreach (var request in all)
        {
            requestStates.TryGetValue(request.Id, out var state);
            requests.Children.Add(Label(request.Name + " · " + request.Email + " · " + StateText(state?.Status), 14, Muted));
            if (!string.IsNullOrWhiteSpace(state?.Detail)) requests.Children.Add(Label(state!.Detail!, 13, Muted));
            var buttons = new WrapPanel(); requests.Children.Add(buttons);
            if (!request.Code.Equals(registrationOptions.Code, StringComparison.Ordinal)) requests.Children.Insert(requests.Children.Count - 1, Label(L.T("Anderer Einladungscode – wird nicht freigegeben.", "Different invite code – not approved."), 13, Muted));
            Button(buttons, L.T("LÖSCHEN", "DELETE"), async (_, _) =>
            {
                if (!Confirm(L.T($"Anfrage von {request.Name} ({request.Email}) löschen? Die Datei wandert in den Papierkorb, ein bereits erteilter Zugang bleibt bestehen.",
                    $"Delete the request from {request.Name} ({request.Email})? The file goes to the recycle bin; access already granted stays."))) return;
                try
                {
                    if (requestFiles.TryGetValue(request.Id, out var file) && File.Exists(file))
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(file, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    if (requestStates.Remove(request.Id)) WriteLocalJson(RegistrationStatePath, requestStates);
                    await RenderPageAsync("users");
                }
                catch (Exception ex) { Status.Text = ex.Message; }
            }, true);
            if (state?.Status is "approved" or "rejected" or "duplicate" || !request.Code.Equals(registrationOptions.Code, StringComparison.Ordinal)) continue;
            Button(buttons, L.T("FREIGEBEN / ERNEUT PRÜFEN", "APPROVE / CHECK AGAIN"), async (_, _) => await RunAsync(async () =>
            {
                try { await ApproveRegistrationAsync(request, retryInvitation: true); }
                finally { await LoadPageAsync("users"); }
            }));
            Button(buttons, L.T("ABLEHNEN", "REJECT"), async (_, _) => await RunAsync(async () => { SetRequestState(request, "rejected"); await LoadPageAsync("users"); }), true);
        }
    }
}
