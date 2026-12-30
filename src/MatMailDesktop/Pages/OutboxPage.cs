using Avalonia.Controls;
using MatDesktop;
using MatMailDesktop.Core.Business;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Dialogs;

namespace MatMailDesktop.Pages;

/// <summary>What waits to go out, what could not, and what is written only here so far.</summary>
internal sealed class OutboxPage : Page
{
    private readonly StackPanel _rows = new() { Spacing = 10 };
    private string _drawn = "";

    public OutboxPage(MainWindow window) : base(window, T("Postausgang", "Outbox")) => Frame.Body = MatPage.FormBody(_rows, 880);

    /// <summary>A draft that lies at its account is seen there.</summary>
    internal static IEnumerable<Letter> Shown(MatMailApp core) => core.Store.Letters().Where(letter => letter.State != LetterState.Draft || letter.RemoteDraft is null && !letter.IsEmptyDraft);

    public override void Refresh()
    {
        var letters = Shown(Core).ToList();
        var drawn = string.Join('|', letters.Select(letter => $"{letter.ClientId}{letter.State}{letter.SendAt}{letter.Problem}{letter.UpdatedAt}"));
        if (drawn == _drawn && _rows.Children.Count > 0) return;
        _drawn = drawn;
        _rows.Children.Clear();
        if (letters.Count == 0) _rows.Children.Add(new MatEmptyState("check", T("Alles ist unterwegs", "Everything is on its way"), T("Hier wartet nichts.", "Nothing waits here.")));
        foreach (var letter in letters) _rows.Children.Add(Row(letter));
    }

    private Border Row(Letter letter)
    {
        var (icon, colour, state) = letter.State switch
        {
            LetterState.Failed => ("alert", "Mat.Danger", T("Nicht gesendet", "Not sent")),
            LetterState.Unclear => ("alert", "Mat.Warning", T("Unklar, ob die Nachricht angekommen ist", "Unclear whether the message arrived")),
            LetterState.Sending => ("send", "Mat.TextMuted", T("Wird gesendet …", "Sending …")),
            LetterState.Draft => ("file", "Mat.TextMuted", T("Entwurf, nur auf diesem Computer", "Draft, only on this computer")),
            _ when letter.IsOut => ("check", "Mat.TextMuted", T("Gesendet. Die Kopie im Ordner „Gesendet“ fehlt noch.", "Sent. The copy in “Sent” is still missing.")),
            _ when letter.SendAt is { } at && at > Core.Time.GetUtcNow().AddMinutes(1) => ("clock", "Mat.TextMuted", F("Geplant: {0}", "Planned: {0}", Words.When(at))),
            _ => ("clock", "Mat.TextMuted", T("Wartet auf die Verbindung", "Waits for the connection"))
        };
        var actions = new MatActionBar();
        if (letter.State is LetterState.Failed or LetterState.Unclear) actions.Children.Add(Ui.Button("send", T("Noch einmal senden", "Send again"), () => Again(letter), isPrimary: letter.State == LetterState.Failed));
        if (letter.State == LetterState.Unclear) actions.Children.Add(Ui.Button("check", T("Ist angekommen", "It arrived"), () => Core.FileAsSent(letter.ClientId)));
        if (letter.State != LetterState.Sending && !letter.IsOut) actions.Children.Add(Ui.Button("edit", T("Bearbeiten", "Edit"), () => Edit(letter)));
        if (letter.State != LetterState.Sending) actions.Children.Add(Ui.Icon("trash", T("Verwerfen", "Discard"), () => Discard(letter)));
        var title = letter.Subject.Length > 0 ? letter.Subject : T("(kein Betreff)", "(no subject)");
        var column = new StackPanel { Spacing = 8, Children = { Ui.Row(Ui.Glyph(icon, colour), title, $"{F("An {0}", "To {0}", string.Join(", ", letter.Everybody))}\n{state}{(letter.Problem.Length > 0 ? ": " + letter.Problem : "")}", wraps: true), actions } };
        return Ui.Card(column, 16);
    }

    private async void Again(Letter letter)
    {
        if (letter.State == LetterState.Unclear && !await ConfirmDialog.AskAsync(Window, T("Noch einmal senden?", "Send again?"), T("Wenn die Nachricht schon angekommen ist, kommt sie ein zweites Mal.", "If the message has arrived already, it comes a second time."), T("Senden", "Send"))) return;
        Core.SendAgain(letter.ClientId);
    }

    private void Edit(Letter letter)
    {
        var back = letter.State == LetterState.Draft ? letter : Core.TakeBack(letter.ClientId);
        if (back is null) Frame.Message.Show(T("Die Nachricht ist schon unterwegs.", "The message is on its way already."));
        else Window.Shell.Show(back);
    }

    private async void Discard(Letter letter)
    {
        if (await ConfirmDialog.AskAsync(Window, T("Nachricht verwerfen?", "Discard the message?"), T("Sie wird dann nicht gesendet.", "It is not sent then."), T("Verwerfen", "Discard"), isDestructive: true)) Core.Discard(letter.ClientId);
    }
}
