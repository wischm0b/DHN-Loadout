using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DHN.Launcher;

// Short guide on the very first start; it can be reopened from the status bar.
public partial class MainWindow
{
    private Border? guideOverlay;
    private string GuideSeenPath => Path.Combine(settingsDirectory, "guide-seen");

    private void ShowGuideOnFirstStart()
    {
        // People who already used an earlier version are past the sign-up steps.
        if (!File.Exists(GuideSeenPath) && !File.Exists(Path.Combine(settingsDirectory, "registration-visited"))) ShowGuide();
    }

    private void ShowGuide_Click(object sender, MouseButtonEventArgs e) => ShowGuide();

    private void ShowGuide()
    {
        if (guideOverlay != null || Content is not Grid root) return;
        var card = new StackPanel();
        card.Children.Add(Label(L.T("Willkommen bei DHN Loadout", "Welcome to DHN Loadout"), 25, null, true));
        var intro = Label(L.T("So kommst du in wenigen Schritten zu den Spielen der Crew:", "A few steps and you are ready to play with the crew:"), 14, Muted); intro.Margin = new Thickness(0, 6, 0, 14); card.Children.Add(intro);
        var steps = new[]
        {
            (L.T("Zugang anfragen", "Request access"), L.T("Auf „Zugang anfragen“ klicken und Name, E-Mail und den Einladungscode eintragen.", "Click “Request access” and enter your name, email and the invite code.")),
            (L.T("Einladung annehmen", "Accept the invitation"), L.T("Microsoft schickt dir eine Einladung an diese E-Mail-Adresse. Einmal annehmen. Die OneDrive-Seite, die sich dabei im Browser öffnet, kannst du schließen; weiter geht es hier in DHN Loadout.", "Microsoft sends an invitation to that email address. Accept it once. You can close the OneDrive page that opens in your browser and continue here in DHN Loadout.")),
            (L.T("Anmelden", "Sign in"), L.T("Mit „Mit Microsoft anmelden“ einloggen, mit derselben E-Mail-Adresse.", "Use “Sign in with Microsoft” with the same email address.")),
            (L.T("Spiele installieren", "Install games"), L.T("Beim ersten Installieren wählst du deinen Spieleordner. Downloads werden geprüft und automatisch entpackt.", "On your first install you pick a games folder. Downloads are verified and unpacked automatically.")),
            (L.T("Mitmachen", "Join in"), L.T("Unter „Als nächstes“ abstimmen, Spiele vorschlagen, kommentieren und im Chat schreiben.", "Vote under “Up next”, suggest games, comment and chat."))
        };
        for (int i = 0; i < steps.Length; i++)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
            var number = new Border
            {
                Width = 30, Height = 30, CornerRadius = new CornerRadius(15), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 14, 0),
                Background = new LinearGradientBrush(Color.FromRgb(105, 69, 212), Color.FromRgb(36, 124, 165), 45),
                Child = new TextBlock { Text = (i + 1).ToString(), FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
            DockPanel.SetDock(number, Dock.Left); row.Children.Add(number);
            var text = new StackPanel();
            text.Children.Add(Label(steps[i].Item1, 15, null, true));
            var detail = Label(steps[i].Item2, 13, Muted); detail.Margin = new Thickness(0, 2, 0, 0); text.Children.Add(detail);
            row.Children.Add(text);
            card.Children.Add(row);
        }
        var hint = Label(L.T("Diese Anleitung findest du jederzeit unten rechts unter „Anleitung“.", "You can open this guide any time via “Guide” in the bottom right corner."), 12, Muted); hint.Margin = new Thickness(0, 4, 0, 0); card.Children.Add(hint);
        var start = new Button { Content = L.T("Los geht's", "Let's go"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0), Padding = new Thickness(22, 11, 22, 11) };
        start.Click += (_, _) => CloseGuide();
        card.Children.Add(start);
        guideOverlay = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(205, 8, 10, 22)),
            Child = new Border
            {
                Width = 560, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(30),
                CornerRadius = new CornerRadius(26), Background = new LinearGradientBrush(Color.FromRgb(30, 27, 56), Color.FromRgb(16, 22, 37), 95),
                BorderBrush = new LinearGradientBrush(Color.FromRgb(181, 76, 255), Color.FromRgb(50, 176, 221), 45), BorderThickness = new Thickness(1.5), Child = card
            }
        };
        Grid.SetRowSpan(guideOverlay, Math.Max(1, root.RowDefinitions.Count));
        guideOverlay.MouseLeftButtonDown += (_, args) => { if (ReferenceEquals(args.OriginalSource, guideOverlay)) CloseGuide(); };
        root.Children.Add(guideOverlay);
        start.Focus();
    }

    private void CloseGuide()
    {
        if (guideOverlay == null || Content is not Grid root) return;
        root.Children.Remove(guideOverlay); guideOverlay = null;
        try { Directory.CreateDirectory(settingsDirectory); File.WriteAllText(GuideSeenPath, "1"); } catch { }
    }

    private void LanguageSwitch_Click(object sender, MouseButtonEventArgs e)
    {
        bool english = !L.English;
        if (MessageBox.Show(english ? "Switch DHN Loadout to English? The launcher restarts." : "DHN Loadout auf Deutsch umstellen? Der Launcher startet neu.",
            "DHN Loadout", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try { L.Save(english); }
        catch (Exception ex) { Status.Text = ex.Message; return; }
        if (downloads.Any(entry => entry.IsActive)) { Status.Text = L.T("Die Sprache wechselt beim nächsten Start.", "The language changes at the next start."); return; }
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(System.Reflection.Assembly.GetExecutingAssembly().Location) { UseShellExecute = false });
        Application.Current.Shutdown();
    }
}
