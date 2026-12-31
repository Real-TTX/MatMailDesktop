using Avalonia.Controls;
using MatDesktop;
using MatMailDesktop.Browser;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Writing;

namespace MatMailDesktop.Pages;

/// <summary>A form with a text: a signature or a template.</summary>
internal abstract class TextPage : Page
{
    protected TextPage(MainWindow window, string title, string html, string hint) : base(window, title)
    {
        Editor = new EditorPage(window.Shell.Pages, Core.Paths.BrowserFolder, html, hint);
        Editor.PictureWanted += () => Frame.Message.Show(T("Füge das Bild aus der Zwischenablage ein.", "Paste the picture from the clipboard."));
        Editor.Failed += words => Frame.Message.Show(words, MatInfoSeverity.Error);
    }

    protected EditorPage Editor { get; }

    /// <summary>The fields above, the text in the room that is left.</summary>
    protected void Show(Control fields)
    {
        fields.Margin = new Avalonia.Thickness(0, 0, 0, 14);
        Frame.Body = new DockPanel { Children = { fields.Docked(Dock.Top), new Border { BorderThickness = new Avalonia.Thickness(1), ClipToBounds = true, Child = Editor }.Use(Border.BorderBrushProperty, "Mat.Border") } };
    }

    protected void Home() => Window.ShowSettings(SettingsTab.Writing);

    protected static string NameOf(TextBox box) => box.Text?.Trim() is { Length: > 0 } name ? name : throw new FormException("name", T("Gib einen Namen ein.", "Enter a name."));

    public override void Leave()
    {
        base.Leave();
        Editor.Dispose();
    }
}

internal sealed class SignaturePage : TextPage
{
    public SignaturePage(MainWindow window, Signature? known) : base(window, known?.Name ?? T("Neue Signatur", "New signature"), known?.Html ?? "", T("Deine Signatur", "Your signature"))
    {
        var name = new TextBox { Text = known?.Name };
        var own = Core.Accounts.Where(account => account.IsImap).ToList();
        var fields = new StackPanel { Spacing = 10, MaxWidth = 760, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, MinWidth = 520, Children = { Fields.Add("name", T("Name", "Name"), name) } };
        List<(MailAccount Account, CheckBox New, CheckBox Reply)> uses = [];
        foreach (var account in own)
        {
            var (fresh, reply) = (new CheckBox { Content = T("Neue Nachrichten", "New messages"), IsChecked = known is not null && account.NewSignatureId == known.Id }, new CheckBox { Content = T("Antworten", "Replies"), IsChecked = known is not null && account.ReplySignatureId == known.Id });
            uses.Add((account, fresh, reply));
            var title = Ui.Text(account.Title, "MatText.FieldLabel");
            (title.VerticalAlignment, title.Margin) = (Avalonia.Layout.VerticalAlignment.Center, default);
            fields.Children.Add(new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 18, Children = { title, fresh, reply } });
        }
        Show(fields);
        Frame.SetFooter(MatPage.FormActions(Save(async () =>
        {
            var title = NameOf(name);
            await Editor.FlushAsync();
            var html = SafeHtml.CleanText(Editor.Html);
            var saved = Core.Store.Save((known ?? new Signature()) with { Name = title, Html = html, Text = MimeText.PlainText(html) });
            foreach (var (account, fresh, reply) in uses)
            {
                string? Of(CheckBox box, string? before) => box.IsChecked == true ? saved.Id : before == saved.Id ? null : before;
                var now = account with { NewSignatureId = Of(fresh, account.NewSignatureId), ReplySignatureId = Of(reply, account.ReplySignatureId) };
                if (now != account) Core.Save(now);
            }
            Core.Cloud.Kick();
        }, Home), Back(Home), known is null ? null : Delete(T("Signatur löschen", "Delete the signature"), T("Geschriebene Nachrichten behalten sie.", "Messages already written keep it."), () =>
        {
            Core.Store.Delete<Signature>(known.Id);
            Core.Cloud.Kick();
            return Task.CompletedTask;
        }, Home)));
        if (known is { IsNewer: true }) Frame.Message.Show(T("Eine neuere Version von MatMail hat das geschrieben. Hier kannst du es nur ansehen.", "A newer version of MatMail wrote this. Here you can only look at it."), MatInfoSeverity.Warning);
    }
}

