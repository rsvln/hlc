using HomeLabControlAgent.Models;
using HomeLabControlAgent.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HomeLabControlAgent.Tests;

public sealed class PowerSchedulerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hlc-power-").FullName;
    private string State => Path.Combine(_dir, "power-pending.json");
    private readonly TaskCompletionSource<bool> _executed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private PowerScheduler Create() => new(NullLogger.Instance, _ =>
    {
        _executed.TrySetResult(File.Exists(State));
        return new PowerResponse { Success = true };
    }, State);

    [Fact]
    public async Task ImmediateActionClearsStateBeforeCallback()
    {
        using var scheduler = Create();
        Assert.True(scheduler.Schedule(PowerAction.Reboot, 0).Success);
        Assert.False(await _executed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(File.Exists(State));
        Assert.Null(scheduler.Pending);
        using var restarted = Create();
        Assert.Null(restarted.Pending);
    }

    [Fact]
    public void ReplacedThenCancelledActionDoesNotReturn()
    {
        using (var scheduler = Create())
        {
            Assert.True(scheduler.Schedule(PowerAction.Reboot, 300).Success);
            Assert.True(scheduler.Schedule(PowerAction.Shutdown, 300).Success);
            Assert.Contains("Shutdown", File.ReadAllText(State));
            Assert.True(scheduler.Cancel());
            Assert.False(scheduler.Cancel());
        }
        using var restarted = Create();
        Assert.Null(restarted.Pending);
        Assert.False(File.Exists(State));
        Assert.False(_executed.Task.IsCompleted);
    }

    [Fact]
    public void FailedReplacementPreservesOriginal()
    {
        using var scheduler = Create();
        Assert.True(scheduler.Schedule(PowerAction.Reboot, 300).Success);
        Directory.CreateDirectory(State + ".tmp");
        Assert.False(scheduler.Schedule(PowerAction.Shutdown, 300).Success);
        Assert.Equal(PowerAction.Reboot, scheduler.Pending?.Action);
        Assert.Contains("Reboot", File.ReadAllText(State));
    }

    [Fact]
    public void RestartRestoresOnlyCurrentAction()
    {
        using (var scheduler = Create())
            Assert.True(scheduler.Schedule(PowerAction.Reboot, 300, false).Success);
        Assert.True(File.Exists(State));
        if (Environment.TickCount64 < 61000) return; // Первая минута загрузки исключена при восстановлении.
        using var restarted = Create();
        Assert.Equal(PowerAction.Reboot, restarted.Pending?.Action);
        Assert.False(restarted.Pending!.Force);
        Assert.True(restarted.Cancel());
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
