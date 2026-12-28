using HomeLabControl.Services;
using Xunit;

namespace HomeLabControl.Tests;

public class DeployRecoveryTests
{
    [Theory]
    [InlineData(true, "restored")]
    [InlineData(false, "restarted")]
    public async Task RecoveryChecksHealthAfterServiceStart(bool backup, string expected)
    {
        bool? restored = null;
        var result = await DeployService.RecoverAsync(backup, restore =>
        {
            restored = restore;
            return Task.CompletedTask;
        }, () => Task.FromResult(restored == backup));
        Assert.Equal(backup, restored);
        Assert.Contains(expected, result);
    }

    [Fact]
    public async Task ServiceFailureSkipsHealthCheck()
    {
        var result = await DeployService.RecoverAsync(true,
            _ => throw new IOException("start failed"), () => throw new Exception("unexpected probe"));
        Assert.Equal("Recovery failed: start failed", result);
    }

    [Fact]
    public async Task OfflineServiceIsNotReportedAsRestored()
    {
        var result = await DeployService.RecoverAsync(true, _ => Task.CompletedTask, () => Task.FromResult(false));
        Assert.Contains("unconfirmed", result);
        Assert.DoesNotContain("restored", result);
    }

    [Theory]
    [InlineData(@"C:\", true)]
    [InlineData(@"D:\apps", true)]
    [InlineData(@"C:\apps\..\Windows", true)]
    [InlineData("/", false)]
    [InlineData("/srv/../etc", false)]
    public void RejectsBroadOrAmbiguousTargets(string path, bool windows) =>
        Assert.Throws<ArgumentException>(() => DeployService.ValidateTarget(path, "agent", "agent", windows));

    [Fact]
    public void SupportsProgramFilesAndLinux()
    {
        DeployService.ValidateTarget(@"C:\Program Files\HomeLabControlAgent", "agent", "agent.exe", true);
        DeployService.ValidateTarget("/srv/homeLabControlAgent", "agent", "agent", false);
    }
}
