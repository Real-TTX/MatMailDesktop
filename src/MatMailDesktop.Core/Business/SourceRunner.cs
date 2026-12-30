using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Sources;
using MatMailDesktop.Core.Writing;

namespace MatMailDesktop.Core.Business;

/// <summary>
/// Keeps one source going: tells it what the person did, reads what is new and waits; beside that it sends letters and fetches the texts of the recent messages, so that none of it waits for a long round.
/// </summary>
internal sealed class SourceRunner : IAsyncDisposable
{
    private static readonly TimeSpan[] Pauses = [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2)];
    private readonly MatMailApp _app;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _stop = new();
    private readonly Signal _round = new(), _letters = new(), _texts = new();
    private readonly HashSet<long> _unreadable = [];
    private readonly Task _work;
    private DateTimeOffset _told;

    public SourceRunner(MatMailApp app, MailSource source)
    {
        (_app, Source, _log) = (app, source, app.LogFor<SourceRunner>());
        _work = Task.WhenAll(Task.Run(FollowAsync), Task.Run(LettersAsync), Task.Run(TextsAsync));
    }

    public MailSource Source { get; }
    public string Account => Source.Account.Id;
    public SourceState State { get; private set; } = SourceState.Connecting;
    /// <summary>What is wrong, for the person.</summary>
    public string Problem { get; private set; } = "";
    public RefusedCertificate? Certificate { get; private set; }
    /// <summary>When everything was last the same as at the source.</summary>
    public DateTimeOffset? LastRound { get; private set; }

    /// <summary>The person has done something, or wants to see what is new: now, not later.</summary>
    public void Kick() => _round.Set();
    public void KickLetters() => _letters.Set();

    private void Show(SourceState state, string problem = "", RefusedCertificate? certificate = null)
    {
        if (State == state && Problem == problem) return;
        (State, Problem, Certificate) = (state, problem, certificate);
        _app.TellState();
    }

    // ------------------------------------------------------------------------------------------------ the mailbox

    private async Task FollowAsync()
    {
        for (var failed = 0; !_stop.IsCancellationRequested;)
        {
            var pause = TimeSpan.Zero;
            try
            {
                await ApplyAsync(_stop.Token);
                var before = _app.Store.LastNumber();
                var isFirst = _app.Store.Meta("complete:" + Account) is null;
                await Source.PullAsync(BetweenAsync, _stop.Token);
                failed = 0;
                LastRound = _app.Time.GetUtcNow();
                Show(SourceState.Connected);
                _app.TellMail();
                _texts.Set();
                _letters.Set();
                if (isFirst) _app.Store.SetMeta("complete:" + Account, "1");
                else if (_app.Store.Fresh(Account, before) is { Count: > 0 } fresh) _app.TellFresh(fresh);
                if (_app.Store.NextOperation(Account) is null) await _round.WaitAsync(Source.WaitAsync, _stop.Token);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
            catch (SourceException exception)
            {
                _log.LogInformation("{Account}: {Trouble}: {Reason}", Account, exception.Trouble, (exception.InnerException ?? exception).Message);
                Show(exception.Trouble switch { Trouble.SignedOut or Trouble.Certificate => SourceState.SignedOut, Trouble.Locked => SourceState.Locked, _ => SourceState.Away }, exception.Message, exception.Certificate);
                // Nothing gets better by itself: a wrong password sent again and again locks the account.
                pause = State == SourceState.SignedOut ? Timeout.InfiniteTimeSpan : Pauses[Math.Min(failed++, Pauses.Length - 1)];
            }
            catch (Exception exception)
            {
                _log.LogError(exception, "{Account}: the round has failed", Account);
                Show(SourceState.Away, T("Etwas ist schiefgegangen. MatMail versucht es wieder.", "Something went wrong. MatMail tries again."));
                pause = Pauses[Math.Min(failed++, Pauses.Length - 1)];
            }
            if (pause != TimeSpan.Zero && !await _round.WaitAsync(stop => Task.Delay(pause, stop), _stop.Token)) return;
        }
    }

    private async Task BetweenAsync()
    {
        await ApplyAsync(_stop.Token);
        if (State != SourceState.Connected) Show(SourceState.Connected);
        // A long first round shows itself twice a second, not at every piece.
        if (_app.Time.GetUtcNow() - _told < TimeSpan.FromMilliseconds(500)) return;
        _told = _app.Time.GetUtcNow();
        _app.TellMail();
    }

    private async Task ApplyAsync(CancellationToken cancellationToken)
    {
        while (_app.Store.NextOperation(Account) is { } operation)
        {
            try { await Source.ApplyAsync(operation, cancellationToken); }
            catch (SourceException exception) when (exception.Trouble is Trouble.Refused or Trouble.Missing)
            {
                // What was shown here is not true: the folders are read again.
                _log.LogWarning("{Account}: {Kind} was refused: {Reason}", Account, operation.Kind, exception.Message);
                _app.Store.Finish(operation);
                _app.Store.Recheck(Account, operation.Folder, operation.Target);
                if (exception.Trouble == Trouble.Refused) _app.TellProblem(exception.Message);
                continue;
            }
            _app.Store.Finish(operation);
        }
    }

    // ------------------------------------------------------------------------------------------------ letters

    private async Task LettersAsync()
    {
        var isSure = false;
        for (var failed = 0; !_stop.IsCancellationRequested;)
        {
            var next = TimeSpan.FromMinutes(5);
            try
            {
                if (!isSure) isSure = await RecoverAsync();
                if (isSure) next = await SendDueAsync();
                failed = 0;
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
            catch (SourceException exception)
            {
                _log.LogInformation("{Account}: letters wait: {Reason}", Account, (exception.InnerException ?? exception).Message);
                next = Pauses[Math.Min(failed++, Pauses.Length - 1)];
                if (exception.Trouble == Trouble.SignedOut)
                {
                    Show(SourceState.SignedOut, exception.Message);
                    next = Timeout.InfiniteTimeSpan;
                }
            }
            catch (Exception exception)
            {
                _log.LogError(exception, "{Account}: sending has failed", Account);
                next = Pauses[Math.Min(failed++, Pauses.Length - 1)];
            }
            if (!await _letters.WaitAsync(stop => Task.Delay(next, stop), _stop.Token)) return;
        }
    }

    /// <summary>What was going out when the program ended.</summary>
    private async Task<bool> RecoverAsync()
    {
        foreach (var letter in _app.Store.Letters(Account).Where(letter => letter.State == LetterState.Sending || letter.IsOut))
        {
            var isOut = letter.IsOut ? true : await Source.FindSentAsync(letter, _stop.Token);
            if (isOut == false) _app.Store.Change(letter.ClientId, one => one with { State = LetterState.Waiting });
            else if (isOut is null) _app.Store.Change(letter.ClientId, one => one with { State = LetterState.Unclear });
            else if (letter.IsOut) _app.Store.Change(letter.ClientId, one => one with { State = LetterState.Waiting });
            else await DoneAsync(letter);
            _app.TellLetters();
        }
        return true;
    }

    private async Task<TimeSpan> SendDueAsync()
    {
        var now = _app.Time.GetUtcNow();
        var next = TimeSpan.FromMinutes(5);
        SourceException? away = null;
        foreach (var letter in _app.Store.Letters(Account))
        {
            _stop.Token.ThrowIfCancellationRequested();
            var due = letter.State switch
            {
                LetterState.Waiting => letter.SendAt ?? now,
                // Not at every key: when the person has paused, or has closed the window.
                LetterState.Draft when letter.IsDraftDirty && !letter.IsEmptyDraft => _app.IsOpen(letter.ClientId) ? letter.UpdatedAt.AddSeconds(5) : now,
                _ => DateTimeOffset.MaxValue
            };
            if (due == DateTimeOffset.MaxValue) continue;
            if (due > now)
            {
                if (due - now < next) next = due - now;
                continue;
            }
            try
            {
                if (letter.State == LetterState.Waiting) await SendAsync(letter);
                else await SaveDraftAsync(letter);
            }
            // The next letter may have better luck; a line that is dead is dead for all.
            catch (SourceException exception) { away = exception; if (exception.Trouble != Trouble.Away) break; }
        }
        return away is null ? next + TimeSpan.FromMilliseconds(20) : throw away;
    }

    private async Task SendAsync(Letter letter)
    {
        // Built and stored, then marked, and only then the first byte goes out.
        if (Source is ImapSource && _app.Store.Built(letter.ClientId) is null) _app.Store.KeepBuilt(letter.ClientId, LetterBuilder.Bytes(LetterBuilder.Build(letter, _app.Store)));
        if (_app.Store.Change(letter.ClientId, one => one with { State = LetterState.Sending, Problem = "" }, LetterState.Waiting) is not { } sending) return;
        _app.TellLetters();
        try
        {
            if (await Source.SendAsync(sending, _stop.Token) == SendResult.Sent) await DoneAsync(sending);
            else if (sending.Tries >= 20) await DoneAsync(sending); // it is out; a copy that cannot be filed for hours is given up
            else
            {
                _app.Store.Change(letter.ClientId, one => one with { State = LetterState.Waiting, IsOut = true, Tries = one.Tries + 1, SendAt = _app.Time.GetUtcNow().AddMinutes(1) });
                _log.LogWarning("{Account}: a sent message could not be filed yet", Account);
            }
        }
        catch (UnclearException exception)
        {
            _log.LogWarning(exception, "{Account}: unclear whether a message went out", Account);
            // It may be in "Sent" already.
            bool? isOut = null;
            try { isOut = await Source.FindSentAsync(sending, _stop.Token); }
            catch (Exception problem) when (problem is SourceException or OperationCanceledException) { }
            if (isOut == true) await DoneAsync(sending);
            else _app.Store.Change(letter.ClientId, one => one with { State = LetterState.Unclear });
        }
        // The mailbox opens, only sending does not: that is about this letter, not about the account.
        catch (SourceException exception) when (exception.Trouble is Trouble.Refused or Trouble.Missing || exception.Trouble is Trouble.SignedOut or Trouble.Certificate && Source is ImapSource && State == SourceState.Connected)
        {
            _app.Store.Change(letter.ClientId, one => one with { State = LetterState.Failed, Problem = exception.Message });
            _app.TellProblem(string.Format(T("„{0}“ wurde nicht gesendet: {1}", "“{0}” was not sent: {1}"), Titles.Of(letter), exception.Message));
        }
        catch (SourceException exception)
        {
            _app.Store.Change(letter.ClientId, one => one with { State = LetterState.Waiting, Problem = exception.Message, Tries = one.Tries + 1 });
            _app.TellLetters();
            throw;
        }
        // Stopped before the first byte, or at a server that knows it by its key: the next start goes on.
        _app.TellLetters();
    }

    private async Task DoneAsync(Letter letter)
    {
        // The server does both itself.
        if (Source is ImapSource)
        {
            if (letter.RemoteDraft is { Length: > 0 } draft) _app.Store.Add(new Operation { Account = Account, Kind = OperationKind.DropDraft, Target = draft });
            if (letter.Mode is AnswerMode.Reply or AnswerMode.ReplyAll && letter.OriginalRemote.Length > 0) _app.Store.Add(new Operation { Account = Account, Kind = OperationKind.Answered, Messages = [letter.OriginalRemote], Ids = [letter.Original] });
        }
        _app.Store.Remember(letter.Everybody.Select(MimeText.Parse).OfType<MimeKit.MailboxAddress>().Select(one => new Person(one.Name ?? "", one.Address)), isWrittenTo: true);
        _app.Store.DropLetter(letter.ClientId);
        _app.TellSent(letter);
        Kick();
        await Task.CompletedTask;
    }

    private async Task SaveDraftAsync(Letter letter)
    {
        try
        {
            var remote = await Source.SaveDraftAsync(letter, _stop.Token);
            // Written on meanwhile: the next look saves again.
            _app.Store.Change(letter.ClientId, one => one with { RemoteDraft = remote ?? one.RemoteDraft, IsDraftDirty = one.UpdatedAt != letter.UpdatedAt && one.IsDraftDirty });
            // Closed and kept at the source: there it is, for every device.
            if (remote is not null && !_app.IsOpen(letter.ClientId) && _app.Store.Letter(letter.ClientId) is { State: LetterState.Draft, IsDraftDirty: false }) _app.Store.DropLetter(letter.ClientId);
            Kick();
        }
        catch (SourceException exception) when (exception.Trouble is Trouble.Refused or Trouble.Missing)
        {
            // It stays here; the next change tries again.
            _log.LogWarning("{Account}: the draft was refused: {Reason}", Account, exception.Message);
            _app.Store.Change(letter.ClientId, one => one with { IsDraftDirty = false, RemoteDraft = exception.Trouble == Trouble.Missing ? null : one.RemoteDraft });
        }
        _app.TellLetters();
    }

    // ------------------------------------------------------------------------------------------------ texts

    private async Task TextsAsync()
    {
        while (await _texts.WaitAsync(stop => Task.Delay(Timeout.Infinite, stop), _stop.Token))
        {
            try
            {
                if (Source is ArchiveSource) continue;
                var since = _app.Time.GetUtcNow().AddDays(-_app.Settings.Read().KeptDays);
                while (_app.Store.Unkept(Account, since, 50).Where(message => !_unreadable.Contains(message.Id)).ToList() is { Count: > 0 } some)
                    foreach (var message in some)
                        try { await _app.RawAsync(message, Source, _stop.Token); }
                        catch (SourceException exception) when (exception.Trouble is Trouble.Missing or Trouble.Refused) { _unreadable.Add(message.Id); }
                _app.Store.ForgetTexts(Account, since.AddDays(-14));
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
            // The next round starts it again.
            catch (SourceException) { }
            catch (Exception exception) { _log.LogError(exception, "{Account}: fetching texts has failed", Account); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try { await _work.WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException) { }
        await Source.DisposeAsync();
    }

    /// <summary>Wakes who waits; set while nobody waits, the next wait ends at once.</summary>
    private sealed class Signal
    {
        private readonly Lock _gate = new();
        private CancellationTokenSource? _wait;
        private bool _isSet;

        public void Set()
        {
            lock (_gate)
            {
                _isSet = true;
                _wait?.Cancel();
            }
        }

        /// <returns>False when everything is to end.</returns>
        public async Task<bool> WaitAsync(Func<CancellationToken, Task> wait, CancellationToken stop)
        {
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(stop);
            lock (_gate)
            {
                if (_isSet) { _isSet = false; return !stop.IsCancellationRequested; }
                _wait = waiting;
            }
            try { await wait(waiting.Token); }
            catch (OperationCanceledException) when (waiting.IsCancellationRequested) { }
            finally { lock (_gate) (_wait, _isSet) = (null, false); }
            return !stop.IsCancellationRequested;
        }
    }
}

/// <summary>What a letter or a message without a subject is called.</summary>
public static class Titles
{
    public static string Of(string subject) => string.IsNullOrWhiteSpace(subject) ? T("(Ohne Betreff)", "(No subject)") : subject;
    public static string Of(Letter letter) => Of(letter.Subject);
}
