using ILD.Core.Services.Implementations;

namespace ILD.Tests;

public class RunDrivesTests
{
    private readonly RunDrives _drives = new(_ => Task.CompletedTask);
    private readonly Guid _runId = Guid.NewGuid();

    [Fact]
    public async Task A_second_claim_is_refused_while_the_run_is_driven()
    {
        var release = new TaskCompletionSource<bool>();
        var first = _drives.TryDrive(_runId, _ => release.Task);
        var secondRan = false;

        var second = _drives.TryDrive(_runId, _ => Task.FromResult(secondRan = true));

        Assert.Null(second);
        release.SetResult(true);
        await first!;
        Assert.False(secondRan);
    }

    [Fact]
    public async Task A_run_can_be_claimed_again_after_its_drive_ended()
    {
        await _drives.TryDrive(_runId, _ => Task.FromResult(true))!;

        var again = _drives.TryDrive(_runId, _ => Task.FromResult(true));

        Assert.NotNull(again);
        await again;
    }
}
