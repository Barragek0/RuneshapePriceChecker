using Microsoft.Extensions.Hosting;
using RuneshapePriceChecker.App.Dashboard;
using Xunit;

namespace RuneshapePriceChecker.Tests.Dashboard;

public sealed class DebugMetricsActivityTests
{
    [Fact]
    public async Task SnapshotReportsServiceLifecycleAndCurrentOcrActivity()
    {
        using var service = new TestService();
        var metrics = new DebugMetricsCollector();
        var activity = "Paused: setup";
        metrics.ConfigureActivity(() => [new ServiceActivity("Test", HostedServiceActivity.GetState(service))], () => activity);
        Assert.Equal("Starting", Assert.Single(metrics.GetSnapshot().BackgroundServices).State);

        await service.StartAsync(CancellationToken.None);
        activity = "Monitoring game";
        var running = metrics.GetSnapshot();
        Assert.Equal("Monitoring game", running.OcrActivity);
        Assert.Equal("Running", Assert.Single(running.BackgroundServices).State);

        await service.StopAsync(CancellationToken.None);
        Assert.Equal("Stopped", Assert.Single(metrics.GetSnapshot().BackgroundServices).State);
    }

    private sealed class TestService : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.Delay(Timeout.Infinite, stoppingToken);
    }
}
