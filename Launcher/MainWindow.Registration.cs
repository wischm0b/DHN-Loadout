using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace DHN.Launcher;

public partial class MainWindow
{
    private bool registrationSending;

    private void ShowRegistration()
    {
        PageTitle.Text = L.T("Registrieren", "Register");
        PageSubtitle.Text = L.T("Beantrage deinen persönlichen Zugang zur DHN-Crew.", "Request your personal access to the DHN crew.");
        NativePanel.Visibility = Visibility.Visible;
        NativeContent.Children.Clear();
        if (string.IsNullOrWhiteSpace(configuration.RegistrationUrl)) { AddCard(L.T("Registrierung geschlossen", "Registration closed"), L.T("Wende dich an den DHN-Administrator.", "Contact the DHN admin.")); return; }
        var card = AddCard(L.T("DHN-Zugang beantragen", "Request DHN access"), L.T("Sende deine Anfrage an den Administrator. Du erhältst nach der Freigabe deinen persönlichen Zugang.", "Send your request to the admin. You get your personal access once it is approved."));
        TextBox Input(string caption) { card.Children.Add(Label(caption)); var box = new TextBox { Margin = new Thickness(0, 4, 0, 12) }; card.Children.Add(box); return box; }
        var name = Input(L.T("Anzeigename", "Display name")); var email = Input(L.T("E-Mail-Adresse", "Email address")); var code = Input(L.T("Einladungscode (mindestens 4 Ziffern)", "Invite code (at least 4 digits)"));
        code.MaxLength = 100;
        var button = Action(L.T("Zugang anfragen", "Request access"));
        button.Click += async (_, _) =>
        {
            if (registrationSending) return;
            try
            {
                var request = new RegistrationRequest(Guid.NewGuid().ToString("N"), name.Text.Trim(), email.Text.Trim(), code.Text.Trim()).Validate();
                registrationSending = true; button.IsEnabled = false; lastRegistrationRequest = request;
                Status.Text = L.T("Anfrage wird an OneDrive übertragen …", "Sending the request to OneDrive …");
                await UploadRegistrationAsync(card, request);
                Status.Text = L.T("OneDrive hat die Anfrage bestätigt. Als Nächstes kommt eine Einladungsmail von Microsoft: annehmen, dann hier anmelden.", "OneDrive confirmed the request. Next you get an invitation email from Microsoft: accept it, then sign in here.");
                code.Clear();
                RememberPendingRegistration(request);
                ShowLoginGate();
            }
            catch (OperationCanceledException) { Status.Text = L.T("Formular geschlossen. Hat OneDrive den Upload bestätigt, ist alles gut. Sonst schick dem Administrator die Anfrage-Datei von deinem Desktop.", "Form closed. If OneDrive confirmed the upload, you are done. Otherwise send the admin the request file from your desktop."); }
            catch (IOException ex) when (lastRegistrationRequest != null)
            {
                Status.Text = ex.Message + L.T($" Schick dem Administrator die Datei „DHN-Anfrage-{lastRegistrationRequest.Id}.json“ von deinem Desktop.", $" Send the admin the file “DHN-Anfrage-{lastRegistrationRequest.Id}.json” from your desktop.");
            }
            catch (Exception ex) { Status.Text = ex.Message; }
            finally { registrationSending = false; button.IsEnabled = true; }
        };
        card.Children.Add(button);
        var login = Action(L.T("BEREITS FREIGEGEBEN? ANMELDEN", "ALREADY APPROVED? SIGN IN")); login.Click += async (_, _) =>
        {
            if (registrationSending) return;
            Directory.CreateDirectory(settingsDirectory);
            File.WriteAllText(Path.Combine(settingsDirectory, "registration-visited"), "1");
            await ShowPageAsync("catalog");
        }; card.Children.Add(login);
    }

    private RegistrationRequest? lastRegistrationRequest;

    // Remembers a sent request (name, email, time) so the start screen can show the next step until the first sign-in.
    private sealed record PendingRegistration(string Name, string Email, DateTime SentUtc);
    private string PendingRegistrationPath => Path.Combine(settingsDirectory, "registration-pending.json");

    private void RememberPendingRegistration(RegistrationRequest request)
    {
        try { Directory.CreateDirectory(settingsDirectory); File.WriteAllText(PendingRegistrationPath, JsonSerializer.Serialize(new PendingRegistration(request.Name, request.Email, DateTime.UtcNow), WorkspaceConfiguration.Json)); } catch { }
    }

