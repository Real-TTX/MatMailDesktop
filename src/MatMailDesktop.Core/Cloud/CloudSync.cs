using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using MatMailDesktop.Core.Business;
using MatMailDesktop.Core.Models;
using MatMailDesktop.Core.Sources;
using MatMailDesktop.Core.Store;

namespace MatMailDesktop.Core.Cloud;

// The part of MatCloud's contract used here (MatCloud: docs/CONTRACT.md, "The general sync").

internal sealed record SyncItem(string Collection, string Key, string? Data, string? ContentHash, DateTimeOffset UpdatedAt, bool IsDeleted = false, long Revision = 0);
internal sealed record ChangeSet(List<SyncItem> Items, long Latest, bool HasMore);
internal sealed record PushResult(string Collection, string Key, long Revision, bool Applied, SyncItem? Current);
internal sealed record PushAnswer(List<PushResult> Results, long Latest);
internal sealed record WaitAnswer(long Latest);
internal sealed record LinkStart(string Code, string VerificationUrl, string PollToken, int ExpiresInSeconds, int IntervalSeconds);
internal sealed record LinkLogin(string Token, CloudAccount Account);
internal sealed record CloudAccount(string UserName, string DisplayName);
internal sealed record LinkAnswer(string State, LinkLogin? Login);
internal sealed record CloudRefusal(string? Message);
internal sealed record Handoff(string ServerUrl, string PollToken, DateTimeOffset ExpiresAt);

public enum CloudState { Off, Connecting, Connected, Away, SignedOut }

