using System.Net.Sockets;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Store;

namespace MatMailDesktop.Core.Sources;

public enum Trouble
{
    /// <summary>No answer: later again, with the same.</summary>
    Away,
    /// <summary>The key or the password is worth nothing (any more).</summary>
    SignedOut,
    /// <summary>The source has said no, and why.</summary>
    Refused,
    /// <summary>It is not there any more.</summary>
    Missing,
    /// <summary>The certificate of the server is one the system does not trust.</summary>
    Certificate,
    /// <summary>Linux: the keyring with the password is closed.</summary>
    Locked
}

/// <param name="certificate">The SHA-256 of a refused certificate and what is wrong with it.</param>
public sealed class SourceException(Trouble trouble, string message, Exception? inner = null, RefusedCertificate? certificate = null) : Exception(message, inner)
{
    public Trouble Trouble { get; } = trouble;
    public RefusedCertificate? Certificate { get; } = certificate;

    public static bool IsNetwork(Exception exception) => exception is HttpRequestException or SocketException or IOException or TimeoutException or TaskCanceledException;
}

public sealed record RefusedCertificate(string Host, string Sha256, string Subject, string Issuer, DateTime Until, string Problem);

public enum SendResult
{
    Sent,
    /// <summary>It is out, but the copy in "Sent" is missing; that is tried again.</summary>
    NotFiled
}

/// <summary>After the last byte the line broke: nobody knows whether it went out (docs/FORMAT.md, "The outbox").</summary>
public sealed class UnclearException(Exception inner) : Exception("It is unclear whether the message went out.", inner);

/// <summary>One place mail comes from. It writes what it finds into the store and tells the place what the person has done; nothing here shows anything.</summary>
public abstract class MailSource(MailStore store, MailAccount account) : IAsyncDisposable
{
    public MailAccount Account { get; } = account;
    protected MailStore Store { get; } = store;

    private bool _knowsNames;
    protected string NamesKey => "names:" + Account.Id;
    /// <summary>Old messages have the names of their attachments (the store has them since its version 2): what is missing is brought once.</summary>
    protected bool KnowsNames => _knowsNames = _knowsNames || Store.Meta(NamesKey) is not null;

    /// <summary>Brings the store up to date.</summary>
    /// <param name="between">Called between two pieces: what the person did meanwhile goes first, and the window shows what is there already.</param>
    public abstract Task PullAsync(Func<Task> between, CancellationToken cancellationToken);

    /// <summary>Returns when something may be new, at the latest after some minutes.</summary>
    public abstract Task WaitAsync(CancellationToken cancellationToken);

    /// <summary>The bytes of a message as it came.</summary>
    public abstract Task<byte[]> FetchAsync(Message message, CancellationToken cancellationToken);

    /// <summary>Tells the place what the person has done. A second time does no harm: the answer to the first may have been lost.</summary>
    public abstract Task ApplyAsync(Operation operation, CancellationToken cancellationToken);

    public virtual Task<SendResult> SendAsync(Letter letter, CancellationToken cancellationToken) => throw new NotSupportedException();

    /// <summary>The program ended while a letter was going out.</summary>
    /// <returns>True: it went out. False: it did not, it may be sent. null: nobody knows.</returns>
    public virtual Task<bool?> FindSentAsync(Letter letter, CancellationToken cancellationToken) => Task.FromResult<bool?>(false);

    /// <summary>Keeps a letter as a draft where every device of the person sees it.</summary>
    /// <returns>What the source calls the draft.</returns>
    public virtual Task<string?> SaveDraftAsync(Letter letter, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    /// <summary>The addresses one can send from. Known without a connection as well.</summary>
    public virtual IReadOnlyList<Sender> Senders => [];

    public virtual bool CanSend => true;

    public virtual ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }
}