internal sealed class TemplatePage : TextPage
{
    public TemplatePage(MainWindow window, Template? known) : base(window, known?.Name ?? T("Neue Vorlage", "New template"), known?.Html ?? "", T("Text der Vorlage", "Text of the template"))
    {
        var (name, subject) = (new TextBox { Text = known?.Name }, new TextBox { Text = known?.Subject });
        var fields = MatFormFields.Pair(Fields.Add("name", T("Name", "Name"), name), Fields.Add("subject", T("Betreff", "Subject"), subject));
        (fields.MaxWidth, fields.MinWidth, fields.HorizontalAlignment) = (760, 520, Avalonia.Layout.HorizontalAlignment.Left);
        Show(fields);
        Frame.SetFooter(MatPage.FormActions(Save(async () =>
        {
            var title = NameOf(name);
            await Editor.FlushAsync();
            var html = SafeHtml.CleanText(Editor.Html);
            Core.Store.Save((known ?? new Template()) with { Name = title, Subject = (subject.Text ?? "").Trim(), Html = html, Text = MimeText.PlainText(html) });
            Core.Cloud.Kick();
        }, Home), Back(Home), known is null ? null : Delete(T("Vorlage löschen", "Delete the template"), T("Das lässt sich nicht rückgängig machen.", "This cannot be undone."), () =>
        {
            Core.Store.Delete<Template>(known.Id);
            Core.Cloud.Kick();
            return Task.CompletedTask;
        }, Home)));
        if (known is { IsNewer: true }) Frame.Message.Show(T("Eine neuere Version von MatMail hat das geschrieben. Hier kannst du es nur ansehen.", "A newer version of MatMail wrote this. Here you can only look at it."), MatInfoSeverity.Warning);
    }
}

/// <summary>A search that stands in the menu.</summary>
internal sealed class ViewPage : Page
{
    public ViewPage(MainWindow window, SavedView view) : base(window, view.Name.Length > 0 ? view.Name : T("Suche merken", "Save a search"))
    {
        var isNew = view.Name.Length == 0;
        var (name, query) = (new TextBox { Text = view.Name }, new TextBox { Text = view.Query });
        List<CheckBox> accounts = [.. Core.Accounts.Select(account => new CheckBox { Content = account.Title, Tag = account.Id, IsChecked = view.Accounts.Contains(account.Id) })];
        var form = new StackPanel { Spacing = 14, Children = { Fields.Add("name", T("Name", "Name"), name), Fields.Add("query", T("Suche", "Search"), query, T("Zum Beispiel: von:anna betreff:rechnung hat:anhang ist:ungelesen", "For example: from:anna subject:invoice has:attachment is:unread")) } };
        if (accounts.Count > 1)
        {
            var column = new StackPanel();
            column.Children.AddRange(accounts);
            form.Children.Add(Fields.Add("accounts", T("Nur in diesen Konten", "Only in these accounts"), column));
        }
        Frame.Body = MatPage.FormBody(form, 640);
        var id = view.Id;
        void To(string key) => window.Go(key);
        Frame.SetFooter(MatPage.FormActions(Save(() =>
        {
            if (name.Text?.Trim() is not { Length: > 0 } title) throw new FormException("name", T("Gib einen Namen ein.", "Enter a name."));
            if (query.Text?.Trim() is not { Length: > 0 } text) throw new FormException("query", T("Wonach soll gesucht werden?", "What should be searched for?"));
            Core.Store.Save(view with { Name = title, Query = text, Accounts = [.. accounts.Where(box => box.IsChecked == true).Select(box => (string)box.Tag!)], Order = isNew ? Core.Store.Records<SavedView>().Count : view.Order });
            Core.Cloud.Kick();
            window.Refresh();
            return Task.CompletedTask;
        }, () => To("view:" + id)), Back(() => To(isNew ? MainWindow.Inbox : "view:" + id)), isNew ? null : Delete(T("Suche löschen", "Delete the search"), T("Die E-Mails bleiben.", "The mail stays."), () =>
        {
            Core.Store.Delete<SavedView>(id);
            Core.Cloud.Kick();
            return Task.CompletedTask;
        }, () => To(MainWindow.Inbox))));
    }
}
