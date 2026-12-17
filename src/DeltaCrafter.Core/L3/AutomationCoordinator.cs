using DeltaCrafter.Core.L0;
using DeltaCrafter.Core.L1;
using DeltaCrafter.Core.L2;
using Serilog;

namespace DeltaCrafter.Core.L3;

/// <summary>
/// 总编排(L3):定时循环 + 一轮执行 + 单步调试入口(见 partial)。
/// 一轮 = 就绪到大厅 → 进特勤处 → 总览一帧观察四槽位 → 逐设施 领取/开工 →
/// 末尾再观察一帧,以画面为准写调度状态(受阻设施保留「需人工」标记不被覆盖)。
/// 并发约束:同一时刻只允许一轮执行;失败中止整轮、保留游戏现场、通知并退避;
/// 「材料不足/未配置物品」是显式受阻,不算失败、不触发退避。
/// </summary>
public sealed partial class AutomationCoordinator
{
    private readonly LaunchFlow _launch;
    private readonly SpecOpsNavFlow _nav;
    private readonly CollectFlow _collect;
    private readonly CraftStartFlow _craft;
    private readonly AbortFlow _abort;
    private readonly CatalogScanFlow _scan;
    private readonly ICatalogSink _catalogSink;
    private readonly ICatalogLookup _catalog;
    private readonly IAppWindowGuard _windowGuard;
    private readonly ShutdownFlow _shutdown;
    private readonly ScheduleEngine _engine;
    private readonly ScreenProbe _probe;
    private readonly GameWindowBrick _windowBrick;
    private readonly SleepGuardBrick _sleepGuard;
    private readonly Func<AppSettings> _settings;
    private readonly Func<CraftPlanConfig> _plan;
    private readonly INotifier _notifier;
    private readonly IClock _clock;
    private readonly ILogger _log;
    private readonly AutomationRunGate _gate;

    public event Action<CoordinatorStatus>? StatusChanged;
    public CoordinatorStatus Status { get; private set; } = new(EngineMode.Idle, "空闲", null);
    public bool IsRunning => _gate.IsBusy;

    public AutomationCoordinator(LaunchFlow launch, SpecOpsNavFlow nav, CollectFlow collect,
        CraftStartFlow craft, AbortFlow abort, CatalogScanFlow scan, ICatalogSink catalogSink,
        ICatalogLookup catalogLookup, IAppWindowGuard windowGuard, ShutdownFlow shutdown,
        ScheduleEngine engine,
        ScreenProbe probe, GameWindowBrick windowBrick, SleepGuardBrick sleepGuard,
        Func<AppSettings> settings, Func<CraftPlanConfig> plan, INotifier notifier,
        IClock clock, ILogger log, CancellationToken appStop = default)
    {
        _launch = launch; _nav = nav; _collect = collect; _craft = craft; _abort = abort;
        _scan = scan; _catalogSink = catalogSink; _catalog = catalogLookup;
        _windowGuard = windowGuard;
        _shutdown = shutdown;
        _engine = engine; _probe = probe; _windowBrick = windowBrick; _sleepGuard = sleepGuard;
        _settings = settings; _plan = plan; _notifier = notifier; _clock = clock;
        _log = log.ForContext<AutomationCoordinator>();
        _gate = new AutomationRunGate(appStop);
    }

    public IReadOnlyList<FacilityRuntime> FacilitySnapshot() => _engine.State.Facilities;

    public (DateTimeOffset? LastRunAt, string? Summary, bool Failed) LastRunInfo()
    {
        var s = _engine.State;
        return (s.LastRunAt, s.LastRunSummary, s.LastRunFailed);
    }

    /// <summary>提前量:到点前这么多秒检查游戏是否已开,未开则预启动到大厅,
    /// 把启动器/登录/加载耗时消化在等待期里,到点即可直接收取。</summary>
    private const int PrewarmLeadSeconds = 120;
    private DateTimeOffset? _prewarmedFor;

    /// <summary>执行闸门:更新下载/安装期间置位,拒绝一切新触发(自动调度、预启动、
    /// 手动),避免安装程序在半截制造流程中结束游戏进程。可逆:更新失败即解除。
    /// 已在执行的一轮不受影响——调用方应等其自然结束。</summary>
    public Task BlockNewRunsAndWaitAsync(CancellationToken ct) => _gate.BlockNewRunsAndWaitAsync(ct);

    public void UnblockRuns() => _gate.UnblockRuns();

    /// <summary>
    /// 在两轮制造之间执行短事务。利润推荐用它等待当前轮结束并阻止新轮插入,
    /// 保证四个设施的推荐作为一个完整批次写入。
    /// </summary>
    public Task RunBetweenRoundsAsync(Func<Task> action, CancellationToken ct) =>
        _gate.RunBetweenRoundsAsync(action, ct);

