using System.Diagnostics.CodeAnalysis;
using MatMailDesktop.Core.Cloud;
using MatMailDesktop.Core.Infrastructure;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Sources;
using MatMailDesktop.Core.Store;
using MatMailDesktop.Core.Writing;

namespace MatMailDesktop.Core.Business;

/// <summary>How a source is, for the window.</summary>
/// <param name="NeedsSignIn">The person has to do something: sign in, or confirm another server.</param>
public sealed record SourceStatus(string Account, SourceState State, string Problem, RefusedCertificate? Certificate, DateTimeOffset? LastRound)
{
    public bool NeedsSignIn => State == SourceState.SignedOut;
}

/// <summary>Everything one running MatMail shares: its files, its accounts and what keeps them going. The events come from any thread.</summary>
public sealed partial class MatMailApp : IDisposable
{
    private readonly ILoggerFactory _logs;
    private readonly HttpClient _http;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, SourceRunner> _runners = [];
    private readonly HashSet<string> _open = [];
    private readonly bool _isIdle;
    private bool _isEnding;

    /// <param name="isIdle">For tests: nothing runs by itself.</param>
    public MatMailApp(AppPaths paths, string version, HttpMessageHandler? handler = null, TimeProvider? time = null, bool isIdle = false)
    {
        (Paths, Version, Time, _isIdle) = (paths, version, time ?? TimeProvider.System, isIdle);
        _logs = LoggerFactory.Create(logging => logging.AddProvider(new FileLog(paths.LogFolder)));
        // Whoever asks sets the limits: the line for the news stays open.
        _http = new HttpClient(handler ?? new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), ConnectTimeout = TimeSpan.FromSeconds(15), UseCookies = false, AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
        Settings = new JsonFile<AppSettings>(paths.SettingsFile);
        Secrets = new Secrets(paths);
        Store = new MailStore(paths, Time);
        Writer = new Writer(Store);
        Cloud = new CloudSync(this, _http);
        try { if (Directory.Exists(paths.OpenedFolder)) Directory.Delete(paths.OpenedFolder, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { } // still open in another program
    }

    internal string DeviceName { get; init; } = ComputerName;

    public static string ComputerName { get; } = Environment.MachineName.Split('.')[0];

    public AppPaths Paths { get; }
    public string Version { get; }
    public TimeProvider Time { get; }
    public JsonFile<AppSettings> Settings { get; }
    public Secrets Secrets { get; }
    public MailStore Store { get; }
    public Writer Writer { get; }
    public CloudSync Cloud { get; }
    public ILogger<T> LogFor<T>() => _logs.CreateLogger<T>();

    /// <summary>Folders or messages are different.</summary>
    public event Action? MailChanged;
    /// <summary>The accounts, or how one of them is.</summary>
    public event Action? StateChanged;
    /// <summary>What is being written or waits to go out.</summary>
    public event Action? LettersChanged;
    public event Action<IReadOnlyList<Message>>? FreshMail;
    public event Action<Letter>? Sent;
    /// <summary>A source has refused something: a sentence for the person.</summary>
    public event Action<string>? Refused;

    internal void TellMail() => MailChanged?.Invoke();
    internal void TellState() => StateChanged?.Invoke();
    internal void TellLetters() => LettersChanged?.Invoke();
    internal void TellFresh(IReadOnlyList<Message> messages) => FreshMail?.Invoke(messages);
    internal void TellSent(Letter letter) => Sent?.Invoke(letter);
    internal void TellProblem(string words) => Refused?.Invoke(words);

    // ------------------------------------------------------------------------------------------------ accounts

    /// <summary>Every account that can be shown, in the order of the person; archives last.</summary>
    public IReadOnlyList<MailAccount> Accounts =>
    [
        .. Store.Records<MailAccount>().Where(account => account.IsImap || account.IsServer).OrderBy(account => account.Order).ThenBy(account => account.Title, StringComparer.CurrentCultureIgnoreCase),
        .. Settings.Read().Archives.Select(place => new MailAccount { Id = place.Id, Kind = AccountKinds.Archive, Name = place.Name, Place = place.Folder })
    ];

    public MailAccount? Account(string id) => Accounts.FirstOrDefault(account => account.Id == id);

    internal static string SecretOf(MailAccount account) => account.IsServer ? "server-" + RecordJson.Sha256($"{account.Server!.Url}|{account.Server.UserId}")[..32] : "imap-" + account.Id;
    private static string TrustOf(string account) => "trusted:" + account;

    /// <summary>Starts everything; also after the accounts have changed (the cloud, another device): what is new begins, what is gone ends.</summary>
    public void Start()
    {
        if (_isIdle || _isEnding) return;
        var accounts = Accounts;
        List<SourceRunner> ended = [];
        lock (_gate)
        {
            foreach (var (id, runner) in _runners.ToList())
                if (accounts.FirstOrDefault(account => account.Id == id) is not { } now || !IsSame(now, runner.Source.Account))
                {
                    _runners.Remove(id);
                    ended.Add(runner);
                }
            foreach (var account in accounts)
                if (!_runners.ContainsKey(account.Id) && MakeSource(account) is { } source) _runners[account.Id] = new SourceRunner(this, source);
        }
        foreach (var runner in ended) _ = runner.DisposeAsync().AsTask();
        Cloud.Start();
        TellState();
    }

    private static bool IsSame(MailAccount a, MailAccount b) => a.Target == b.Target && a.Place == b.Place && a.Name == b.Name && a.Address == b.Address && a.SenderName == b.SenderName && a.ServerSavesSent == b.ServerSavesSent && a.Folders == b.Folders;

    /// <summary>null while the person has to sign in here first. What the cloud says of a server is no reason to send a password there.</summary>
    private MailSource? MakeSource(MailAccount account)
    {
        if (account.IsArchive) return new ArchiveSource(Store, account);
        if (Store.Meta(TrustOf(account.Id)) != account.Target || Secrets.Read(SecretOf(account)) is not { } secret) return null;
        if (account.IsServer) return new ServerSource(Store, account, new ServerClient(_http, account.Server!.Url, secret, account.Server.CompanyId));
        return RecordJson.Read<ImapSecret>(secret) is { } passwords ? new ImapSource(Store, account, passwords) : null;
    }

    private bool TryRunner(string account, [NotNullWhen(true)] out SourceRunner? runner)
    {
        lock (_gate) return _runners.TryGetValue(account, out runner);
    }

    public SourceStatus Status(MailAccount account) => TryRunner(account.Id, out var runner) ? new SourceStatus(account.Id, runner.State, runner.Problem, runner.Certificate, runner.LastRound)
        : !account.IsArchive && Secrets.IsLocked(SecretOf(account)) ? new SourceStatus(account.Id, SourceState.Locked, T("Der Schlüsselbund ist gesperrt. Starte MatMail neu und gib sein Kennwort ein.", "The keyring is locked. Restart MatMail and enter its password."), null, null)
        : new SourceStatus(account.Id, _isIdle ? SourceState.Away : SourceState.SignedOut, Store.Meta(TrustOf(account.Id)) is { } known && known != account.Target
            ? T("Der Server wurde auf einem anderen Gerät geändert. Bestätige ihn hier.", "The server was changed on another device. Confirm it here.") : T("Melde dich auf diesem Computer an.", "Sign in on this computer."), null, null);

    /// <summary>Linux: goes on when the keyring is open. The desktop asks for its password, once.</summary>
    public async Task OpenKeyringAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux() || !Accounts.Any(account => !account.IsArchive && Secrets.IsLocked(SecretOf(account)))) return;
        await LinuxApp.WaitForKeyringAsync(cancellationToken, TellState);
        cancellationToken.ThrowIfCancellationRequested();
        Start();
    }

