using MatMailDesktop.Core.Business;
using MatMailDesktop.Core.Cloud;
using MatMailDesktop.Core.Models;
using static MatMailDesktop.Core.Tests.TestPlace;

namespace MatMailDesktop.Core.Tests;

/// <summary>MatCloud, stage A: docs/FORMAT.md, section 2.</summary>
public sealed class CloudTests : IAsyncLifetime
{
    private readonly TestPlace _place = new();
    private FakeCloud Cloud => _place.Server.Cloud;
    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _place.DisposeAsync();

    private async Task<MatMailApp> ConnectAsync(string data)
    {
        var app = _place.Start(data);
        await app.Cloud.ConnectAsync(FakeCloud.Host, _ => { }, default);
        await Until(() => app.Cloud.State == CloudState.Connected);
        return app;
    }

    [Fact]
    public async Task Accounts_travel_without_a_password_and_ask_for_it_on_the_other_computer()
    {
        var one = await ConnectAsync("eins");
        Assert.Equal("matmail", Cloud.App);
        var account = await _place.AddImapAsync(one);
        one.Store.Save(new Signature { Name = "Kurz", Html = "<p>Anna</p>" });
        one.Cloud.Kick();
        await Until(() => Cloud.Items.Count == 2);
        Assert.DoesNotContain(Cloud.Items.Values, item => item.ToJsonString().Contains("geheim-1"));
        var two = await ConnectAsync("zwei");
        await Until(() => two.Accounts.Count == 1 && two.Store.Records<Signature>().Count == 1);
        Assert.True(two.Status(two.Accounts[0]).NeedsSignIn);
        await _place.AddImapAsync(two);

        // Another server from the cloud gets no password until the person says so.
        var logins = _place.Imap.Commands.Count;
        one.Save(one.Accounts[0] with { Imap = one.Accounts[0].Imap! with { Host = "localhost" } });
        await Until(() => two.Accounts[0].Imap!.Host == "localhost" && two.Status(two.Accounts[0]).NeedsSignIn);

        await one.RemoveAsync(one.Accounts[0], default);
        await Until(() => two.Accounts.Count == 0);
        Assert.Empty(two.Store.Folders(account.Id));
        Assert.True(logins > 0);
    }

    [Fact]
    public async Task The_last_writer_wins_and_what_nobody_knows_is_left_alone()
    {
        Cloud.Put("signatures", "neuer", "{\"formatVersion\":9,\"id\":\"neuer\",\"name\":\"Von morgen\",\"html\":\"\",\"text\":\"\",\"updatedAt\":\"2026-12-01T00:00:00Z\"}", DateTimeOffset.UtcNow);
        Cloud.Put("signatures", "kaputt", "kein json", DateTimeOffset.UtcNow);
        Cloud.Put("pictures", "x", "{}", DateTimeOffset.UtcNow);
        var one = await ConnectAsync("eins");
        await Until(() => one.Store.Records<Signature>().Any(signature => signature.IsNewer));
        Assert.Single(one.Store.Records<Signature>());
        var view = one.Store.Save(new SavedView { Name = "Rechnungen", Query = "rechnung" });
        one.Cloud.Kick();
        await Until(() => Cloud.Items.ContainsKey(("views", view.Id)));
        // Written with a property of tomorrow; it is still there after a change here.
        var text = ((string)Cloud.Items[("views", view.Id)]["data"]!).Replace("\"name\":\"Rechnungen\"", "\"name\":\"Belege\",\"morgen\":7");
        Cloud.Put("views", view.Id, text, DateTimeOffset.UtcNow.AddSeconds(1));
        await Until(() => one.Store.Records<SavedView>()[0].Name == "Belege");
        await Task.Delay(1100);
        one.Store.Save(one.Store.Records<SavedView>()[0] with { Order = 3 });
        one.Cloud.Kick();
        await Until(() => ((string)Cloud.Items[("views", view.Id)]["data"]!).Contains("\"order\":3"));
        Assert.Contains("\"morgen\":7", (string)Cloud.Items[("views", view.Id)]["data"]!);
    }

    [Fact]
    public async Task Signed_out_it_stops_and_disconnecting_keeps_everything_here()
    {
        var one = await ConnectAsync("eins");
        one.Store.Save(new Template { Name = "Danke" });
        one.Cloud.Kick();
        await Until(() => Cloud.Items.Count == 1);
        Cloud.Token = "anders";
        Cloud.Put("views", "x", null, DateTimeOffset.UtcNow);
        await Until(() => one.Cloud.State == CloudState.SignedOut);
        await one.Cloud.DisconnectAsync(default);
        Assert.False(one.Cloud.IsConnected);
        Assert.Single(one.Store.Records<Template>());
    }

    [Fact]
    public void The_address_of_MatCloud_is_known() => Assert.Equal("https://matcloud.info", CloudSync.DefaultAddress);
}
