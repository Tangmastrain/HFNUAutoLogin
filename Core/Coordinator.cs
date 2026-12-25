using System.Net.NetworkInformation;
using CampusAutoLogin.Auth;
using CampusAutoLogin.Platform;
using CampusAutoLogin.Storage;
using Microsoft.Win32;

namespace CampusAutoLogin.Core;

/// <summary>
/// 调度中枢：连通性巡检 → 未联网则自动登录 → 失败按类型分流（网络类指数退避重试 / 业务类停止重试）。
/// 事件驱动加成：网线插拔、休眠唤醒立即触发，把「最多等 60 秒」变成「秒级响应」。
/// </summary>
public sealed class Coordinator : IDisposable
{
    private readonly PortalAuthProvider _auth;
    private readonly AppConfigStore _cfg;
    private readonly CredentialStore _creds;
    private readonly RetryPolicy _retry = new();

    private readonly object _stateLock = new();
    private TaskCompletionSource _signal = NewSignal();

    private readonly CancellationTokenSource _cts = new();
    private CancellationTokenSource? _activeCycle;
    private Task? _loop;
    private bool _paused;
    private bool _runOnce;        // 单次执行请求（立即登录）：暂停态下也跑一轮，之后回到暂停
    private bool _pauseAnnounced; // 已播报「自动登录已暂停」；注销等终态文案置 true 防覆盖
    private bool _disposed;

    private volatile string _currentStatus = "";
    private long _lastLoginTicks; // DateTime.Now.ToBinary()，0 表示从未成功登录

    private volatile bool _hotspotOkThisPeriod; // 当前在线周期热点已开启成功（防抖）
    private long _lastHotspotAttemptTicks;      // 上次热点尝试时间（UtcNow.Ticks），失败后 5 分钟冷却
    private readonly bool _allowHotspot;        // --boot 模式（session 0）无法操作热点，直接跳过

    public event Action<string>? StatusChanged;

    /// <summary>当前状态快照（string 引用写原子；供状态窗主动拉取，不依赖事件时序）。</summary>
    public string CurrentStatus => _currentStatus;

    /// <summary>上次登录成功时间（null = 尚未成功过）。用 long 存储避免 DateTime? 跨线程读撕裂。</summary>
    public DateTime? LastLoginAt => _lastLoginTicks == 0
        ? null
        : DateTime.FromBinary(_lastLoginTicks);

    public Coordinator(PortalAuthProvider auth, AppConfigStore cfg, CredentialStore creds,
        bool allowHotspot = true)
    {
        _auth = auth;
        _cfg = cfg;
        _creds = creds;
        _allowHotspot = allowHotspot;
    }

    public void Start()
    {
        NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
        SystemEvents.PowerModeChanged += OnPowerMode;
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    // ------------------------------------------------ 触发控制（线程安全）

    /// <summary>恢复自动登录并立即执行一次检测（「自动登录」开关开启时调用）。</summary>
    public void TriggerNow()
    {
        lock (_stateLock)
        {
            _paused = false;
            _signal.TrySetResult();
        }
    }

    /// <summary>
    /// 单次执行一轮检测/登录，不改变暂停状态（托盘「立即登录」/ 手动登录成功后调用）。
    /// 自动登录关闭时执行完这一轮即回到暂停，不会把开关「偷偷」打开。
    /// </summary>
    public void RunOnceNow()
    {
        lock (_stateLock)
        {
            _runOnce = true;
            _signal.TrySetResult();
        }
    }

    /// <summary>仅唤醒调度循环以应用新配置（高级设置保存后调用）；暂停状态下无副作用。</summary>
    public void RefreshConfig() => Wake();

    /// <summary>立即尝试开启热点（主窗口热点开关打开时调用），不影响登录调度与暂停状态。</summary>
    public void TriggerHotspotNow()
    {
        _hotspotOkThisPeriod = false; // 用户显式操作：重置周期防抖，允许立即尝试（5 分钟失败冷却仍生效）
        MaybeStartHotspot();
    }

    /// <summary>暂停自动登录，并取消正在进行的检测或登录。</summary>
    public void Pause() => PauseCycle(announcePause: true);

    private void PauseCycle(bool announcePause)
    {
        lock (_stateLock)
        {
            _paused = true;
            _runOnce = false;
            _pauseAnnounced = !announcePause;
            _activeCycle?.Cancel();
            _signal.TrySetResult();
        }
    }

    /// <summary>
    /// 立即注销并暂停自动登录（主窗口「断开」按钮 / 托盘「断开连接」菜单共用），
    /// 避免注销后被立刻拉回。会先取消在途的自动登录请求，再发注销。
    /// </summary>
    public async Task<AuthResult> LogoutAsync()
    {
        PauseCycle(announcePause: false); // 由注销流程更新状态文案

        SetStatus("正在注销…");
        var r = await _auth.LogoutAsync(CancellationToken.None);
        SetStatus(r.Success ? "已断开" : "注销失败：" + r.Message);
        return r;
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Wake()
    {
        lock (_stateLock) _signal.TrySetResult();
    }

    // ------------------------------------------------ 事件钩子

    private void OnNetworkChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable) Wake(); // 网线插上 / Wi-Fi 连上（不清除暂停状态）
    }

