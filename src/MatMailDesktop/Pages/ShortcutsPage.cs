using Avalonia.Controls;
using MatDesktop;

namespace MatMailDesktop.Pages;

internal sealed class ShortcutsPage : Page
{
    private ShortcutsPage(MainWindow window, Action back) : base(window, T("Tastenkürzel", "Keyboard shortcuts"))
    {
        var command = OperatingSystem.IsMacOS() ? "⌘" : T("Strg+", "Ctrl+");
        var shift = OperatingSystem.IsMacOS() ? "⇧⌘" : T("Strg+Umschalt+", "Ctrl+Shift+");
        MatFacts Group(params (string Keys, string What)[] all) => new() { LabelWidth = 190, Facts = [.. all.Select(one => new MatFact(one.Keys, one.What))] };
        var column = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                MatFormFields.Section(T("Überall", "Everywhere"), isFirst: true),
                Ui.Card(Group((command + "N", T("Neue Nachricht", "New message")), (command + "F", T("Suchen", "Search")), (command + "1 … 4", T("Posteingang, Markiert, Entwürfe, Gesendet", "Inbox, starred, drafts, sent")), ("F5", T("Jetzt abrufen", "Check now")), (command + "B", T("Menü ein- und ausklappen", "Fold the menu")), (command + ",", T("Einstellungen", "Settings")))),
                MatFormFields.Section(T("Bei einer Unterhaltung", "With a conversation")),
                Ui.Card(Group(($"R, {command}R", T("Antworten", "Reply")), ($"A, {shift}R", T("Allen antworten", "Reply to all")), ($"F, {shift}F", T("Weiterleiten", "Forward")), ("E", T("Archivieren", "Archive")), (T("Entf", "Del"), T("Löschen", "Delete")), ("V", T("Verschieben", "Move")), ("S", T("Markieren", "Star")), ("U", T("Gelesen oder ungelesen", "Read or unread")), ("J, K", T("Nächste, vorherige", "Next, previous")), (command + "A", T("Alle auswählen", "Choose all")), ("Esc", T("Auswahl aufheben", "Clear the selection")), (command + "Z", T("Letzte Aktion zurücknehmen", "Undo the last action")))),
                MatFormFields.Section(T("Beim Schreiben", "While writing")),
                Ui.Card(Group((command + T("Eingabe", "Enter"), T("Senden", "Send")), (command + "K", T("Link", "Link")), ("Esc", T("Als Entwurf schließen", "Close as a draft"))))
            }
        };
        Frame.Body = MatPage.FormBody(column, 640);
        Frame.SetFooter(new MatActionBar { Children = { Back(back) } });
    }

    public static void Show(MainWindow window)
    {
        var where = window.Where;
        window.Open(where, () => new ShortcutsPage(window, () => window.Go(where)));
    }
}