    private PendingRegistration? ReadPendingRegistration()
    {
        try { return File.Exists(PendingRegistrationPath) ? JsonSerializer.Deserialize<PendingRegistration>(File.ReadAllText(PendingRegistrationPath), WorkspaceConfiguration.Json) : null; }
        catch { return null; }
    }

    private void ShowLoginNotice(string text, bool warning)
    {
        LoginNoticeText.Text = text;
        LoginNotice.BorderBrush = warning ? new SolidColorBrush(Color.FromRgb(0xE0, 0x45, 0x7B)) : new SolidColorBrush(Color.FromRgb(0x5B, 0x8D, 0xEF));
        LoginNotice.Visibility = Visibility.Visible;
    }

    private void ShowPendingRegistrationNotice()
    {
        if (ReadPendingRegistration() is not { } pending) { LoginNotice.Visibility = Visibility.Collapsed; return; }
        ShowLoginNotice(L.T($"Deine Anfrage vom {pending.SentUtc.ToLocalTime():dd.MM. HH:mm} ist angekommen.\n\nNächster Schritt: Sobald der Admin dich freigibt, kommt eine Einladungsmail von Microsoft an {pending.Email}. Nimm sie an. Dabei öffnet sich im Browser eine OneDrive-Seite, die du schließen kannst. Melde dich danach hier in DHN Loadout mit genau dieser Adresse an.",
            $"Your request from {pending.SentUtc.ToLocalTime():dd.MM. HH:mm} has arrived.\n\nNext step: once the admin approves you, Microsoft sends an invitation email to {pending.Email}. Accept it. A OneDrive page opens in your browser; you can close it. Then sign in here in DHN Loadout with exactly that address."), false);
    }

