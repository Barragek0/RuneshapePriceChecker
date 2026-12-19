using Microsoft.Extensions.Hosting;

namespace RuneshapePriceChecker.App.Dashboard;

internal static class HostedServiceActivity
{
    internal static string GetState(BackgroundService service)
    {
        var task = service.ExecuteTask;
        return task is null ? "Starting" : task.IsFaulted ? "Failed" : task.IsCompleted ? "Stopped" : "Running";
    }
}
