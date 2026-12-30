using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using MatMailDesktop.Core.Business;
using MatDesktop;

namespace MatMailDesktop.Pages;

/// <summary>Reached through the version at the foot of the menu, as in the other programs.</summary>
internal sealed class AboutPage : Page
{
    public const string Repository = "https://github.com/Real-TTX/MatMailDesktop";
    private readonly TextBlock _update = Ui.Text("", "MatText.Muted");

    public AboutPage(MainWindow window) : base(window, T("Über MatMail", "About MatMail"))
    {
        var mark = Ui.WordMark().Use(TextBlock.FontSizeProperty, "Mat.FontSize2xl");
        mark.HorizontalAlignment = HorizontalAlignment.Left;
        var what = Ui.Text(T("MatMail Desktop für Windows, macOS und Linux", "MatMail Desktop for Windows, macOS and Linux"));
        what.FontWeight = Avalonia.Media.FontWeight.SemiBold;
        var head = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 18,
            Children =
            {
                new Image { Source = Ui.Logo, Width = 88, Height = 88 },
                new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 4, Children = { mark, what, new SelectableTextBlock { Text = MatVersion.Format(App.Version, App.Channel) } } }
            }
        };
        var toUpdates = Ui.Button("download", "Updates", () => window.ShowSettings(SettingsTab.Updates)).Docked(Dock.Right);
        var updates = new Border { Padding = new Thickness(14, 12), Child = new DockPanel { Children = { toUpdates, new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { _update } } } } }
            .Use(Border.BackgroundProperty, "Mat.Surface2").Use(Border.CornerRadiusProperty, "Mat.RadiusLg");
        var facts = new MatFacts
        {
            LabelWidth = 110,
            Facts =
            [
                new MatFact("System", $"{RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture}), .NET {Environment.Version}"),
                new MatFact("Computer", MatMailApp.ComputerName),
                new MatFact(T("Daten", "Data"), window.Core.Paths.DataFolder)
            ]
        };
        var card = Ui.Card(new StackPanel
        {
            Spacing = 18,
            Children =
            {
                head, updates, Ui.Text(T("E-Mail in Ruhe, mit deinem Server, deinem Anbieter oder ganz lokal.", "Email, calmly: with your server, your provider or all on your own.")), facts,
                Ui.Text(T("© Matthias Schmoldt. Gestaltung und Symbole: MatDesign (Symbole: Lucide, ISC-Lizenz). Avalonia, SkiaSharp, MailKit, HtmlSanitizer, AngleSharp und .NET (MIT), SQLite.",
                    "© Matthias Schmoldt. Design and icons: MatDesign (icons: Lucide, ISC license). Avalonia, SkiaSharp, MailKit, HtmlSanitizer, AngleSharp and .NET (MIT), SQLite."), "MatText.Faint")
            }
        }, 24);
        card.VerticalAlignment = VerticalAlignment.Top;
        Frame.Body = MatPage.FormBody(card, 680);
        Frame.SetFooter(new MatActionBar { Children = { Ui.Button("external", T("Projekt auf GitHub", "Project on GitHub"), () => Ui.OpenExternal(Repository)), Ui.Button("file-text", T("Tastenkürzel", "Shortcuts"), () => ShortcutsPage.Show(window)), Ui.Button("back", T("Zurück", "Back"), () => window.Go(MainWindow.Inbox)) } });
    }

    public override void Refresh() => _update.Text = SettingsPage.UpdateWords(Window.Updater);
}
