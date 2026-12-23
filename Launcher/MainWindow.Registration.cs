using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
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
                Status.Text = L.T("Registrierungsanfrage wird übertragen …", "Sending registration request …");
                await UploadRegistrationAsync(card, request);
                Status.Text = L.T("Anfrage erfolgreich übertragen. Warte auf die Freigabe durch den Administrator.", "Request sent. Wait for the admin to approve it.");
                code.Clear();
            }
            catch (IOException ex) when (lastRegistrationRequest != null)
            {
                // Fallback: the request as a file on the desktop. The admin puts it into the registration folder and
                // approves it there as usual. It contains only name, email, invite code and a random id.
                string fallback = "";
                try
                {
                    fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "DHN-Anfrage-" + lastRegistrationRequest.Id + ".json");
                    File.WriteAllText(fallback, JsonSerializer.Serialize(lastRegistrationRequest, WorkspaceConfiguration.Json));
                }
                catch { fallback = ""; }
                Status.Text = ex.Message + (fallback.Length == 0 ? "" : L.T($" Die Anfrage liegt jetzt als Datei „{Path.GetFileName(fallback)}“ auf deinem Desktop: schick sie dem Administrator.", $" The request is now saved as “{Path.GetFileName(fallback)}” on your desktop: send it to the admin."));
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

    private async Task UploadRegistrationAsync(Panel card, RegistrationRequest request)
    {
        if (!TrustedNavigation.TryHttps(configuration.RegistrationUrl, out var target) || !target.IdnHost.EndsWith(".sharepoint.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(L.T("Die Registrierung benötigt den vollständigen SharePoint-Dateianforderungslink.", "Registration needs the full SharePoint file request link."));
        // A separate browser profile keeps the anonymous upload apart from the Microsoft login session.
        using var uploadView = new WebView2 { Visibility = Visibility.Collapsed, Width = 900, Height = 600 };
        card.Children.Add(uploadView);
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
            if (!await loaded.Task.WaitAsync(TimeSpan.FromSeconds(30))) throw new IOException(L.T("Der OneDrive-Dateieingang konnte nicht geöffnet werden.", "The OneDrive file request page could not be opened."));
            string[] nameParts = request.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string firstName = nameParts[0];
            string lastName = nameParts.Length > 1 ? string.Join(" ", nameParts.Skip(1)) : firstName;
            bool fileSelected = false, submitted = false;
            string name = "DHN-Anfrage-" + request.Id + ".json";
            // 75 seconds to fill in the form; after the click on "Upload" another two minutes for slow connections.
            var until = DateTime.UtcNow.AddSeconds(75);
            string hint = "";
            while (DateTime.UtcNow < until)
            {
                if (!Allowed(core.Source)) throw new IOException(L.T("Der Dateieingang hat auf eine unerwartete Adresse weitergeleitet.", "The file request page redirected to an unexpected address."));
                string payload = JsonSerializer.Serialize(new { origin = target.GetLeftPart(UriPartial.Authority), name, contents = JsonSerializer.Serialize(request, WorkspaceConfiguration.Json), firstName, lastName, fileSelected, submitted });
                string script = """
                    (request => {
                      if (location.origin !== request.origin) return 'waiting';
                      const text = document.body?.innerText || '';
                      // Microsoft words the confirmation differently by language and version, so match the gist, not one exact sentence.
                      const success = /(?:(?:have been|were|was|successfully)\s+uploaded|uploaded\s+successfully|upload\s+(?:complete|successful|finished)|(?:wurde|wurden|sind|ist|erfolgreich)\s+hochgeladen|hochladen\s+(?:abgeschlossen|erfolgreich)|hochgeladen\s*[.!]?$)/i;
                      const lines = text.split(/\r?\n/).map(line => line.trim()).filter(line => line.length > 0 && line.length < 160);
                      if (request.submitted && lines.some(line => success.test(line))) return 'success';
                      if (request.submitted) {
                        const problem = lines.find(line => /fehler|error|erforderlich|required|nicht m(?:ö|oe)glich|failed|fehlgeschlagen|try again|erneut/i.test(line));
                        if (problem) return 'problem:' + problem;
                      }
                      const fieldLabel = input => [input.getAttribute('aria-label'), input.placeholder, input.name, input.id,
                        ...(Array.from(input.labels || []).map(label => label.textContent)),
                        ...(input.getAttribute('aria-labelledby') || '').split(/\s+/).map(id => document.getElementById(id)?.textContent)].filter(Boolean).join(' ');
                      for (const input of document.querySelectorAll('input:not([type=file]):not([type=hidden])')) {
                        const label = fieldLabel(input);
                        const value = /first.?name|given.?name|vorname/i.test(label) ? request.firstName : /last.?name|surname|nachname|familienname/i.test(label) ? request.lastName : '';
                        if (!value || input.value === value || input.disabled || input.readOnly) continue;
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
                      if (!request.submitted) {
                        const button = Array.from(document.querySelectorAll('button, input[type=submit], [role=button]')).find(element => {
                          const label = (element.getAttribute('aria-label') || element.innerText || element.value || '').trim();
                          const style = getComputedStyle(element);
                          return !element.disabled && element.getAttribute('aria-disabled') !== 'true' && style.display !== 'none' && style.visibility !== 'hidden' &&
                            /^(?:upload(?:\s+(?:\d+\s+)?files?)?|(?:\d+\s+)?datei(?:en)? hochladen|hochladen)$/i.test(label);
                        });
                        if (button) { button.click(); return 'submitted'; }
                      }
                      return 'waiting';
                    })
                    """ + "(" + payload + ")";
                string? result = JsonSerializer.Deserialize<string>(await core.ExecuteScriptAsync(script));
                if (result == "success") return;
                if (result == "file-selected") fileSelected = true;
                if (result == "submitted" && !submitted) { submitted = true; until = DateTime.UtcNow.AddSeconds(120); }
                if (result?.StartsWith("problem:", StringComparison.Ordinal) == true) hint = result.Substring(8);
                await Task.Delay(TimeSpan.FromMilliseconds(800));
            }
            // Diagnosis for the admin: what the form looked like at the end (labels and visible text, no address or token).
            try
            {
                string snapshot = JsonSerializer.Deserialize<string>(await core.ExecuteScriptAsync("""
                    (() => {
                      const label = e => (e.getAttribute('aria-label') || e.innerText || e.value || e.placeholder || e.name || '').trim().slice(0, 80);
                      return ['INPUTS: ' + Array.from(document.querySelectorAll('input')).map(e => e.type + ':' + label(e) + (e.disabled ? '(disabled)' : '')).join(' | '),
                              'BUTTONS: ' + Array.from(document.querySelectorAll('button, [role=button], input[type=submit]')).map(e => label(e) + (e.disabled || e.getAttribute('aria-disabled') === 'true' ? '(disabled)' : '')).join(' | '),
                              'TEXT:', (document.body?.innerText || '').slice(0, 4000)].join('\n');
                    })()
                    """)) ?? "";
                File.WriteAllText(Path.Combine(settingsDirectory, "registration-log.txt"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} v{AppVersion.Text} fileSelected={fileSelected} submitted={submitted}\n{snapshot}");
            }
            catch { }
            throw new IOException(submitted ? L.T("OneDrive hat den Upload nicht bestätigt. Vielleicht ist die Anfrage trotzdem angekommen; frag beim Administrator nach. Ein erneuter Versuch schadet nicht.", "OneDrive did not confirm the upload. The request may still have arrived; check with the admin. Trying again does no harm.") + (hint.Length == 0 ? "" : " (OneDrive: " + hint + ")") : L.T("OneDrive konnte die Anfrage nicht automatisch übertragen. Der Dateianforderungslink oder die Uploadseite muss überprüft werden.", "OneDrive could not send the request automatically. The file request link or upload page needs checking."));
        }
        finally { card.Children.Remove(uploadView); }
    }
}