    private void OnPowerMode(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) Wake(); // 休眠唤醒（不清除暂停状态）
    }

    // ------------------------------------------------ 主循环

    private async Task RunAsync(CancellationToken ct)
    {
        SetStatus("正在检测…");
        while (!ct.IsCancellationRequested)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var authCt = linked.Token;
            bool oneShot;
            bool paused;
            bool announcePause;
            lock (_stateLock)
            {
                // 登记可取消的检测周期和读取暂停状态必须一起完成。
                _activeCycle = linked;
                oneShot = _runOnce;
                _runOnce = false;
                paused = _paused && !oneShot;
                announcePause = paused && !_pauseAnnounced;
                if (announcePause) _pauseAnnounced = true;
            }
            try
            {
                if (paused)
                {
                    if (announcePause) SetStatus("自动登录已暂停");
                    await WaitAsync(Timeout.Infinite, ct);
                    continue;
                }

                // v3.0.3：连通性探测超时（HttpClient.Timeout → TaskCanceledException）不等于「注销取消」。
                // 断网夜里探测地址可能整夜超时 —— 若让它冒到外层 catch 只做退避，就会永远卡在
                // 「IsOnlineAsync 超时 → 退避 → 再超时」，永远走不到 LoginAsync。
                // 超时只说明「探测不到」→ 按未联网处理，继续走登录流程（能否登录由 Portal 判定）。
                bool online;
                try
                {
                    online = await ConnMonitor.IsOnlineAsync(authCt);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && !authCt.IsCancellationRequested)
                {
                    online = false;
                }

                // 防假在线：部分校园网对连通性探测地址放行/伪造 204，未认证时也会判「在线」。
                // 已连接 = 真联网 且 通过认证态确认（劫持特征 或 HTTPS 真外网确认失败 → 走登录流程）。
                if (online && !await _auth.IsPortalAuthenticatedAsync(authCt))
                    online = false;

                authCt.ThrowIfCancellationRequested();
                if (online)
                {
                    _retry.Reset();
                    SetStatus("已连接");
                    MaybeStartHotspot();
                    await CycleEndAsync(oneShot, CheckInterval(), ct);
                    continue;
                }

                _hotspotOkThisPeriod = false; // 掉线 → 进入新的在线周期，允许再次尝试开热点

                var cred = _creds.Load();
                if (cred is null || string.IsNullOrEmpty(cred.Username))
                {
                    SetStatus("未配置账号");
                    await CycleEndAsync(oneShot, 15, ct);
                    continue;
                }

                authCt.ThrowIfCancellationRequested();
                SetStatus("正在登录…");
                var r = await _auth.LoginAsync(cred, authCt);
                authCt.ThrowIfCancellationRequested();

                if (r.Success)
                {
                    // Portal 应答成功≠真联网：若 AC 仍在劫持（探测地址被放行的假在线场景），
                    // 按网络类失败退避重试，不得显示「已连接」
                    bool authenticated = await _auth.IsPortalAuthenticatedAsync(authCt);
                    authCt.ThrowIfCancellationRequested();
                    if (!authenticated)
                    {
                        SetStatus("重试中…");
                        int wait2 = _retry.Next();
                        await CycleEndAsync(oneShot, wait2, ct);
                        continue;
                    }

                    _retry.Reset();
                    Interlocked.Exchange(ref _lastLoginTicks, DateTime.Now.ToBinary());
                    SetStatus("已连接");
                    MaybeStartHotspot(); // 登录成功 → 联动开热点
                    await CycleEndAsync(oneShot, CheckInterval(), ct);
                }
                else if (r.FailureKind == AuthFailureKind.Business)
                {
                    // 密码错误等业务失败：停止自动重试，防止触发账号安全锁定。
                    // 退避同步复位：用户改好密码后再遇网络抖动，应从 5s 重新起算而非残留 300s
                    _retry.Reset();
                    SetStatus("登录失败：" + r.Message);
                    await CycleEndAsync(oneShot, 600, ct); // 10 分钟后才允许自动再试；可随时手动触发
                }
                else
                {
                    // 网络类失败：指数退避 5s → 10s → ... → 300s
                    SetStatus("重试中…");
                    int wait = _retry.Next();
                    await CycleEndAsync(oneShot, wait, ct);
                }
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested) break; // 程序退出
                if (authCt.IsCancellationRequested)
                    continue; // 暂停或注销取消了本轮，重新读取调度状态

                // HTTP 请求超时按普通网络故障处理，使用同样的指数退避。
                SetStatus("重试中…");
                await CycleEndAsync(oneShot, _retry.Next(), ct);
            }
            catch
            {
                try { await WaitAsync(10, ct); }
                catch (OperationCanceledException) { break; }
            }
            finally
            {
                lock (_stateLock) _activeCycle = null;
            }
        }
    }

    /// <summary>检测间隔（钳制到 ≥10s：防手改 config 写 0/负数导致秒级空转轮询）。</summary>
    private int CheckInterval() => Math.Max(10, _cfg.Load().CheckIntervalSec);

    /// <summary>周期收尾等待；oneShot（单次执行）时跳过等待，直接回到循环顶。</summary>
    private async Task CycleEndAsync(bool oneShot, int seconds, CancellationToken ct)
    {
        if (oneShot) return;
        await WaitAsync(seconds, ct);
    }

    /// <summary>
    /// 已在线时尝试开启移动热点（fire-and-forget）。
    /// 防抖：同一在线周期只尝试一次；失败（含不支持热点的机器）至少间隔 5 分钟才重试。
    /// 开关关闭时不触发；绝不抛出、绝不影响主登录流程。
    /// </summary>
    private void MaybeStartHotspot()
    {
        if (!_allowHotspot) return; // --boot（session 0 / SYSTEM）：WinRT 热点 API 无处落地，跳过
        try
        {
            var cfg = _cfg.Load();
            if (!cfg.HotspotEnabled) return;
            if (_hotspotOkThisPeriod) return;

            long last = Interlocked.Read(ref _lastHotspotAttemptTicks);
            if (last != 0 && DateTime.UtcNow.Ticks - last < TimeSpan.FromMinutes(5).Ticks) return;

            Interlocked.Exchange(ref _lastHotspotAttemptTicks, DateTime.UtcNow.Ticks);

            _ = Task.Run(async () =>
            {
                bool ok = await HotspotManager.EnsureStartedAsync();
                if (ok) _hotspotOkThisPeriod = true;
            });
        }
        catch
        {
            // 热点调度失败时继续网络监控。
        }
    }

    private void SetStatus(string s)
    {
        _currentStatus = s;
        StatusChanged?.Invoke(s);
    }

    /// <summary>
    /// 等待 n 秒或被唤醒（秒级响应）。seconds == Timeout.Infinite 表示无限等待直到触发。
    /// </summary>
    private async Task WaitAsync(int seconds, CancellationToken ct)
    {
        Task wakeTask;
        lock (_stateLock)
        {
            wakeTask = _signal.Task;
            if (wakeTask.IsCompleted)
            {
                _signal = NewSignal(); // 消费掉积压信号，立即返回
                return;
            }
        }

        if (seconds == Timeout.Infinite)
        {
            await wakeTask.WaitAsync(ct);
            ResetSignal(wakeTask);
            return;
        }

        var delay = Task.Delay(TimeSpan.FromSeconds(Math.Max(1, seconds)), ct);
        var done = await Task.WhenAny(wakeTask.WaitAsync(ct), delay);
        if (done != delay)
            ResetSignal(wakeTask);
        // 超时路径不重置信号：若等待期间/循环体执行期间有新触发，下次等待立即返回，事件不丢失
    }

    private void ResetSignal(Task consumed)
    {
        lock (_stateLock)
        {
            if (ReferenceEquals(_signal.Task, consumed))
                _signal = NewSignal();
        }
    }

    // ------------------------------------------------ 释放

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _cts.Cancel(); } catch { }
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
        SystemEvents.PowerModeChanged -= OnPowerMode;

        try { _loop?.Wait(3000); } catch { }
        _auth.Dispose();
        _cts.Dispose();
    }
}
