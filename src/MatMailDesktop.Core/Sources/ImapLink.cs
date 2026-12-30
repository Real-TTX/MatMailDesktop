using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Security;
using MatMailDesktop.Core.Models;

namespace MatMailDesktop.Core.Sources;

/// <summary>What a provider account needs to sign in: kept in the key store of the system, never anywhere else.</summary>
/// <param name="Certificates">The SHA-256 of certificates the person has looked at and accepted on this device, as "host sha256".</param>
public sealed record ImapSecret(string Imap, string? Smtp = null, List<string>? Certificates = null)
{
    public string SmtpPassword => string.IsNullOrEmpty(Smtp) ? Imap : Smtp;
}

/// <summary>Opens the lines to a provider, through MailKit, and says in words of a person what goes wrong.</summary>
public static class ImapLink
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    public static async Task<ImapClient> OpenAsync(Endpoint place, ImapSecret secret, CancellationToken cancellationToken)
    {
        var client = new ImapClient { Timeout = (int)Limit.TotalMilliseconds };
        await ConnectAsync(client, place, place.User, secret.Imap, secret, cancellationToken);
        return client;
    }

    public static async Task<SmtpClient> OpenSmtpAsync(MailAccount account, ImapSecret secret, CancellationToken cancellationToken)
    {
        var client = new SmtpClient { Timeout = (int)Limit.TotalMilliseconds };
        await ConnectAsync(client, account.Smtp!, account.Smtp!.User.Length > 0 ? account.Smtp.User : account.Imap!.User, account.Smtp.SameLogin ? secret.Imap : secret.SmtpPassword, secret, cancellationToken);
        return client;
    }

    private static async Task ConnectAsync(MailService client, Endpoint place, string user, string password, ImapSecret secret, CancellationToken cancellationToken)
    {
        if (!place.IsAllowed)
        {
            client.Dispose();
            throw new SourceException(Trouble.Refused, T("Ohne Verschlüsselung sendet MatMail kein Passwort.", "MatMail sends no password without encryption."));
        }
        RefusedCertificate? refused = null;
        client.ServerCertificateValidationCallback = (_, certificate, chain, errors) => errors == SslPolicyErrors.None || Accepts(place.Host, certificate, chain, errors, secret, out refused);
        try
        {
            await client.ConnectAsync(place.Host, place.Port, place.Security switch { Security.Tls => SecureSocketOptions.SslOnConnect, Security.StartTls => SecureSocketOptions.StartTls, _ => SecureSocketOptions.None }, cancellationToken);
            if (client is SmtpClient smtp && !smtp.Capabilities.Contains(SmtpCapability.Authentication)) return;
            client.AuthenticationMechanisms.Remove("XOAUTH2");
            client.AuthenticationMechanisms.Remove("OAUTHBEARER");
            await client.AuthenticateAsync(user, password, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            client.Dispose();
            throw refused is null ? Translate(exception) : new SourceException(Trouble.Certificate, T("Das Zertifikat des Servers ist nicht vertrauenswürdig.", "The certificate of the server is not trusted."), exception, refused);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static bool Accepts(string host, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors, ImapSecret secret, out RefusedCertificate? refused)
    {
        refused = null;
        if (certificate is null) return false;
        using var shown = new X509Certificate2(certificate);
        var sha = Convert.ToHexStringLower(SHA256.HashData(shown.RawData));
        if (secret.Certificates?.Contains($"{host.ToLowerInvariant()} {sha}") == true) return true;
        var problem = errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) ? T("Es gehört zu einem anderen Namen.", "It belongs to another name.")
            : shown.NotAfter < DateTime.Now ? T("Es ist abgelaufen.", "It has expired.")
            : chain?.ChainStatus.Any(one => one.Status is X509ChainStatusFlags.UntrustedRoot or X509ChainStatusFlags.PartialChain) == true ? T("Keine bekannte Stelle hat es ausgestellt.", "No known authority has issued it.")
            : T("Das System vertraut ihm nicht.", "The system does not trust it.");
        refused = new RefusedCertificate(host, sha, shown.Subject, shown.Issuer, shown.NotAfter, problem);
        return false;
    }

    public static string Accepted(RefusedCertificate certificate) => $"{certificate.Host.ToLowerInvariant()} {certificate.Sha256}";

    internal static SourceException Translate(Exception exception) => exception switch
    {
        SourceException known => known,
        AuthenticationException auth when auth.Message.Contains("app", StringComparison.OrdinalIgnoreCase) && auth.Message.Contains("password", StringComparison.OrdinalIgnoreCase) || exception.Message.Contains("application-specific", StringComparison.OrdinalIgnoreCase) =>
            new SourceException(Trouble.SignedOut, T("Der Anbieter verlangt ein App-Passwort.", "The provider requires an app password."), exception),
        AuthenticationException => new SourceException(Trouble.SignedOut, T("Benutzername oder Passwort stimmen nicht.", "The user name or password is wrong."), exception),
        SslHandshakeException => new SourceException(Trouble.Away, T("Die Verschlüsselung passt nicht zum Port.", "The encryption does not fit the port."), exception),
        NotSupportedException => new SourceException(Trouble.Refused, T("Der Server bietet diese Verschlüsselung nicht an.", "The server does not offer this encryption."), exception),
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData } => new SourceException(Trouble.Away, T("Den Server gibt es nicht.", "The server does not exist."), exception),
        FolderNotFoundException or MessageNotFoundException => new SourceException(Trouble.Missing, T("Das gibt es nicht mehr.", "This does not exist any more."), exception),
        SmtpCommandException smtp when (int)smtp.StatusCode is >= 400 and < 500 => new SourceException(Trouble.Away, smtp.Message, exception),
        SmtpCommandException { ErrorCode: SmtpErrorCode.RecipientNotAccepted } smtp => new SourceException(Trouble.Refused, string.Format(T("Der Server nimmt „{0}“ nicht an: {1}", "The server does not accept “{0}”: {1}"), smtp.Mailbox?.Address, smtp.Message), exception),
        SmtpCommandException { ErrorCode: SmtpErrorCode.SenderNotAccepted } smtp => new SourceException(Trouble.Refused, string.Format(T("Der Server nimmt nichts von dieser Adresse an: {0}", "The server accepts nothing from this address: {0}"), smtp.Message), exception),
        CommandException command => new SourceException(Trouble.Refused, command.Message, exception),
        _ => new SourceException(Trouble.Away, T("Der Mailserver ist nicht erreichbar.", "The mail server cannot be reached."), exception)
    };
}
