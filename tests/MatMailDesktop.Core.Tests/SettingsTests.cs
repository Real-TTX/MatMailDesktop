namespace MatMailDesktop.Core.Tests;

public sealed class SettingsTests : IAsyncLifetime
{
    private readonly TestPlace _place = new();
    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _place.DisposeAsync();

    [Fact]
    public async Task Somebody_reading_the_settings_does_not_keep_them_from_being_written()
    {
        var app = _place.Start(isIdle: true);
        app.Settings.Update(settings => settings with { Theme = "dark" });
        var reader = new FileStream(app.Paths.SettingsFile, FileMode.Open, FileAccess.Read, FileShare.Read);
        var closing = Task.Run(async () => { await Task.Delay(120); reader.Dispose(); });
        app.Settings.Update(settings => settings with { Theme = "light" });
        await closing;
        Assert.Contains("light", File.ReadAllText(app.Paths.SettingsFile));
    }
}