    // First successful sign-in after a request: confirm once that access is now active.
    private void ConfirmFirstAccess()
    {
        if (ReadPendingRegistration() is not { } pending) return;
        try { File.Delete(PendingRegistrationPath); } catch { }
        LoginNotice.Visibility = Visibility.Collapsed;
        MessageBox.Show(L.T($"Willkommen bei DHN, {pending.Name}! Dein Zugang ist freigeschaltet.", $"Welcome to DHN, {pending.Name}! Your access is now active."), "DHN Loadout", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // The OneDrive file request form is shown visibly. The launcher only prepares it (request file selected,
    // name filled in); the participant clicks "Upload" themselves and sees Microsoft's own confirmation.
    // Clicking for them proved unreliable: the launcher could not tell whether OneDrive really accepted the file.
    private async Task UploadRegistrationAsync(Panel card, RegistrationRequest request)
    {
        if (!TrustedNavigation.TryHttps(configuration.RegistrationUrl, out var target) || !target.IdnHost.EndsWith(".sharepoint.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(L.T("Die Registrierung benötigt den vollständigen SharePoint-Dateianforderungslink.", "Registration needs the full SharePoint file request link."));
        SaveRequestCopy(request);
        // Own window: a WebView2 inside the scrolling page would draw over the rest of the launcher.
        var hint = new Border { Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x1D, 0x3F)), BorderBrush = Accent, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(14, 14, 14, 10),
            Child = Label(L.T("Letzter Schritt: Unten im OneDrive-Formular ist deine Anfrage-Datei schon ausgewählt. Trag Vor- und Nachname ein, falls leer, klick auf „Hochladen“ und warte, bis OneDrive den Upload bestätigt. Zeigt OneDrive schon eine Bestätigung, ist alles erledigt und du kannst das Fenster schließen.",
                "Last step: your request file is already selected in the OneDrive form below. Fill in first and last name if empty, click “Upload” and wait until OneDrive confirms it. If OneDrive already shows a confirmation, you are done and can close this window."), 14, null, true) };
        // A separate browser profile keeps the anonymous upload apart from the Microsoft login session.
        var uploadView = new WebView2();
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var layout = new DockPanel { Background = new SolidColorBrush(Color.FromRgb(0x10, 0x14, 0x25)) };
        DockPanel.SetDock(hint, Dock.Top); layout.Children.Add(hint); layout.Children.Add(uploadView);
        var window = new Window { Owner = this, Title = L.T("DHN – Zugang anfragen", "DHN – Request access"), Width = 920, Height = 760, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = layout, Icon = Icon, ShowInTaskbar = false };
        bool closing = false;
        window.Closed += (_, _) => { if (!closing) cancelled.TrySetResult(true); };
        // First try in the background: the window starts off-screen and only comes into view if OneDrive does not confirm.
        window.WindowStartupLocation = WindowStartupLocation.Manual; window.Left = -20000; window.Top = -20000; window.ShowActivated = false;
        window.Show();
        void Reveal()
        {
            window.Left = Left + Math.Max(0, (ActualWidth - window.Width) / 2); window.Top = Top + Math.Max(0, (ActualHeight - window.Height) / 2);
            window.ShowActivated = true; window.Activate();
        }
        string log = "";
        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(settingsDirectory, "RegistrationUploadProfile"));
            await uploadView.EnsureCoreWebView2Async(environment);
            var core = uploadView.CoreWebView2;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsWebMessageEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            bool Allowed(string url) => TrustedNavigation.TryHttps(url, out var uri) && uri.IdnHost.Equals(target.IdnHost, StringComparison.OrdinalIgnoreCase);
            core.NavigationStarting += (_, args) => { if (!Allowed(args.Uri)) args.Cancel = true; };
            core.FrameNavigationStarting += (_, args) => { if (!Allowed(args.Uri) && args.Uri is not ("about:blank" or "about:srcdoc")) args.Cancel = true; };
            core.NewWindowRequested += (_, args) => args.Handled = true;
            core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            core.DownloadStarting += (_, args) => { args.Cancel = true; args.Handled = true; };
            var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            core.NavigationCompleted += (_, args) => loaded.TrySetResult(args.IsSuccess && Allowed(core.Source));
            core.Navigate(target.AbsoluteUri);
            bool opened;
            try { opened = await loaded.Task.WaitAsync(TimeSpan.FromSeconds(30)); } catch (TimeoutException) { opened = false; }
            if (!opened) throw new IOException(L.T("Der OneDrive-Dateieingang konnte nicht geöffnet werden.", "The OneDrive file request page could not be opened."));
            string[] nameParts = request.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string firstName = nameParts[0];
            string lastName = nameParts.Length > 1 ? string.Join(" ", nameParts.Skip(1)) : firstName;
            string fileName = "DHN-Anfrage-" + request.Id + ".json";
            bool fileSelected = false, submitted = false, visible = false;
            var until = DateTime.UtcNow.AddSeconds(60);
            while (!visible || DateTime.UtcNow < until)
            {
                if (cancelled.Task.IsCompleted) throw new OperationCanceledException();
                if (!Allowed(core.Source)) throw new IOException(L.T("Der Dateieingang hat auf eine unerwartete Adresse weitergeleitet.", "The file request page redirected to an unexpected address."));
                string payload = JsonSerializer.Serialize(new { origin = target.GetLeftPart(UriPartial.Authority), name = fileName, contents = JsonSerializer.Serialize(request, WorkspaceConfiguration.Json), firstName, lastName, fileSelected, autoSubmit = fileSelected && !submitted && !visible });
                string script = """
                    (request => {
                      if (location.origin !== request.origin) return 'waiting';
                      const text = document.body?.innerText || '';
                      // Only Microsoft's own confirmation counts; it appears once the file is really stored.
                      const success = /^(?:your files? (?:has|have) been uploaded(?: successfully)?|your files were uploaded(?: successfully)?|files? (?:successfully uploaded|uploaded successfully)|upload (?:complete|successful)|(?:ihre |alle )?datei(?:en)? (?:wurde[n]? |sind )?(?:erfolgreich )?hochgeladen|hochladen (?:abgeschlossen|erfolgreich))[.!]?$/i;
                      if (request.fileSelected && text.split(/\r?\n/).some(line => success.test(line.trim()))) return 'success';
                      const fieldLabel = input => [input.getAttribute('aria-label'), input.placeholder, input.name, input.id,
                        ...(Array.from(input.labels || []).map(label => label.textContent)),
                        ...(input.getAttribute('aria-labelledby') || '').split(/\s+/).map(id => document.getElementById(id)?.textContent)].filter(Boolean).join(' ');
                      const fields = Array.from(document.querySelectorAll('input:not([type=file]):not([type=hidden]):not([type=checkbox]):not([type=radio])')).filter(input => input.offsetParent !== null);
                      // Without a readable label the form's order applies: first name, then last name.
                      const byLabel = fields.some(input => /first.?name|given.?name|vorname|last.?name|surname|nachname/i.test(fieldLabel(input)));
                      for (const [index, input] of fields.entries()) {
                        const label = fieldLabel(input);
                        const value = byLabel
                          ? (/first.?name|given.?name|vorname/i.test(label) ? request.firstName : /last.?name|surname|nachname|familienname/i.test(label) ? request.lastName : '')
                          : (index === 0 ? request.firstName : index === 1 ? request.lastName : '');
                        if (!value || input.value.length !== 0 || input.disabled || input.readOnly || document.activeElement === input) continue;
                        Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(input, value);
                        input.dispatchEvent(new Event('input', {bubbles:true}));
                        input.dispatchEvent(new Event('change', {bubbles:true}));
                      }
                      if (!request.fileSelected) {
                        const input = document.querySelector('input[type=file]:not([disabled])');
                        if (!input) return 'waiting';
                        const files = new DataTransfer();
                        files.items.add(new File([request.contents], request.name, {type:'application/json'}));
                        input.files = files.files;
                        input.dispatchEvent(new Event('input', {bubbles:true}));
                        input.dispatchEvent(new Event('change', {bubbles:true}));
                        return 'file-selected';
                      }
                      // Background attempt: click "Upload" once, only when every visible field has a value.
                      if (request.autoSubmit && fields.every(input => input.value.trim().length !== 0)) {
                        const button = Array.from(document.querySelectorAll('button, input[type=submit], [role=button]')).find(element => {
                          const label = (element.getAttribute('aria-label') || element.innerText || element.value || '').trim();
                          return !element.disabled && element.getAttribute('aria-disabled') !== 'true' && /^(?:upload(?:\s+(?:\d+\s+)?files?)?|(?:\d+\s+)?datei(?:en)? hochladen|hochladen)$/i.test(label);
                        });
                        if (button) { button.click(); return 'submitted'; }
                      }
                      return 'waiting';
                    })
                    """ + "(" + payload + ")";
                string? result = JsonSerializer.Deserialize<string>(await core.ExecuteScriptAsync(script));
                if (result == "success") { log = "success"; return; }
                if (result == "file-selected") fileSelected = true;
                if (result == "submitted") { submitted = true; until = DateTime.UtcNow.AddSeconds(45); }
                // No confirmation in the background: show the form. After a click it shows OneDrive's current state, so the
                // participant sees whether the upload went through and nothing is sent twice by the launcher.
                if (!visible && DateTime.UtcNow >= until)
                {
                    visible = true; log = submitted ? "revealed-after-submit" : "revealed";
                    Reveal(); uploadView.Focus();
                    Status.Text = L.T("Bitte schließ die Anfrage im OneDrive-Fenster selbst ab.", "Please finish the request in the OneDrive window.");
                    until = DateTime.UtcNow.AddMinutes(10);
                }
                await Task.WhenAny(Task.Delay(TimeSpan.FromMilliseconds(700)), cancelled.Task);
            }
            log = "timeout";
            throw new IOException(L.T("OneDrive hat keinen Upload bestätigt.", "OneDrive did not confirm an upload."));
        }
        finally
        {
            // Diagnosis for the admin: what the form looked like at the end (labels and visible text, no address or token).
            try
            {
                string snapshot = uploadView.CoreWebView2 == null ? "" : JsonSerializer.Deserialize<string>(await uploadView.CoreWebView2.ExecuteScriptAsync("""
                    (() => {
                      const label = e => (e.getAttribute('aria-label') || e.innerText || e.value || e.placeholder || e.name || '').trim().slice(0, 80);
                      return ['INPUTS: ' + Array.from(document.querySelectorAll('input')).map(e => e.type + ':' + label(e) + (e.type === 'file' ? '(' + (e.files?.length || 0) + ' files)' : '') + (e.disabled ? '(disabled)' : '')).join(' | '),
                              'BUTTONS: ' + Array.from(document.querySelectorAll('button, [role=button], input[type=submit]')).map(e => label(e) + (e.disabled || e.getAttribute('aria-disabled') === 'true' ? '(disabled)' : '')).join(' | '),
                              'TEXT:', (document.body?.innerText || '').slice(0, 4000)].join('\n');
                    })()
                    """)) ?? "";
                File.WriteAllText(Path.Combine(settingsDirectory, "registration-log.txt"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} v{AppVersion.Text} result={(log.Length == 0 ? "cancelled/error" : log)}\n{snapshot}");
            }
            catch { }
            closing = true;
            if (log == "success" && window.Left > -10000) await Task.Delay(1500); // let the participant see Microsoft's confirmation
            window.Close();
        }
    }

    // A copy of every request on the desktop: if OneDrive loses it, the participant sends this file to the admin,
    // who drops it into the registration folder. Contains only name, email, invite code and a random id.
    private string SaveRequestCopy(RegistrationRequest request)
    {
        try
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "DHN-Anfrage-" + request.Id + ".json");
            File.WriteAllText(path, JsonSerializer.Serialize(request, WorkspaceConfiguration.Json));
            return path;
        }
        catch { return ""; }
    }
}
