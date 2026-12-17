using DeltaCrafter.Core.L3;
using Xunit;

namespace DeltaCrafter.Core.Tests;

public class AutomationRunGateTests
{
    [Theory]
    [InlineData("caller")]
    [InlineData("shutdown")]
    [InlineData("stop")]
    public async Task Cancellation_reaches_the_active_round_and_releases_the_gate(string source)
    {
        using var shutdown = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        var gate = new AutomationRunGate(shutdown.Token);
        var active = gate.TryRunAsync(ct => Task.Delay(Timeout.Infinite, ct), caller.Token);
        Assert.True(gate.IsBusy);
        Assert.False(await gate.TryRunAsync(_ => throw new Exception("重复执行"), default));

        switch (source)
        {
            case "caller": caller.Cancel(); break;
            case "shutdown": shutdown.Cancel(); break;
            case "stop": gate.RequestStop(); break;
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(gate.IsBusy);
        gate.RequestStop();
        if (source != "shutdown")
            Assert.True(await gate.TryRunAsync(_ => Task.CompletedTask, default));
    }

    [Fact]
    public async Task Already_cancelled_round_cannot_start()
    {
        var gate = new AutomationRunGate(default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            gate.TryRunAsync(_ => throw new Exception("不应执行"), new CancellationToken(true)));
        Assert.False(gate.IsBusy);
    }

    [Fact]
    public async Task Update_waits_for_active_round_then_blocks_new_rounds_until_unblocked()
    {
        var gate = new AutomationRunGate(default);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var round = gate.TryRunAsync(_ => finish.Task, default);
        var update = gate.BlockNewRunsAndWaitAsync(default);
        Assert.False(update.IsCompleted);
        finish.SetResult();
        Assert.True(await round);
        await update.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(await gate.TryRunAsync(_ => throw new Exception("更新期间执行"), default));

        gate.UnblockRuns();
        Assert.True(await gate.TryRunAsync(_ => Task.CompletedTask, default));
    }

    [Fact]
    public async Task Failed_round_does_not_lock_out_plan_writes_or_the_next_round()
    {
        var gate = new AutomationRunGate(default);
        await Assert.ThrowsAsync<IOException>(() => gate.TryRunAsync(_ => throw new IOException(), default));
        await gate.RunBetweenRoundsAsync(() => Task.CompletedTask, default).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(await gate.TryRunAsync(_ => Task.CompletedTask, default));
    }
}