/// <summary>
/// Accounts (without passwords), signatures, templates and saved searches on every device, through the general sync of MatCloud (docs/FORMAT.md, section 2). It always reads before it sends: MatCloud compares
/// only the time of whole records. No mail and no password goes there.
/// </summary>
public sealed class CloudSync(MatMailApp app, HttpClient http)
{
    public const string App = "matmail", DefaultAddress = "https://matcloud.info";
    private const string Secret = "cloud", Revision = "cloud:revision", Owner = "cloud:owner";
    private const int Batch = 200;
    private static readonly string[] Collections = ["accounts", "signatures", "templates", "views"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private readonly Lock _gate = new();
    private CancellationTokenSource? _stop, _wait;
    private bool _isKicked;
    private Task _work = Task.CompletedTask;

    public CloudState State { get; private set; } = CloudState.Off;
    public string Problem { get; private set; } = "";
    public DateTimeOffset? LastRound { get; private set; }
    public bool IsConnected => app.Settings.Read().Cloud.Length > 0;

    private void Show(CloudState state, string problem = "")
    {
        if (State == state && Problem == problem) return;
        (State, Problem) = (state, problem);
        app.TellState();
    }

    // ------------------------------------------------------------------------------------------------ signing in

    /// <summary>Signs in in the browser: <paramref name="show"/> gets the address to open and the code to compare.</summary>
    public async Task ConnectAsync(string address, Action<DeviceStart> show, CancellationToken cancellationToken)
    {
        var url = ServerClient.Normalize(address);
        var platform = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
        var start = await SendAsync<LinkStart>(url, null, HttpMethod.Post, "devices/link", new { deviceName = MatMailApp.ComputerName, platform, appVersion = app.Version, app = App }, cancellationToken);
        show(new DeviceStart(start.PollToken, start.Code, start.VerificationUrl, start.IntervalSeconds, start.ExpiresInSeconds));
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(start.IntervalSeconds, 1, 30)), app.Time, cancellationToken);
            var answer = await SendAsync<LinkAnswer>(url, null, HttpMethod.Post, "devices/link/poll", new { pollToken = start.PollToken }, cancellationToken);
            if (answer is { State: "Approved", Login: { } login })
            {
                await SignedInAsync(url, login);
                return;
            }
            if (answer.State == "Denied") throw new SourceException(Trouble.Refused, T("Die Anmeldung wurde im Browser abgelehnt.", "The sign-in was refused in the browser."));
            if (answer.State == "Expired") throw new SourceException(Trouble.Refused, T("Die Zeit ist abgelaufen. Melde dich noch einmal an.", "The time is up. Sign in once more."));
        }
    }

    private async Task SignedInAsync(string url, LinkLogin login)
    {
        await StopAsync();
        await Task.Run(() => app.Secrets.Save(Secret, login.Token));
        // Everything is read from the beginning before anything is sent; what exists only here goes up then.
        app.Store.SetMeta(Revision, null);
        app.Store.SetMeta(Owner, url + "|" + login.Account.UserName);
        app.Store.MarkAllDirty();
        app.Settings.Update(settings => settings with { Cloud = url, CloudAccount = login.Account.DisplayName.Length > 0 ? login.Account.DisplayName : login.Account.UserName });
        Start();
    }

    /// <summary>The sign-in MatLauncher leaves for a program it installs.</summary>
    private async Task TakeHandoffAsync(CancellationToken cancellationToken)
    {
        var file = Path.Combine(HandoffFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "Thix", "MatCloud", "handoff"), App + ".json");
        if (app.Paths.IsSeparate && HandoffFolder is null || !File.Exists(file)) return;
        try
        {
            if (JsonSerializer.Deserialize<Handoff>(await File.ReadAllTextAsync(file, cancellationToken), Json) is { } left && left.ExpiresAt > DateTimeOffset.UtcNow)
            {
                var url = ServerClient.Normalize(left.ServerUrl);
                if (await SendAsync<LinkAnswer>(url, null, HttpMethod.Post, "devices/link/poll", new { pollToken = left.PollToken }, cancellationToken) is { State: "Approved", Login: { } login })
                {
                    File.Delete(file);
                    _ = SignedInAsync(url, login);
                    return;
                }
            }
            File.Delete(file);
        }
        // Not reachable: the next start tries again.
        catch (Exception exception) when (exception is SourceException or IOException or UnauthorizedAccessException) { }
        catch (Exception exception) when (exception is JsonException or ArgumentException) { File.Delete(file); }
    }

    internal string? HandoffFolder { get; set; }

    /// <summary>The records stay on this computer.</summary>
    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        await StopAsync();
        var url = app.Settings.Read().Cloud;
        if (url.Length > 0 && app.Secrets.Read(Secret) is { } token)
            try { await SendAsync<object>(url, token, HttpMethod.Post, "devices/logout", null, cancellationToken); }
            catch (SourceException exception) { app.LogFor<CloudSync>().LogWarning("MatCloud was not told about the disconnecting: {Reason}", exception.Message); }
        await Task.Run(() => app.Secrets.Delete(Secret), CancellationToken.None);
        app.Settings.Update(settings => settings with { Cloud = "", CloudAccount = "" });
        Show(CloudState.Off);
    }

    // ------------------------------------------------------------------------------------------------ keeping in step

    public void Start()
    {
        lock (_gate)
        {
            if (_stop is not null) return;
            _stop = new CancellationTokenSource();
            var stop = _stop.Token;
            _work = Task.Run(() => IsConnected ? FollowAsync(stop) : TakeHandoffAsync(stop), CancellationToken.None);
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? stop;
        lock (_gate) (stop, _stop) = (_stop, null);
        if (stop is null) return;
        await stop.CancelAsync();
        try { await _work.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException) { }
    }

    /// <summary>Something has changed here.</summary>
    public void Kick()
    {
        lock (_gate)
        {
            _isKicked = true;
            _wait?.Cancel();
        }
    }

    private async Task FollowAsync(CancellationToken stop)
    {
        var pause = 2;
        Show(CloudState.Connecting);
        while (!stop.IsCancellationRequested)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(stop);
            try
            {
                var (url, token) = (app.Settings.Read().Cloud, app.Secrets.Read(Secret));
                if (token is null) { Show(CloudState.SignedOut, T("Melde dich noch einmal an.", "Sign in once more.")); return; }
                await RoundAsync(stop);
                pause = 2;
                LastRound = app.Time.GetUtcNow();
                Show(CloudState.Connected);
                lock (_gate)
                {
                    if (_isKicked) { _isKicked = false; continue; }
                    _wait = wait;
                }
                var known = Known;
                var latest = (await SendAsync<WaitAnswer>(url, token, HttpMethod.Get, $"sync/wait?since={known}&timeout=25", null, wait.Token)).Latest;
                // It knows less than was read here: an older backup is back, or its data were deleted.
                if (latest < known) { app.Store.SetMeta(Revision, null); app.Store.MarkAllDirty(); }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (OperationCanceledException) { }
            catch (SourceException exception) when (exception.Trouble == Trouble.SignedOut) { Show(CloudState.SignedOut, exception.Message); return; }
            catch (Exception exception)
            {
                app.LogFor<CloudSync>().LogInformation("MatCloud: {Reason}", exception.Message);
                Show(CloudState.Away, exception is SourceException ? exception.Message : T("Etwas ist schiefgegangen. MatMail versucht es wieder.", "Something went wrong. MatMail tries again."));
                lock (_gate) _wait = wait;
                try { await Task.Delay(TimeSpan.FromSeconds(pause), wait.Token); }
                catch (OperationCanceledException) { }
                pause = Math.Min(60, pause * 2);
            }
            finally { lock (_gate) if (_wait == wait) (_wait, _isKicked) = (null, false); }
        }
    }

    private long Known => long.TryParse(app.Store.Meta(Revision), System.Globalization.CultureInfo.InvariantCulture, out var known) ? known : 0;

    /// <summary>Reads everything new, then sends what is new here; what lost is taken over.</summary>
    internal async Task RoundAsync(CancellationToken cancellationToken)
    {
        var (url, token) = (app.Settings.Read().Cloud, app.Secrets.Read(Secret));
        var isChanged = false;
        for (var round = 0; round < 5; round++)
        {
            while (true)
            {
                var news = await SendAsync<ChangeSet>(url, token, HttpMethod.Get, $"sync/changes?since={Known}&limit={Batch}", null, cancellationToken);
                foreach (var item in news.Items) isChanged |= Take(item);
                if (news.Items.Count > 0) app.Store.SetMeta(Revision, news.Items.Max(item => item.Revision).ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (!news.HasMore) break;
            }
            // What is too long for MatCloud stays here.
            var own = app.Store.DirtyRecords().Where(record => record.Data.Length <= 2_000_000).ToList();
            if (own.Count == 0) break;
            foreach (var some in own.Chunk(Batch))
            {
                var items = some.Select(record => new SyncItem(record.Collection, record.Key, record.IsDeleted ? null : record.Data, record.IsDeleted ? null : RecordJson.Sha256(record.Data), record.UpdatedAt, record.IsDeleted)).ToList();
                var answer = await SendAsync<PushAnswer>(url, token, HttpMethod.Post, "sync/push", new { items }, cancellationToken);
                foreach (var result in answer.Results)
                {
                    if (some.FirstOrDefault(record => record.Collection == result.Collection && record.Key == result.Key) is not { } record) continue;
                    if (!result.Applied && result.Current is { } current) isChanged |= Take(current);
                    app.Store.Sent(record);
                }
            }
        }
        if (!isChanged) return;
        app.Start();
        app.TellMail();
    }

    private bool Take(SyncItem item)
    {
        if (!Collections.Contains(item.Collection)) return false;
        // A record that is none is left alone, here and there.
        if (!item.IsDeleted && (item.Data is null || !IsRecord(item))) return false;
        var isNew = app.Store.Take(new StoredRecord(item.Collection, item.Key, item.IsDeleted ? "" : item.Data!, item.UpdatedAt, IsDirty: false, item.IsDeleted));
        if (isNew && item is { Collection: "accounts", IsDeleted: true })
        {
            // Taken off on another device: nothing of it stays here, only letters that are not out yet.
            app.Store.DropAccount(item.Key);
            app.Secrets.Delete("imap-" + item.Key);
        }
        return isNew;
    }

    private static bool IsRecord(SyncItem item)
    {
        try
        {
            using var document = JsonDocument.Parse(item.Data!);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == item.Key;
        }
        catch (JsonException) { return false; }
    }

    private async Task<TAnswer> SendAsync<TAnswer>(string url, string? token, HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, url + "/api/v1/" + path) { Content = body is null ? null : JsonContent.Create(body, body.GetType(), options: Json) };
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-MatCloud-Protocol", "1");
        request.Headers.UserAgent.ParseAdd("MatMail/" + app.Version);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            using var answer = await http.SendAsync(request, limit.Token);
            if (!answer.IsSuccessStatusCode)
            {
                CloudRefusal? said = null;
                try { said = await answer.Content.ReadFromJsonAsync<CloudRefusal>(Json, limit.Token); }
                catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException) { }
                throw (int)answer.StatusCode switch
                {
                    401 => new SourceException(Trouble.SignedOut, T("Dieser Computer ist in MatCloud nicht mehr angemeldet.", "This computer is no longer signed in to MatCloud.")),
                    404 => new SourceException(Trouble.Missing, T("Unter dieser Adresse antwortet keine MatCloud.", "There is no MatCloud at this address.")),
                    >= 500 => new SourceException(Trouble.Away, T("MatCloud antwortet gerade nicht richtig.", "MatCloud does not answer properly right now.")),
                    _ => new SourceException(Trouble.Refused, said?.Message ?? T("MatCloud hat das abgelehnt.", "MatCloud has refused this."))
                };
            }
            if (answer.StatusCode == System.Net.HttpStatusCode.NoContent || typeof(TAnswer) == typeof(object)) return default!;
            return await answer.Content.ReadFromJsonAsync<TAnswer>(Json, limit.Token) ?? throw new JsonException("empty");
        }
        catch (JsonException exception) { throw new SourceException(Trouble.Missing, T("Unter dieser Adresse antwortet keine MatCloud.", "There is no MatCloud at this address."), exception); }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && SourceException.IsNetwork(exception)) { throw new SourceException(Trouble.Away, T("MatCloud ist nicht erreichbar.", "MatCloud cannot be reached."), exception); }
    }
}