    /// <summary>Signs in at a MatMail server: <paramref name="show"/> gets the address to open and the code to compare, then the person decides in the browser.</summary>
    /// <returns>One account for each of their companies.</returns>
    public async Task<IReadOnlyList<MailAccount>> ConnectServerAsync(string address, Action<DeviceStart> show, CancellationToken cancellationToken)
    {
        var url = ServerClient.Normalize(address);
        var client = new ServerClient(_http, url, null);
        var start = await client.StartAsync(DeviceName, cancellationToken);
        show(start);
        DeviceKey? key;
        while ((key = await client.PollAsync(start.DeviceCode, cancellationToken)) is null) await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(start.Interval, 1, 30)), Time, cancellationToken);
        var signedIn = new ServerClient(_http, url, key.Token);
        var me = await signedIn.MeAsync(cancellationToken);
        if (me.Blocked is not null || !me.CanUseMail && me.Companies.Count < 2)
        {
            // Nothing of it is of use here: the server need not know this computer.
            try { await signedIn.LogoutAsync(cancellationToken); }
            catch (SourceException) { }
            throw new SourceException(Trouble.Refused, me.Blocked == "password" ? T("Setze zuerst im Browser ein neues Passwort.", "Set a new password in the browser first.")
                : me.Blocked is not null ? T("Schalte zuerst im Browser den zweiten Faktor ein.", "Turn on the second factor in the browser first.") : T("Dieses Konto hat kein Postfach.", "This account has no mailbox."));
        }
        var made = new List<MailAccount>();
        var known = Store.Records<MailAccount>().ToDictionary(account => account.Id);
        var order = known.Count == 0 ? 0 : known.Values.Max(account => account.Order) + 1;
        foreach (var company in me.Companies.OrderByDescending(company => company.IsHome))
        {
            var id = MailAccount.IdOfServer(url, me.User.Id, company.Id);
            var place = new ServerPlace { Url = url, CompanyId = company.Id, CompanyName = company.Name, UserId = me.User.Id };
            var account = known.TryGetValue(id, out var before)
                ? before with { Server = place, Address = company.Address ?? before.Address, SenderName = me.User.DisplayName }
                : new MailAccount { Id = id, Kind = AccountKinds.Server, Name = company.Name, Order = order++, Address = company.Address ?? me.User.Email ?? "", SenderName = me.User.DisplayName, Server = place };
            await Task.Run(() => Secrets.Save(SecretOf(account), key.Token), CancellationToken.None);
            Store.SetMeta(TrustOf(id), account.Target);
            if (account != before) Store.Save(account);
            made.Add(account);
            await RestartAsync(id);
        }
        Start();
        Cloud.Kick();
        return made;
    }

    /// <summary>Tries an account at its provider: both lines, without changing anything.</summary>
    public static async Task TestAsync(MailAccount account, ImapSecret secret, CancellationToken cancellationToken)
    {
        using (var imap = await ImapLink.OpenAsync(account.Imap!, secret, cancellationToken)) await imap.DisconnectAsync(true, cancellationToken);
        using (var smtp = await ImapLink.OpenSmtpAsync(account, secret, cancellationToken)) await smtp.DisconnectAsync(true, cancellationToken);
    }

    /// <summary>Adds or changes a provider account, after it was tried. The person has typed the password here: that is their word for this server.</summary>
    public async Task SaveImapAsync(MailAccount account, ImapSecret secret, CancellationToken cancellationToken)
    {
        await TestAsync(account, secret, cancellationToken);
        await Task.Run(() => Secrets.Save(SecretOf(account), RecordJson.Write(secret)), CancellationToken.None);
        Store.SetMeta(TrustOf(account.Id), account.Target);
        Store.Save(account);
        await RestartAsync(account.Id);
        Start();
        Cloud.Kick();
    }

    public ImapSecret? SecretFor(MailAccount account) => account.IsImap && Secrets.Read(SecretOf(account)) is { } text ? RecordJson.Read<ImapSecret>(text) : null;

    /// <summary>What does not touch the sign-in: name, order, colour, signatures, folders.</summary>
    public void Save(MailAccount account)
    {
        if (account.IsArchive) Settings.Update(settings => settings with { Archives = [.. settings.Archives.Select(place => place.Id == account.Id ? place with { Name = account.Name } : place)] });
        else Store.Save(account);
        Start();
        Cloud.Kick();
    }

    private async Task RestartAsync(string account)
    {
        SourceRunner? runner;
        lock (_gate) _runners.Remove(account, out runner);
        if (runner is not null) await runner.DisposeAsync();
    }

    /// <summary>Takes an account off this computer (and, through MatCloud, off the others). Its mail stays where it is; an archive stays on the disk.</summary>
    public async Task RemoveAsync(MailAccount account, CancellationToken cancellationToken)
    {
        await RestartAsync(account.Id);
        if (account.IsArchive) Settings.Update(settings => settings with { Archives = [.. settings.Archives.Where(place => place.Id != account.Id)] });
        else
        {
            var secret = SecretOf(account);
            // One key opens all companies of a person at their server.
            if (!Accounts.Any(other => other.Id != account.Id && !other.IsArchive && SecretOf(other) == secret))
            {
                if (account.IsServer && Store.Meta(TrustOf(account.Id)) == account.Target && Secrets.Read(secret) is { } token)
                    try { await new ServerClient(_http, account.Server!.Url, token).LogoutAsync(cancellationToken); }
                    catch (SourceException exception) { LogFor<MatMailApp>().LogWarning("The server was not told about the disconnecting: {Reason}", exception.Message); }
                await Task.Run(() => Secrets.Delete(secret), CancellationToken.None);
            }
            Store.Delete<MailAccount>(account.Id);
        }
        foreach (var letter in Store.Letters(account.Id)) Store.DropLetter(letter.ClientId);
        Store.DropAccount(account.Id);
        foreach (var key in new[] { "trusted:", "complete:", "senders:", "signatures:" }) Store.SetMeta(key + account.Id, null);
        Cloud.Kick();
        Start();
        TellMail();
        TellLetters();
    }

    /// <summary>The program is being removed: this computer signs out everywhere. Nothing is taken off the other devices.</summary>
    public async Task SignOutAsync(CancellationToken cancellationToken)
    {
        await Cloud.DisconnectAsync(cancellationToken);
        foreach (var some in Accounts.Where(account => !account.IsArchive).GroupBy(SecretOf))
        {
            var account = some.First();
            if (account.IsServer && Store.Meta(TrustOf(account.Id)) == account.Target && Secrets.Read(some.Key) is { } token)
                try { await new ServerClient(_http, account.Server!.Url, token).LogoutAsync(cancellationToken); }
                catch (SourceException exception) { LogFor<MatMailApp>().LogWarning("The server was not told about the disconnecting: {Reason}", exception.Message); }
            Secrets.Delete(some.Key);
        }
    }

    /// <summary>Opens a folder as an archive, or makes it one.</summary>
    public MailAccount AddArchive(string folder, string name)
    {
        var (id, known) = ArchiveSource.Open(folder, name);
        if (Settings.Read().Archives.All(place => place.Id != id)) Settings.Update(settings => settings with { Archives = [.. settings.Archives, new ArchivePlace(id, known, Path.GetFullPath(folder))] });
        else Settings.Update(settings => settings with { Archives = [.. settings.Archives.Select(place => place.Id == id ? place with { Folder = Path.GetFullPath(folder) } : place)] });
        Start();
        return Account(id)!;
    }

    // ------------------------------------------------------------------------------------------------ senders and signatures

    public IReadOnlyList<Sender> Senders => [.. Accounts.Where(account => !account.IsArchive).SelectMany(SendersOf)];

    private IReadOnlyList<Sender> SendersOf(MailAccount account) => account.IsImap ? [new Sender(account.Id, account.Address, account.SenderName, account.Title, IsPrimary: true)]
        : RecordJson.Read<List<Sender>>(Store.Meta("senders:" + account.Id) ?? "") ?? [];

    public Sender? DefaultSender => Senders.FirstOrDefault(sender => sender.Address == Settings.Read().DefaultSender) ?? Senders.FirstOrDefault(sender => sender.IsPrimary) ?? Senders.FirstOrDefault();

    /// <summary>Who answers a message: the address it was sent to, else the main one of its account.</summary>
    public Sender? SenderFor(Message message, byte[] raw)
    {
        var own = Senders.Where(sender => sender.Account == message.Account).ToList();
        var original = MimeText.Load(raw);
        var addressed = original.To.Mailboxes.Concat(original.Cc.Mailboxes).Select(one => one.Address).Concat(original.From.Mailboxes.Select(one => one.Address)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var all = Senders;
        return own.FirstOrDefault(sender => addressed.Contains(sender.Address)) ?? all.FirstOrDefault(sender => addressed.Contains(sender.Address)) ?? own.FirstOrDefault(sender => sender.IsPrimary) ?? own.FirstOrDefault() ?? DefaultSender;
    }

    /// <summary>The signatures one can choose for a sender: those of the server, or the own ones.</summary>
    public IReadOnlyList<(string Id, string Name, string Html)> SignaturesFor(string account) => Account(account) is { IsServer: true }
        ? [.. (RecordJson.Read<List<ServerSignature>>(Store.Meta("signatures:" + account) ?? "") ?? []).Select(one => (one.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), one.Name, one.Html))]
        : [.. Store.Records<Signature>().OrderBy(one => one.Name, StringComparer.CurrentCultureIgnoreCase).Select(one => (one.Id, one.Name, one.Html))];

    /// <summary>The one that comes by itself.</summary>
    public string SignatureOf(string account, bool isAnswer)
    {
        if (Account(account) is not { } from) return "";
        if (from.IsServer) return (RecordJson.Read<List<ServerSignature>>(Store.Meta("signatures:" + account) ?? "") ?? []).FirstOrDefault(one => one.IsDefault)?.Html ?? "";
        var id = isAnswer ? from.ReplySignatureId : from.NewSignatureId;
        return Store.Records<Signature>().FirstOrDefault(one => one.Id == id)?.Html ?? "";
    }

    // ------------------------------------------------------------------------------------------------ reading

    /// <summary>A message as it came: from here, or from its source.</summary>
    public Task<byte[]> RawAsync(Message message, CancellationToken cancellationToken) => RawAsync(message, TryRunner(message.Account, out var runner) ? runner.Source : null, cancellationToken);

    internal async Task<byte[]> RawAsync(Message message, MailSource? source, CancellationToken cancellationToken)
    {
        if (await Task.Run(() => Store.Kept(message.Id), cancellationToken) is { } kept) return kept;
        if (source is null) throw new SourceException(Trouble.Away, T("Diese Nachricht liegt nicht auf diesem Computer.", "This message is not on this computer."));
        // Its name may have changed since the list was drawn.
        var raw = await source.FetchAsync(Store.Message(message.Id) ?? message, cancellationToken);
        if (source is not ArchiveSource)
            await Task.Run(() =>
            {
                var parsed = MimeText.Load(raw);
                var text = MimeText.PlainText(parsed);
                Store.Keep(message.Id, raw, text, MimeText.Preview(text), [.. Reading.MailRenderer.Attachments(parsed).Select(file => file.Name)]);
            }, cancellationToken);
        return raw;
    }

    /// <summary>Looks at every source now.</summary>
    public void Refresh()
    {
        lock (_gate)
            foreach (var runner in _runners.Values) runner.Kick();
        Cloud.Kick();
    }

    // ------------------------------------------------------------------------------------------------ the end

    /// <summary>Ends everything. Letters in their last seconds of being taken back go out first.</summary>
    public async Task StopAsync()
    {
        _isEnding = true;
        var soon = Time.GetUtcNow().AddSeconds(Settings.Read().UndoSeconds + 1);
        var last = Store.Letters().Where(letter => letter is { State: LetterState.Waiting, SendAt: { } at } && at <= soon && TryRunner(letter.Account, out var runner) && runner.State == SourceState.Connected).Select(letter => letter.ClientId).ToList();
        foreach (var id in last) Store.Change(id, letter => letter with { SendAt = null }, LetterState.Waiting);
        List<SourceRunner> runners;
        lock (_gate) runners = [.. _runners.Values];
        if (last.Count > 0)
        {
            foreach (var runner in runners) runner.KickLetters();
            for (var i = 0; i < 100 && last.Any(id => Store.Letter(id) is { State: LetterState.Waiting or LetterState.Sending, Tries: 0 }); i++) await Task.Delay(100);
        }
        await Cloud.StopAsync();
        await Task.WhenAll(runners.Select(runner => runner.DisposeAsync().AsTask()));
        lock (_gate) _runners.Clear();
    }

    public void Dispose()
    {
        _isEnding = true;
        Store.Dispose();
        _http.Dispose();
        _logs.Dispose();
    }
}
