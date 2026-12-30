using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MatMailDesktop.Core.Models;

/// <summary>How the records of docs/FORMAT.md are written: camelCase, moments in UTC, nothing indented, unknown properties kept.</summary>
public static class RecordJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T? Read<T>(string text) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(text, Options); }
        catch (JsonException) { return null; }
    }

    public static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    public static string NewId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
}

/// <summary>What every record of MatCloud has.</summary>
public abstract record CloudRecord
{
    public const int KnownVersion = 1;
    public int FormatVersion { get; init; } = KnownVersion;
    public string Id { get; init; } = RecordJson.NewId();
    public DateTime UpdatedAt { get; init; }
    /// <summary>What a newer client has written and this one does not know.</summary>
    [JsonExtensionData] public Dictionary<string, JsonElement>? More { get; init; }
    /// <summary>Written by a newer format: shown as far as possible, never written.</summary>
    [JsonIgnore] public bool IsNewer => FormatVersion > KnownVersion;
}

public static class AccountKinds
{
    public const string Imap = "imap", Server = "server";
    /// <summary>"On this device": no record, it belongs to its computer.</summary>
    public const string Archive = "archive";
}

public static class Security
{
    public const string Tls = "tls", StartTls = "startTls", None = "none";
}

public sealed record Endpoint
{
    public string Host { get; init; } = "";
    public int Port { get; init; }
    public string Security { get; init; } = Models.Security.Tls;
    public string User { get; init; } = "";
    /// <summary>SMTP only: takes the password of IMAP.</summary>
    public bool SameLogin { get; init; } = true;
    [JsonExtensionData] public Dictionary<string, JsonElement>? More { get; init; }

    /// <summary>Without encryption only on this computer itself.</summary>
    [JsonIgnore] public bool IsAllowed => Security is Models.Security.Tls or Models.Security.StartTls || (Security == Models.Security.None && Host is "localhost" or "127.0.0.1" or "::1");
}

public sealed record FolderChoice
{
    public string? Sent { get; init; }
    public string? Drafts { get; init; }
    public string? Trash { get; init; }
    public string? Junk { get; init; }
    public string? Archive { get; init; }
}

public sealed record ServerPlace
{
    public string Url { get; init; } = "";
    public long CompanyId { get; init; }
    public string CompanyName { get; init; } = "";
    public long UserId { get; init; }
}

/// <summary>Where mail comes from: a mailbox straight at the provider, one company of a MatMail server, or an archive on this device.</summary>
public sealed record MailAccount : CloudRecord
{
    public string Kind { get; init; } = AccountKinds.Imap;
    public string Name { get; init; } = "";
    public int Order { get; init; }
    public string? Color { get; init; }
    public string Address { get; init; } = "";
    public string SenderName { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Endpoint? Imap { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Endpoint? Smtp { get; init; }
    public string SignIn { get; init; } = "password";
    public string? Provider { get; init; }
    public bool ServerSavesSent { get; init; }
    public FolderChoice? Folders { get; init; }
    public string? NewSignatureId { get; init; }
    public string? ReplySignatureId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ServerPlace? Server { get; init; }

    /// <summary>The folder of an archive.</summary>
    [JsonIgnore] public string? Place { get; init; }
    [JsonIgnore] public string Title => Name.Length > 0 ? Name : Address.Length > 0 ? Address : Server?.CompanyName ?? "";
    [JsonIgnore] public bool IsServer => Kind == AccountKinds.Server && Server is not null;
    [JsonIgnore] public bool IsImap => Kind == AccountKinds.Imap && Imap is not null;
    [JsonIgnore] public bool IsArchive => Kind == AccountKinds.Archive;

    public static string IdOfImap(string host, string user) => RecordJson.Sha256($"imap|{host.Trim().ToLowerInvariant()}|{user.Trim().ToLowerInvariant()}")[..32];
    public static string IdOfServer(string url, long user, long company) => RecordJson.Sha256($"server|{url}|{user}|{company}")[..32];

    /// <summary>
    /// Where the password or the key of this account is sent to. The person confirms it on this device by signing in; when the cloud brings another one, nothing is sent until they do so again:
    /// otherwise a change in the cloud could lead a password to another host.
    /// </summary>
    [JsonIgnore] public string Target => IsServer ? Server!.Url
        : IsImap ? $"{Imap!.Host}:{Imap.Port}:{Imap.Security}:{Imap.User}|{Smtp?.Host}:{Smtp?.Port}:{Smtp?.Security}:{Smtp?.User}:{Smtp?.SameLogin}|{SignIn}|{Provider}" : "";
}

public sealed record Signature : CloudRecord
{
    public string Name { get; init; } = "";
    public string Html { get; init; } = "";
    public string Text { get; init; } = "";
}

public sealed record Person(string Name, string Address);

public sealed record Template : CloudRecord
{
    public string Name { get; init; } = "";
    public string Subject { get; init; } = "";
    public string Html { get; init; } = "";
    public string Text { get; init; } = "";
    public List<Person> To { get; init; } = [];
    public List<Person> Cc { get; init; } = [];
}

public sealed record SavedView : CloudRecord
{
    public string Name { get; init; } = "";
    public int Order { get; init; }
    public string Icon { get; init; } = "search";
    public string Query { get; init; } = "";
    public List<string> Accounts { get; init; } = [];
}
