namespace MatMailDesktop.Core.Tests;

public sealed class SettingsTests : IAsyncLifetime
{
    private readonly TestPlace _place = new();
    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _place.DisposeAsync();

    [Fact]
    public void Somebody_reading_the_settings_does_not_keep_them_from_being_written()
    {
        var app = _place.Start(isIdle: true);
        app.Settings.Update(settings => settings with { Theme = "dark" });
        var reader = new FileStream(app.Paths.SettingsFile, FileMode.Open, FileAccess.Read, FileShare.Read);
        // A thread of its own: those of the pool are busy with the other tests.
        var closing = new Thread(() => { Thread.Sleep(120); reader.Dispose(); });
        closing.Start();
        app.Settings.Update(settings => settings with { Theme = "light" });
        closing.Join();
        Assert.Contains("light", File.ReadAllText(app.Paths.SettingsFile));
    }
}
