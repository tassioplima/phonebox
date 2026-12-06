using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>Go live with OBS closed: the agent opens OBS first, but only when a Go live widget allows it.</summary>
public sealed class ObsLaunchTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pb-obslaunch-" + Guid.NewGuid().ToString("N"));
    public ObsLaunchTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private ObsMonitor Monitor(bool control, bool launch, bool obsEnabled, Func<string?> launcher, bool running = false)
    {
        var path = Path.Combine(_dir, "config.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            obs = new { enabled = obsEnabled },
            pages = new object[] { new { id = "live", enabled = true, widgets = new[] { new { type = "obs-golive", options = new { control, launch } } } } },
        }));
        return new ObsMonitor(new ConfigStore(path), NullLogger<ObsMonitor>.Instance)
        {
            IsObsRunning = () => running,
            LaunchObs = launcher,
            LaunchWait = TimeSpan.FromMilliseconds(600),
        };
    }

    [Fact]
    public async Task OpensObsWhenItIsClosedAndTheWidgetAllowsIt()
    {
        var opened = 0;
        var m = Monitor(control: true, launch: true, obsEnabled: true, () => { opened++; return null; });
        var error = await m.GoLiveAsync("Twitch");
        Assert.Equal(1, opened);
        Assert.Contains("WebSocket", error); // nothing answers in the test, so it gives up after the wait
    }

    [Fact]
    public async Task DoesNotOpenObsWithoutTheLaunchOption()
    {
        var opened = 0;
        var m = Monitor(control: true, launch: false, obsEnabled: true, () => { opened++; return null; });
        var error = await m.GoLiveAsync("Twitch");
        Assert.Equal(0, opened);
        Assert.Contains("Open OBS first", error);
    }

    [Fact]
    public async Task DoesNotOpenObsWithoutControl()
    {
        var opened = 0;
        var m = Monitor(control: false, launch: true, obsEnabled: true, () => { opened++; return null; });
        Assert.Contains("turned off", await m.GoLiveAsync("Twitch"));
        Assert.Equal(0, opened);
    }

    [Fact]
    public async Task ReportsWhyObsCouldNotBeOpened()
    {
        var m = Monitor(control: true, launch: true, obsEnabled: true, () => "OBS Studio was not found in Program Files");
        Assert.Equal("OBS Studio was not found in Program Files", await m.GoLiveAsync("Twitch"));
    }

    [Fact]
    public async Task DoesNotStartASecondObsWhenOneIsAlreadyRunning()
    {
        var opened = 0;
        var m = Monitor(control: true, launch: true, obsEnabled: true, () => { opened++; return null; }, running: true);
        await m.GoLiveAsync("Twitch");
        Assert.Equal(0, opened);
    }

    [Fact]
    public async Task NeedsObsTurnedOnInSettings()
    {
        var opened = 0;
        var m = Monitor(control: true, launch: true, obsEnabled: false, () => { opened++; return null; });
        Assert.Contains("Settings", await m.GoLiveAsync("Twitch"));
        Assert.Equal(0, opened);
    }
}
