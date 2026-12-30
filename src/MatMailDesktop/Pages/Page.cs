using Avalonia.Controls;
using MatDesktop;
using MatMailDesktop.Core.Business;
using MatMailDesktop.Core.Sources;
using Microsoft.Extensions.Logging;

namespace MatMailDesktop.Pages;

/// <summary>What stands beside the menu.</summary>
internal abstract class WindowPage(MainWindow window) : UserControl
{
    private readonly CancellationTokenSource _left = new();

    protected override Type StyleKeyOverride => typeof(UserControl);
    protected MainWindow Window { get; } = window;
    protected MatMailApp Core => Window.Core;
    /// <summary>Ends with the page.</summary>
    protected CancellationToken Left => _left.Token;

    /// <summary>The mail, an account or a connection has changed.</summary>
    public virtual void Refresh() { }

    public virtual void Leave() => _left.Cancel();

    /// <summary>What goes wrong when somebody presses a button, as a sentence. null: nothing to say.</summary>
    internal static string? WordsOf(Exception exception) => exception switch
    {
        OperationCanceledException => null,
        SourceException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException => exception.Message,
        HttpRequestException => T("Der Server ist gerade nicht erreichbar.", "The server cannot be reached right now."),
        _ => T("Das hat nicht geklappt. Im Protokoll steht mehr.", "That did not work. The log says more.")
    };
}

/// <summary>A page in the frame every program of the family has: title, messages, content, buttons below.</summary>
internal abstract class Page : WindowPage
{
    protected Page(MainWindow window, string title, string? intro = null) : base(window)
    {
        Frame = new MatPage(title, intro);
        Content = Frame;
    }

    protected MatPage Frame { get; }
    /// <summary>The fields of a form: what is wrong with one of them stands there.</summary>
    protected MatFormFields Fields { get; } = new();

    /// <summary>Runs what a button does; what goes wrong is said on the page.</summary>
    /// <returns>True when it has worked and the page is still open.</returns>
    protected async Task<bool> TryAsync(Func<Task> work)
    {
        Frame.Message.Hide();
        Fields.Clear();
        try
        {
            await work();
            return !Left.IsCancellationRequested;
        }
        catch (Exception) when (Left.IsCancellationRequested) { }
        catch (FormException exception) { Fields.ShowError(exception.Field, exception.Message); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (WordsOf(exception) is { } words) Frame.Message.Show(words, MatInfoSeverity.Error);
            if (exception is not (OperationCanceledException or SourceException)) Core.LogFor<Page>().LogError(exception, "A page could not do something");
        }
        return false;
    }

    protected void Run(Func<Task> work) => _ = TryAsync(work);

    /// <summary>Save: once, and then on to somewhere else.</summary>
    protected Button Save(Func<Task> work, Action then, string? text = null, string icon = "check")
    {
        Button button = null!;
        button = Ui.Button(icon, text ?? T("Speichern", "Save"), async () =>
        {
            button.IsEnabled = false;
            var isDone = await TryAsync(work);
            button.IsEnabled = true;
            if (isDone) then();
        }, isPrimary: true);
        button.IsDefault = true;
        return button;
    }

    protected static Button Back(Action to) => Ui.Button("back", T("Zurück", "Back"), to);

    /// <summary>Deletes after a question.</summary>
    protected Button Delete(string text, string question, Func<Task> work, Action then, string? confirm = null) => Ui.Danger("trash", text, async () =>
    {
        if (await Dialogs.ConfirmDialog.AskAsync(Window, text + "?", question, confirm ?? T("Löschen", "Delete"), isDestructive: true) && await TryAsync(work)) then();
    });
}

/// <summary>Something typed into a field cannot be used; it is said at the field.</summary>
internal sealed class FormException(string field, string message) : Exception(message)
{
    public string Field { get; } = field;
}
