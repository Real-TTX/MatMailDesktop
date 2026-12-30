using MatMailDesktop.Browser;
using MatMailDesktop.Core.Business;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Writing;

namespace MatMailDesktop;

/// <summary>What the windows of one MatMail share: the mail, the pages of the browser and the letters that are open.</summary>
internal sealed class Shell(MatMailApp core, Updater? updater = null) : IDisposable
{
    private readonly List<ComposeWindow> _windows = [];

    public MatMailApp Core { get; } = core;
    /// <summary>null in a test.</summary>
    public Updater? Updater { get; } = updater;
    public LocalPages Pages { get; } = new();
    public IReadOnlyList<ComposeWindow> Windows => _windows;

    /// <summary>A letter has just been put into the outbox: for some seconds it can be taken back.</summary>
    public event Action<Letter>? LetterSent;
    internal void TellSent(Letter letter) => LetterSent?.Invoke(letter);

    /// <summary>Opens a letter in a window of its own; one that is open comes to the front.</summary>
    public ComposeWindow Show(Letter letter)
    {
        if (_windows.FirstOrDefault(one => one.Letter.ClientId == letter.ClientId) is { } open)
        {
            open.BringToFront();
            return open;
        }
        Core.Open(letter.ClientId);
        var window = new ComposeWindow(this, letter);
        _windows.Add(window);
        window.Closed += (_, _) => _windows.Remove(window);
        window.Show();
        return window;
    }

    public ComposeWindow? New(params string[] to) => Core.DefaultSender is { } sender ? Show(Core.Writer.New(sender, Core.SignatureOf(sender.Account, isAnswer: false), to)) : null;

    public ComposeWindow? FromLink(string link) => Core.DefaultSender is { } sender ? Show(Core.Writer.FromLink(link, sender, Core.SignatureOf(sender.Account, isAnswer: false))) : null;

    /// <summary>An answer or a forwarding; the text of the message is fetched if it is not here.</summary>
    public async Task<ComposeWindow?> AnswerAsync(Message message, AnswerMode mode, CancellationToken cancellationToken)
    {
        var raw = await Core.RawAsync(message, cancellationToken);
        if ((Core.SenderFor(message, raw) ?? Core.DefaultSender) is not { } sender) return null;
        List<string> mine = [.. Core.Senders.Select(one => one.Address)];
        var signature = Core.SignatureOf(sender.Account, isAnswer: true);
        return Show(await Task.Run(() => Core.Writer.AnswerAsync(message, raw, mode, sender, mine, signature, cancellationToken), cancellationToken));
    }

    /// <summary>Goes on with a draft: with the letter that is here, if this computer began it.</summary>
    public async Task<ComposeWindow?> ContinueAsync(Message draft, CancellationToken cancellationToken)
    {
        if (Core.Store.Letters(draft.Account).FirstOrDefault(one => one.State == LetterState.Draft && one.RemoteDraft == draft.Remote) is { } known) return Show(known);
        var raw = await Core.RawAsync(draft, cancellationToken);
        if ((Core.SenderFor(draft, raw) ?? Core.DefaultSender) is not { } sender) return null;
        return Show(await Task.Run(() => Core.Writer.FromDraftAsync(draft, raw, sender, cancellationToken), cancellationToken));
    }

    /// <summary>Everything that is being written is kept before the program ends.</summary>
    public async Task CloseAsync()
    {
        foreach (var window in _windows.ToList()) await window.CloseAsync();
    }

    public void Dispose() => Pages.Dispose();
}
