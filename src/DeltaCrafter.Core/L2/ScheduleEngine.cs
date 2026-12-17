using DeltaCrafter.Core.L0;
using DeltaCrafter.Core.L1;
using Serilog;

namespace DeltaCrafter.Core.L2;

/// <summary>
/// 调度计算与状态持久化(state.json)。时间依据只有一条:游戏内倒计时的 OCR 读数。
/// NeedsManual 的设施不参与触发计算(避免反复空跑),但每轮执行仍会重新观察它,
/// 用户补齐材料后下一轮自动恢复。失败退避闸门由成功一轮清除。
/// </summary>
public sealed class ScheduleEngine
{
    private readonly JsonStoreBrick _store;
    private readonly string _statePath;
    private readonly IClock _clock;
    private readonly ILogger _log;

    // 执行闸门串行写入。UI 和调度线程始终读取同一批已落盘的不可变记录。
    private volatile ScheduleState _state;
    public ScheduleState State => _state;
    private volatile string? _writeError;
    public string? WriteError => _writeError;

    public ScheduleEngine(JsonStoreBrick store, string statePath, IClock clock, ILogger log)
    {
        _store = store;
        _statePath = statePath;
        _clock = clock;
        _log = log.ForContext<ScheduleEngine>();
        _state = store.LoadOrCreate(statePath, ScheduleState.CreateDefault);
        if (_state.Facilities.Any(f => f is null || !Enum.IsDefined(f.Key) || !Enum.IsDefined(f.Phase))
            || _state.Facilities.DistinctBy(f => f.Key).Count() != _state.Facilities.Length)
            throw new InvalidDataException($"{statePath} 含有重复设施或未知的设施状态。");
    }

    public void RecordObservation(FacilityKey key, FacilityPhase phase, string itemName,
        DateTimeOffset? readyAt, string? manualReason) =>
        RecordObservations([new FacilityRuntime
        {
            Key = key, Phase = phase, ItemName = itemName, ReadyAt = readyAt, ManualReason = manualReason,
        }]);

    public void RecordObservations(IReadOnlyCollection<FacilityRuntime> observations)
    {
        if (observations.Count == 0) return;
        var state = State;
        var facilities = state.Facilities.ToDictionary(f => f.Key);
        var now = _clock.Now;
        foreach (var observation in observations)
            facilities[observation.Key] = observation with { ObservedAt = now };
        Save(state with { Facilities = [.. facilities.Values] });
    }

    /// <summary>
    /// 下次执行时刻。取启用设施中最早的需求点:
    /// 制造中 → 完成时刻+缓冲;可领取/空闲/从未观察 → 现在;NeedsManual → 不触发。
    /// 失败退避期内不早于退避截止。没有任何启用设施需要动作时返回 null。
    /// </summary>
    public DateTimeOffset? ComputeNextRunAt(CraftPlanConfig plan, AppSettings settings)
    {
        // 失去写入能力后不能依据旧进度重复触发。手动同步成功后重新参与调度。
        if (_writeError is not null) return null;
        var state = State;
        var now = _clock.Now;
        DateTimeOffset? next = null;
        foreach (var fp in plan.Facilities.Where(f => f.Enabled))
        {
            var rt = state.For(fp.Key);
            DateTimeOffset? candidate = rt.Phase switch
            {
                FacilityPhase.Crafting when rt.ReadyAt is { } ready =>
                    ready + TimeSpan.FromSeconds(settings.RunBufferSeconds),
                FacilityPhase.Crafting => now, // 制造中但没有读数,重新观察
                FacilityPhase.ReadyToCollect or FacilityPhase.Idle or FacilityPhase.Unknown => now,
                FacilityPhase.NeedsManual => null,
                _ => null,
            };
            if (candidate is { } c && (next is null || c < next)) next = c;
        }

        if (next is { } n && state.FailureBackoffUntil is { } backoff && backoff > n)
            next = backoff;
        return next;
    }

    public void MarkRunStarted() => Save(State with { LastRunAt = _clock.Now });

    public void MarkRunFinished(string summary, bool failed, int failureRetryMinutes)
    {
        Save(State with
        {
            LastRunSummary = summary,
            LastRunFailed = failed,
            FailureBackoffUntil = failed ? _clock.Now.AddMinutes(failureRetryMinutes) : null,
        });
        if (failed)
            _log.Warning("本轮失败,{Minutes} 分钟后才会再次自动尝试。", failureRetryMinutes);
    }

    private void Save(ScheduleState state)
    {
        try
        {
            _store.Save(_statePath, state);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _writeError = $"无法保存 {_statePath}，自动调度已暂停。请检查文件权限和磁盘空间后重新识别当前任务。";
            throw new StepFailedException("保存调度状态", _writeError, inner: ex);
        }
        _state = state;
        _writeError = null;
    }
}