    /// <summary>常驻调度循环。仅此处依据设置开合防睡眠;执行中强制防睡眠。</summary>
    public async Task RunSchedulerLoopAsync(CancellationToken appStop)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
            while (await timer.WaitForNextTickAsync(appStop))
            {
                var s = _settings();
                if (_engine.WriteError is { } error && !IsRunning)
                {
                    _sleepGuard.SetActive(false);
                    Publish(new CoordinatorStatus(EngineMode.Faulted, error, null));
                    continue;
                }
                var next = _engine.ComputeNextRunAt(_plan(), s);
                _sleepGuard.SetActive(IsRunning || (s.AutoLoopEnabled && s.PreventSleepWhileWaiting));
                if (!IsRunning)
                    Publish(s.AutoLoopEnabled
                        ? new CoordinatorStatus(EngineMode.WaitingSchedule, "等待下次执行", next)
                        : new CoordinatorStatus(EngineMode.Idle, "自动循环未开启", null));
                if (s.AutoLoopEnabled && next is { } n && !IsRunning && !_gate.IsBlocked)
                {
                    if (_clock.Now >= n)
                        await RunOnceAsync("定时触发", appStop);
                    else if (_clock.Now >= n.AddSeconds(-PrewarmLeadSeconds)
                             && _prewarmedFor != n
                             && _windowBrick.FindGameClient(s.WindowMatch) is null)
                    {
                        // 每个目标时刻只尝试一次预启动;失败会通知,正式轮到点仍会自行启动。
                        _prewarmedFor = n;
                        await PrewarmAsync(appStop);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (appStop.IsCancellationRequested) { /* 应用退出 */ }
    }

    /// <summary>预启动:只把游戏带到大厅就收手,不进特勤处、不动任何设施。
    /// 占用与正式轮相同的执行闸门——预启动未完成时到点的正式轮会顺延到它结束后立即开始。</summary>
    private Task<RunReport> PrewarmAsync(CancellationToken appStop) =>
        ExecuteGuardedAsync("预启动游戏", affectsSchedule: false, requiresCalibration: true,
            async (report, ct) =>
            {
                Publish(new CoordinatorStatus(EngineMode.Running, "预启动游戏(提前上号等待到点)…", null));
                await _launch.EnsureLobbyAsync(ct);
                report.Add("游戏已预启动至大厅,等待到点执行");
            }, appStop);

    public void RequestStop() => _gate.RequestStop();

    /// <summary>中止指定设施的当前制造(总览页「取消」)。成功后把该设施置为空闲,
    /// 下一轮会按(修正后的)计划重新开工。不自动关游戏——留给用户核对/改物品。</summary>
    public Task<RunReport> AbortFacilityAsync(FacilityKey key) =>
        ExecuteGuardedAsync($"中止{FacilityKeys.DisplayName(key)}",
            affectsSchedule: false, requiresCalibration: true, async (report, ct) =>
            {
                var launch = await _launch.EnsureLobbyAsync(ct);
                await _nav.EnterSpecOpsAsync(launch.Hwnd, ct);
                var result = await _abort.AbortAsync(launch.Hwnd, key, ct);
                if (result.Aborted)
                    _engine.RecordObservation(key, FacilityPhase.Idle, "", null, null);
                report.Add(result.Message);
            });

    public Task<RunReport> RunOnceAsync(string trigger, CancellationToken external) =>
        ExecuteGuardedAsync(trigger, affectsSchedule: true, requiresCalibration: true, RunRoundAsync, external);

    /// <summary>「识别当前任务」:上号观察四个设施,把画面上的状态/物品/剩余时间原样写入调度,
    /// 不领取、不开工。面向首次接管——特勤处里已有制造中的任务时,先同步进度再进入循环;
    /// 画面即事实:之前的「需人工」标记也会被本次观察结果覆盖。结束后按设置处置游戏。</summary>
    public Task<RunReport> SyncFacilitiesAsync(string trigger, CancellationToken external) =>
        ExecuteGuardedAsync(trigger, affectsSchedule: true, requiresCalibration: true, SyncRoundAsync, external);

    private async Task<LaunchOutcome> BeginRoundAsync(CancellationToken ct)
    {
        _engine.MarkRunStarted();
        Publish(new CoordinatorStatus(EngineMode.Running, "启动/定位游戏…", null));
        var launch = await _launch.EnsureLobbyAsync(ct);
        Publish(new CoordinatorStatus(EngineMode.Running, "进入特勤处…", null));
        await _nav.EnterSpecOpsAsync(launch.Hwnd, ct);
        return launch;
    }

    private async Task SyncRoundAsync(RunReport report, CancellationToken ct)
    {
        var launch = await BeginRoundAsync(ct);
        Publish(new CoordinatorStatus(EngineMode.Running, "识别设施状态…", null));
        var observations = await _collect.ObserveAllAsync(launch.Hwnd, ct);
        var updates = new List<FacilityRuntime>();
        var now = _clock.Now;
        foreach (var key in FacilityKeys.All)
        {
            var o = observations[key];
            string name = FacilityKeys.DisplayName(key);
            string item = DisplayItem(key, o.ItemName);
            updates.Add(new FacilityRuntime
            {
                Key = key, Phase = o.Phase, ItemName = item, ReadyAt = now + o.Remaining,
            });
            report.Add(o.Phase switch
            {
                FacilityPhase.Crafting =>
                    $"{name}制造中{(item.Length > 0 ? $"「{item}」" : "")}(剩余 {Fmt(o.Remaining!.Value)})",
                FacilityPhase.ReadyToCollect => $"{name}可领取「{item}」",
                _ => $"{name}空闲",
            });
        }

        _engine.RecordObservations(updates);
        await ApplyAfterRunAsync(launch.Hwnd, ct);
    }

    /// <summary>一轮结束时的游戏处置。自动循环开启且下一轮已迫在眉睫(≤90 秒,
    /// 如识别发现有设施可领取)时保持游戏打开直接衔接,避免「刚关就重开」的空转;
    /// 其余情况按「收取后行为」设置处置。</summary>
    private async Task ApplyAfterRunAsync(nint hwnd, CancellationToken ct)
    {
        var s = _settings();
        var next = _engine.ComputeNextRunAt(_plan(), s);
        if (s.AutoLoopEnabled && next is { } n && n <= _clock.Now.AddSeconds(90))
        {
            _log.Information("下一轮已在眼前({Next:HH:mm:ss}),保持游戏打开直接衔接。", n);
            return;
        }
        await _shutdown.ApplyAsync(s.AfterRun, hwnd, ct);
    }

    private async Task RunRoundAsync(RunReport report, CancellationToken ct)
    {
        var plan = _plan();
        bool autoReplenishMaterials = _settings().AutoReplenishMaterials;
        var launch = await BeginRoundAsync(ct);
        var blocked = new HashSet<FacilityKey>();

        Publish(new CoordinatorStatus(EngineMode.Running, "观察设施状态…", null));
        var observations = await _collect.ObserveAllAsync(launch.Hwnd, ct);

        foreach (var fp in plan.Facilities.Where(f => f.Enabled))
        {
            ct.ThrowIfCancellationRequested();
            string name = FacilityKeys.DisplayName(fp.Key);
            var obs = observations[fp.Key];
            Publish(new CoordinatorStatus(EngineMode.Running, $"处理{name}…", null));
            switch (obs.Phase)
            {
                case FacilityPhase.ReadyToCollect:
                    await _collect.CollectAsync(launch.Hwnd, fp.Key, ct);
                    report.Add($"{name}已领取「{DisplayItem(fp.Key, obs.ItemName)}」");
                    await StartCraftForAsync(launch.Hwnd, fp, autoReplenishMaterials, report, blocked, ct);
                    break;
                case FacilityPhase.Idle:
                    await StartCraftForAsync(launch.Hwnd, fp, autoReplenishMaterials, report, blocked, ct);
                    break;
                case FacilityPhase.Crafting:
                    report.Add($"{name}制造中「{DisplayItem(fp.Key, obs.ItemName)}」(剩余 {Fmt(obs.Remaining!.Value)})");
                    break;
            }
        }

        // 末尾统一观察:以画面为准写调度状态;受阻设施跳过,保留 NeedsManual 不被覆盖。
        var final = await _collect.ObserveAllAsync(launch.Hwnd, ct);
        var updates = new List<FacilityRuntime>();
        var now = _clock.Now;
        foreach (var fp in plan.Facilities.Where(f => f.Enabled && !blocked.Contains(f.Key)))
        {
            var o = final[fp.Key];
            string item = DisplayItem(fp.Key, o.ItemName);
            updates.Add(new FacilityRuntime
            {
                Key = fp.Key, Phase = o.Phase, ItemName = item.Length > 0 ? item : fp.ItemName,
                ReadyAt = now + o.Remaining,
            });
        }

        _engine.RecordObservations(updates);
        await ApplyAfterRunAsync(launch.Hwnd, ct);
    }

    private async Task StartCraftForAsync(nint hwnd, FacilityPlan fp, bool autoReplenishMaterials,
        RunReport report, HashSet<FacilityKey> blocked, CancellationToken ct)
    {
        string name = FacilityKeys.DisplayName(fp.Key);
        if (string.IsNullOrWhiteSpace(fp.ItemName) || TextMatch.Canonical(fp.SearchName).Length == 0)
        {
            _engine.RecordObservation(fp.Key, FacilityPhase.NeedsManual, "", null, "未配置制造物品");
            blocked.Add(fp.Key);
            report.Add($"{name}未配置物品,等待人工设置");
            return;
        }
        // SearchName = 目录里的 OCR 原文(若从下拉选中),显示与匹配分离,抗识别误差。
        var result = await _craft.StartAsync(hwnd, fp.Key, fp.SearchName, fp.ItemName,
            autoReplenishMaterials, ct);
        if (result.Started)
        {
            report.Add($"{name}已开始「{fp.ItemName}」(剩余 {Fmt(result.Remaining!.Value)})");
        }
        else
        {
            _engine.RecordObservation(fp.Key, FacilityPhase.NeedsManual, fp.ItemName, null, result.BlockReason);
            blocked.Add(fp.Key);
            report.Add($"{name}受阻:{result.BlockReason},等待人工处理");
        }
    }

    private async Task<RunReport> ExecuteGuardedAsync(string trigger, bool affectsSchedule,
        bool requiresCalibration, Func<RunReport, CancellationToken, Task> body,
        CancellationToken external = default)
    {
        var report = new RunReport(trigger);
        bool started = await _gate.TryRunAsync(
            ct => ExecuteAsync(report, affectsSchedule, requiresCalibration, body, ct), external);
        if (!started)
        {
            string reason = _gate.IsBlocked ? "更新安装进行中" : "已有任务在执行";
            _log.Warning("触发[{Trigger}]被忽略:{Reason}。", trigger, reason);
            report.Add($"{reason},本次触发被忽略");
        }
        return report;
    }

    private async Task ExecuteAsync(RunReport report, bool affectsSchedule, bool requiresCalibration,
        Func<RunReport, CancellationToken, Task> body, CancellationToken ct)
    {
        string trigger = report.Trigger;
        bool cancelled = false;
        Exception? failure = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            _sleepGuard.SetActive(true);
            _windowGuard.MinimizeForRun();
            Publish(new CoordinatorStatus(EngineMode.Running, trigger, null));
            _log.Information("开始执行[{Trigger}]。", trigger);
            if (requiresCalibration && !_probe.Anchors.Calibrated)
                throw new StepFailedException("前置检查",
                    "锚点尚未校准(anchors.json calibrated=false)。请先按《构建与校准指南》完成校准。");
            await body(report, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            cancelled = true;
            report.AddFailure("已停止");
        }
        catch (Exception ex)
        {
            failure = ex;
            report.AddFailure(ex.Message);
            _log.Error(ex, "[{Trigger}]执行失败。", trigger);
        }
        finally
        {
            _windowGuard.RestoreAfterRun();
        }

        var settings = _settings();
        string summary = report.Summary();
        // 一轮只结算一次。观察阶段已经写入失败时,不再尝试写同一个文件。
        if (affectsSchedule && _engine.WriteError is null)
        {
            try
            {
                _engine.MarkRunFinished(summary, failure is not null, settings.FailureRetryMinutes);
            }
            catch (StepFailedException ex)
            {
                failure = ex;
                report.AddFailure(ex.Message);
                _log.Error(ex, "[{Trigger}]保存执行结果失败。", trigger);
            }
        }

        var next = settings.AutoLoopEnabled ? _engine.ComputeNextRunAt(_plan(), settings) : null;
        if (failure is not null)
        {
            if (failure is WarehouseFullException)
                _notifier.Notify("仓库空间不足", "补齐材料或领取制造物品失败，请及时清理游戏仓库后再运行。");
            else
                _notifier.Notify("特勤处执行失败", failure.Message);
            Publish(new CoordinatorStatus(EngineMode.Faulted, failure.Message, next));
            return;
        }
        if (cancelled)
        {
            _log.Information("[{Trigger}]已停止。", trigger);
            Publish(new CoordinatorStatus(EngineMode.Idle, "已停止", null));
            return;
        }

        _log.Information("[{Trigger}]完成:{Summary}", trigger, summary);
        if (affectsSchedule)
            _notifier.Notify("特勤处执行完成", summary + (next is { } n ? $"。下次执行 {n:HH:mm}" : ""));
        Publish(new CoordinatorStatus(settings.AutoLoopEnabled ? EngineMode.WaitingSchedule : EngineMode.Idle,
            "上次执行成功", next));
    }

    /// <summary>槽位 OCR 物品名 → 目录规范显示名;解析不出保留原文(可能是目录外物品,不猜)。
    /// 总览卡片与通知里呈现的是数据库写法,而非「7毛2×39mmAP」这类识别原文。</summary>
    private string DisplayItem(FacilityKey key, string ocrName) =>
        ocrName.Length == 0 ? "" : _catalog.ResolveDisplayName(key, ocrName) ?? ocrName;

    private void Publish(CoordinatorStatus status)
    {
        if (status == Status) return;
        Status = status;
        StatusChanged?.Invoke(status);
    }

    private static string Fmt(TimeSpan t) =>
        $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";
}
