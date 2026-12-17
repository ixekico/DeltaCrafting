namespace DeltaCrafter.Core.L3;

/// <summary>制造和调试任务不排队。行情写入等待空档，更新先禁止新任务再等待在途任务。</summary>
internal sealed class AutomationRunGate(CancellationToken appStop)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stopLock = new();
    private CancellationTokenSource? _active;
    private volatile bool _blocked;

    public bool IsBusy => _gate.CurrentCount == 0;
    public bool IsBlocked => _blocked;

    public async Task<bool> TryRunAsync(Func<CancellationToken, Task> run, CancellationToken external)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(appStop, external);
        stop.Token.ThrowIfCancellationRequested();
        if (_blocked || !_gate.Wait(0)) return false;
        try
        {
            // 更新可能在首次检查与取得锁之间开始。
            if (_blocked) return false;
            lock (_stopLock) _active = stop;
            await run(stop.Token);
            return true;
        }
        finally
        {
            // 在释放令牌源前撤下引用,避免与 UI 的停止请求并发释放。
            lock (_stopLock) _active = null;
            _gate.Release();
        }
    }

    public void RequestStop()
    {
        lock (_stopLock) _active?.Cancel();
    }

    public async Task RunBetweenRoundsAsync(Func<Task> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await action();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task BlockNewRunsAndWaitAsync(CancellationToken ct)
    {
        _blocked = true;
        try
        {
            await _gate.WaitAsync(ct);
            _gate.Release();
        }
        catch (OperationCanceledException)
        {
            _blocked = false;
            throw;
        }
    }

    public void UnblockRuns() => _blocked = false;
}
