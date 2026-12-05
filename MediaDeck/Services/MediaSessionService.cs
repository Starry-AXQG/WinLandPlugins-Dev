using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace MediaDeck.Services;

public sealed record MediaInstanceInfo
{
    public required string Id { get; init; }
    public required string SourceAppId { get; init; }
    public required string SourceDisplayName { get; init; }
    public int ProcessId { get; init; }
    public string? ExePath { get; init; }
    public bool HasAppsFolderEntry { get; init; }
    public bool IsFallback { get; init; }
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string Album { get; init; } = "";
    public string? NetEaseSongId { get; init; }
    public string? LocalFilePath { get; init; }
    public IntPtr PotPlayerHwnd { get; init; }
    public bool IsPlaying { get; init; }
    public TimeSpan Position { get; init; }
    public TimeSpan Duration { get; init; }
    public DateTimeOffset TimelineUpdatedAt { get; init; } = DateTimeOffset.UtcNow;
    public byte[]? ThumbnailBytes { get; init; }
    public bool IsCoverPending { get; init; }
    public byte[]? AppIconBytes { get; init; }
    internal GlobalSystemMediaTransportControlsSession? SmtcSession { get; init; }

    public TimeSpan EstimatedPosition
    {
        get
        {
            if (!IsPlaying) return Position;
            var elapsed = DateTimeOffset.UtcNow - TimelineUpdatedAt;
            if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
            var pos = Position + elapsed;
            return Duration > TimeSpan.Zero && pos > Duration ? Duration : pos;
        }
    }
}

/// <summary>
/// 多实例媒体会话服务：
///   1. 与系统媒体管理器同源：通过 Shell AppsFolder 解析 Zen/Firefox 哈希 AUMID、Spotify 等应用名与真图标；
///   2. 胶囊与卡片实例对齐规则：
///      · 队列顺序：最新打开的媒体实例插入队列最前（保持打开先后顺序，播放/暂停不乱序）；
///      · 胶囊展示：优先展示正在播放的活跃实例，同状态下最新打开的实例优先；
///      · 默认展开卡片：若胶囊当前展示的实例未变，保留用户手动切换到的卡片；一旦胶囊展示实例发生变化，自动将默认卡片重置对齐至胶囊当前实例；
///   3. 网易云等非 SMTC 播放器兜底：内置本地播放计时器驱动歌词滚动 + 定向 WM_APPCOMMAND 控制，不误触 QQ 音乐。
/// </summary>
public sealed class MediaSessionService : IDisposable
{
    private static readonly string[] FallbackPlayerProcesses =
    [
        "cloudmusic",
        "QQMusic",
        "KuGou",
        "kwmusic",
        "foobar2000",
    ];

    private sealed class FallbackClock
    {
        public string TrackKey { get; set; } = "";
        public TimeSpan Accumulated { get; set; } = TimeSpan.Zero;
        public DateTimeOffset LastUpdated { get; set; } = DateTimeOffset.UtcNow;
        public bool WasPlaying { get; set; }
    }

    private sealed record SmtcCachedProps(
        string Title,
        string Artist,
        string Album,
        byte[]? Thumb,
        byte[]? SuppressedPrevThumb,
        DateTimeOffset TrackChangedAt);

    private const double SmtcCoverPendingWindowMs = 680.0;

    private readonly AudioDeviceService _audioService;
    private readonly LyricsService _lyricsService;
    private readonly NetEaseElogService _netEaseElog;
    private readonly PotPlayerService _potPlayer;
    private readonly Action<string> _log;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly ConcurrentDictionary<string, ResolvedAppInfo?> _appsFolderCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte[]?> _exeIconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, FallbackClock> _fallbackClocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SmtcCachedProps> _smtcLastGoodProps = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (int Pid, string? ExePath, long CachedAtTicks)> _procLookupCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _smtcErrorLogThrottle = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<GlobalSystemMediaTransportControlsSession, (TypedEventHandler<GlobalSystemMediaTransportControlsSession, MediaPropertiesChangedEventArgs> PropHandler, TypedEventHandler<GlobalSystemMediaTransportControlsSession, PlaybackInfoChangedEventArgs> PlayHandler)> _sessionHandlers = [];
    private int _potSmtcColdStartRetries;
    private int _fastRefreshPending;
    private int _expiryRefreshPending;

    // 按打开新旧排列的稳定实例队列（最新打开在前）与最后活跃播放序号记录
    private readonly List<string> _orderedKeys = [];
    private readonly Dictionary<string, long> _lastActiveSeq = new(StringComparer.OrdinalIgnoreCase);
    private long _activeSeqCounter;

    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private List<MediaInstanceInfo> _instances = [];
    private MediaInstanceInfo? _compactInstance;
    private string? _selectedKey;
    private string? _lastCompactKey;
    private string _lastLoggedSummary = "";
    private bool _disposed;

    public bool EnableFallbackPlayers { get; set; } = true;

    public event Action? SessionsUpdated;

    public IReadOnlyList<MediaInstanceInfo> Instances => _instances;

    public bool HasAnyPlaying => _instances.Any(x => x.IsPlaying);

    public int SelectedIndex
    {
        get
        {
            var list = _instances;
            if (list.Count == 0) return -1;
            if (!string.IsNullOrEmpty(_selectedKey))
            {
                int idx = list.FindIndex(x => string.Equals(x.Id, _selectedKey, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) return idx;
            }
            return 0;
        }
    }

    public MediaInstanceInfo? CurrentInstance
    {
        get
        {
            var list = _instances;
            if (list.Count == 0) return null;
            int idx = SelectedIndex;
            return idx >= 0 && idx < list.Count ? list[idx] : list[0];
        }
    }

    /// <summary>
    /// 胶囊形态展示的实例：
    ///   1. 优先展示正在播放的活跃实例，多个播放中实例优先展示最新打开的；
    ///   2. 全部实例暂停时，优先展示最后一次活跃（播放过）的实例；若均未播放过则展示最新打开的实例。
    /// </summary>
    public MediaInstanceInfo? CompactInstance => _compactInstance;

    public MediaSessionService(AudioDeviceService audioService, LyricsService lyricsService, Action<string> log)
    {
        _audioService = audioService;
        _lyricsService = lyricsService;
        _netEaseElog = new NetEaseElogService(log);
        _netEaseElog.CoverDownloaded += () => RequestFastRefresh(25);
        _potPlayer = new PotPlayerService(log);
        _log = log;
    }

    public async Task InitializeAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.SessionsChanged += (_, _) => _ = RefreshAsync();
            _manager.CurrentSessionChanged += (_, _) => _ = RefreshAsync();
            await RefreshAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log($"初始化 SMTC 会话管理器失败：{ex.Message}");
        }
    }

    public void SwitchInstance(int delta)
    {
        var list = _instances;
        if (list.Count <= 1) return;
        int cur = SelectedIndex;
        int next = (cur + delta % list.Count + list.Count) % list.Count;
        _selectedKey = list[next].Id;
        SessionsUpdated?.Invoke();
    }

    public void SelectInstance(int index)
    {
        var list = _instances;
        if (list.Count == 0) return;
        int clamped = Math.Clamp(index, 0, list.Count - 1);
        _selectedKey = list[clamped].Id;
        SessionsUpdated?.Invoke();
    }

    public async Task RefreshAsync()
    {
        if (_disposed) return;

        await _refreshGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;

            var snapshotMap = new Dictionary<string, MediaInstanceInfo>(StringComparer.OrdinalIgnoreCase);
            var smtcCoveredHints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dupCounter = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            bool sawPotPlayerSmtc = false;

            // 1) 主通道：优先在原始调度上下文中枚举全部 SMTC 会话（确保 Edge/Chrome/Firefox/Zen 的 TryGetMediaPropertiesAsync 稳定返回标题与封面）
            if (_manager is not null)
            {
                var sessions = _manager.GetSessions();
                SyncSmtcSessionSubscriptions(sessions);
                for (int i = 0; i < sessions.Count; i++)
                {
                    var s = sessions[i];
                    try
                    {
                        var appId = s.SourceAppUserModelId ?? $"unknown-{i}";

                        // PotPlayer 会向 SMTC 塞入深灰色默认占位封面，且冷启动首拍早于窗口播放态就绪；
                        // 此处直接屏蔽其 SMTC 会话进入列表，统一交由下方 PotPlayerService 原生多实例通道接管，彻底消除首开「先灰后粉紫」双闪。
                        if (appId.Contains("PotPlayer", StringComparison.OrdinalIgnoreCase))
                        {
                            sawPotPlayerSmtc = true;
                            smtcCoveredHints.Add("PotPlayer");
                            smtcCoveredHints.Add("PotPlayerMini64");
                            smtcCoveredHints.Add("PotPlayerMini");
                            smtcCoveredHints.Add(PolicyConfigInterop.CleanProcessHint(appId));
                            continue;
                        }

                        dupCounter.TryGetValue(appId, out int count);
                        dupCounter[appId] = count + 1;
                        string stableId = count == 0 ? $"smtc:{appId}" : $"smtc:{appId}#{count}";

                        var info = await BuildSmtcInfoAsync(s, stableId, appId);
                        if (info is null) continue;

                        snapshotMap[info.Id] = info;
                        smtcCoveredHints.Add(PolicyConfigInterop.CleanProcessHint(appId));
                        if (!string.IsNullOrWhiteSpace(info.SourceDisplayName))
                        {
                            smtcCoveredHints.Add(info.SourceDisplayName);
                        }
                    }
                    catch (Exception ex)
                    {
                        _log($"读取 SMTC 会话失败：{ex.Message}");
                    }
                }
            }

            // 1.5) PotPlayer 原生多实例 Win32 IPC 通道（置于 SMTC 之后执行，不影响浏览器 SMTC 上下文）
            try
            {
                var potInstances = await _potPlayer.GetActiveInstancesAsync().ConfigureAwait(false);
                if (potInstances.Count > 0)
                {
                    _potSmtcColdStartRetries = 0;
                    foreach (var p in potInstances)
                    {
                        string potId = $"potplayer:{p.Hwnd.ToInt64():X}";
                        snapshotMap[potId] = new MediaInstanceInfo
                        {
                            Id = potId,
                            SourceAppId = "PotPlayerMini64.exe",
                            SourceDisplayName = "PotPlayer",
                            ProcessId = p.ProcessId,
                            ExePath = p.ExePath,
                            PotPlayerHwnd = p.Hwnd,
                            LocalFilePath = p.FullFilePath,
                            Title = p.Title,
                            Artist = p.Artist,
                            Album = p.Album,
                            IsPlaying = p.IsPlaying,
                            Position = p.Position,
                            Duration = p.Duration,
                            TimelineUpdatedAt = DateTimeOffset.UtcNow,
                            ThumbnailBytes = p.ThumbnailBytes,
                            IsCoverPending = p.IsCoverPending,
                            AppIconBytes = p.AppIconBytes,
                        };
                    }
                    smtcCoveredHints.Add("PotPlayer");
                    smtcCoveredHints.Add("PotPlayerMini64");
                    smtcCoveredHints.Add("PotPlayerMini");

                    if (_potPlayer.NeedsFastFollowUp)
                    {
                        RequestFastRefresh(90);
                    }
                }
                else if (_potPlayer.NeedsFastFollowUp)
                {
                    RequestFastRefresh(90);
                }
                else if (sawPotPlayerSmtc && _potSmtcColdStartRetries < 10)
                {
                    _potSmtcColdStartRetries++;
                    RequestFastRefresh(90);
                }
                else if (!sawPotPlayerSmtc)
                {
                    _potSmtcColdStartRetries = 0;
                }
            }
            catch { }

            // 2) 兜底通道：未接入 SMTC 的网易云等播放器（先触发一次后台合成器刷新，保证即使聚光卡未打开也能拿到实时发声态）
            if (EnableFallbackPlayers)
            {
                try
                {
                    var mixerSessions = await _audioService.GetFreshVolumeMixerSessionsAsync().ConfigureAwait(false);
                    foreach (var ms in mixerSessions)
                    {
                        if (!FallbackPlayerProcesses.Contains(ms.ProcessName, StringComparer.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        if (smtcCoveredHints.Contains(ms.ProcessName) || smtcCoveredHints.Contains(ms.DisplayName))
                        {
                            continue;
                        }

                        var fallback = await BuildFallbackInfoAsync(ms).ConfigureAwait(false);
                        if (fallback is not null)
                        {
                            snapshotMap[fallback.Id] = fallback;
                        }
                    }
                }
                catch { }
            }

            // 3) 维护稳定卡片队列 _orderedKeys（仅按打开新旧往前插入，不在播放/暂停时打乱队列顺序）
            _orderedKeys.RemoveAll(k => !snapshotMap.ContainsKey(k));
            foreach (var kv in snapshotMap)
            {
                if (!_orderedKeys.Contains(kv.Key, StringComparer.OrdinalIgnoreCase))
                {
                    _orderedKeys.Insert(0, kv.Key);
                }
            }

            // 清理已消失实例的活跃记录与 SMTC 封面缓存（杜绝浏览器重启后命中旧进程残留封面）
            var staleActiveKeys = _lastActiveSeq.Keys.Where(k => !snapshotMap.ContainsKey(k)).ToList();
            foreach (var sk in staleActiveKeys) _lastActiveSeq.Remove(sk);

            var staleSmtcKeys = _smtcLastGoodProps.Keys.Where(k => !snapshotMap.ContainsKey(k)).ToList();
            foreach (var sk in staleSmtcKeys) _smtcLastGoodProps.TryRemove(sk, out _);

            // 按 _orderedKeys 组装最终队列（最新打开在前）
            var orderedList = new List<MediaInstanceInfo>(_orderedKeys.Count);
            foreach (var key in _orderedKeys)
            {
                if (snapshotMap.TryGetValue(key, out var inst))
                {
                    orderedList.Add(inst);
                }
            }

            // 从旧到新刷新正在播放实例的活跃序号（同拍都在播放时，最新打开的实例获得更大序号；先后暂停时，最后仍在播放的实例获得最大序号）
            for (int i = orderedList.Count - 1; i >= 0; i--)
            {
                if (orderedList[i].IsPlaying)
                {
                    _lastActiveSeq[orderedList[i].Id] = ++_activeSeqCounter;
                }
            }

            // 计算当前胶囊展示实例：
            //   1) 正在播放的实例优先（多个播放中取最新打开的，即 orderedList 中排最前的播放实例）；
            //   2) 全部暂停时取最后一次活跃（_lastActiveSeq 最大）的实例；若均未活跃过则取最新打开的 orderedList[0]。
            MediaInstanceInfo? resolvedCompact = null;
            if (orderedList.Count > 0)
            {
                resolvedCompact = orderedList.FirstOrDefault(x => x.IsPlaying);
                if (resolvedCompact is null)
                {
                    long bestSeq = 0;
                    foreach (var item in orderedList)
                    {
                        if (_lastActiveSeq.TryGetValue(item.Id, out long seq) && seq > bestSeq)
                        {
                            bestSeq = seq;
                            resolvedCompact = item;
                        }
                    }
                    resolvedCompact ??= orderedList[0];
                }
            }

            _instances = orderedList;
            _compactInstance = resolvedCompact;

            // 若胶囊展示实例发生变化，自动将默认展开卡片重置为胶囊当前展示的媒体实例；
            // 若胶囊展示实例未变化，保留用户手动切换到的卡片（原选中卡片已关闭时回退到胶囊实例）。
            var newCompactKey = resolvedCompact?.Id;
            bool compactChanged = !string.Equals(_lastCompactKey, newCompactKey, StringComparison.OrdinalIgnoreCase);
            _lastCompactKey = newCompactKey;

            if (orderedList.Count == 0)
            {
                _selectedKey = null;
            }
            else if (compactChanged && !string.IsNullOrEmpty(newCompactKey))
            {
                _selectedKey = newCompactKey;
            }
            else if (string.IsNullOrEmpty(_selectedKey) ||
                     !orderedList.Any(x => string.Equals(x.Id, _selectedKey, StringComparison.OrdinalIgnoreCase)))
            {
                _selectedKey = newCompactKey ?? orderedList[0].Id;
            }

            var summary = string.Join(" | ", orderedList.Select(x => $"{x.SourceDisplayName}:{(x.IsPlaying ? "▶" : "⏸")}"));
            if (!string.Equals(summary, _lastLoggedSummary, StringComparison.Ordinal))
            {
                _lastLoggedSummary = summary;
                _log($"媒体实例更新（{orderedList.Count} 个）：{(string.IsNullOrEmpty(summary) ? "无" : summary)}");
            }

            SessionsUpdated?.Invoke();
        }
        catch (Exception ex)
        {
            _log($"刷新媒体会话失败：{ex.Message}");
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public MediaInstanceInfo? GetInstanceById(string? instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) return CurrentInstance;
        return _instances.FirstOrDefault(x => string.Equals(x.Id, instanceId, StringComparison.OrdinalIgnoreCase));
    }

    public async Task TogglePlayPauseAsync(string? instanceId = null)
    {
        var cur = GetInstanceById(instanceId);
        if (cur is null) return;

        if (cur.PotPlayerHwnd != IntPtr.Zero)
        {
            PotPlayerService.TogglePlayPause(cur.PotPlayerHwnd);
            await Task.Delay(120).ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);
            return;
        }

        if (cur.SmtcSession is not null)
        {
            try
            {
                await cur.SmtcSession.TryTogglePlayPauseAsync();
                await Task.Delay(120).ConfigureAwait(false);
                await RefreshAsync().ConfigureAwait(false);
                return;
            }
            catch { }
        }

        // 兜底实例（如网易云）：避免发送未处理的 WM_APPCOMMAND 被 DefWindowProc 转发给系统 SMTC 唤醒 QQ 音乐
        if (cur.IsFallback)
        {
            if (cur.SourceAppId.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase))
            {
                _netEaseElog.NotifyOptimisticTogglePlayPause();
            }
            PolicyConfigInterop.ControlFallbackPlayer(cur.SourceAppId, cur.ProcessId, PolicyConfigInterop.APPCOMMAND_MEDIA_PLAY_PAUSE);
            await RefreshAsync().ConfigureAwait(false);
            await Task.Delay(260).ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);
        }
    }

    public async Task NextAsync(string? instanceId = null)
    {
        var cur = GetInstanceById(instanceId);
        if (cur is null) return;

        if (cur.PotPlayerHwnd != IntPtr.Zero)
        {
            PotPlayerService.Next(cur.PotPlayerHwnd);
            await Task.Delay(180).ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);
            return;
        }

        if (cur.SmtcSession is not null)
        {
            try
            {
                await cur.SmtcSession.TrySkipNextAsync();
                await Task.Delay(150).ConfigureAwait(false);
                await RefreshAsync().ConfigureAwait(false);
                return;
            }
            catch { }
        }

        if (cur.IsFallback)
        {
            PolicyConfigInterop.ControlFallbackPlayer(cur.SourceAppId, cur.ProcessId, PolicyConfigInterop.APPCOMMAND_MEDIA_NEXTTRACK);
            await Task.Delay(250).ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);
        }
    }

    public async Task PreviousAsync(string? instanceId = null)
    {
        var cur = GetInstanceById(instanceId);
        if (cur is null) return;

        if (cur.PotPlayerHwnd != IntPtr.Zero)
        {
            PotPlayerService.Previous(cur.PotPlayerHwnd);
            await Task.Delay(180).ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);
            return;
        }

        if (cur.SmtcSession is not null)
        {
            try
            {
                await cur.SmtcSession.TrySkipPreviousAsync();
                await Task.Delay(150).ConfigureAwait(false);
                await RefreshAsync().ConfigureAwait(false);
                return;
            }
            catch { }
        }

        if (cur.IsFallback)
        {
            PolicyConfigInterop.ControlFallbackPlayer(cur.SourceAppId, cur.ProcessId, PolicyConfigInterop.APPCOMMAND_MEDIA_PREVIOUSTRACK);
            await Task.Delay(250).ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);
        }
    }

    /// <summary>跳转进度。返回 true 表示播放器原生支持 Seek；返回 false 表示仅校准了本地歌词进度（如网易云兜底）。</summary>
    public async Task<bool> SeekAsync(TimeSpan target, string? instanceId = null)
    {
        var cur = GetInstanceById(instanceId);
        if (cur is null || cur.Duration <= TimeSpan.Zero) return true;

        var clamped = TimeSpan.FromTicks(Math.Clamp(target.Ticks, 0, cur.Duration.Ticks));
        if (cur.PotPlayerHwnd != IntPtr.Zero)
        {
            PotPlayerService.Seek(cur.PotPlayerHwnd, clamped);
            await Task.Delay(100).ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);
            return true;
        }

        if (cur.SmtcSession is not null)
        {
            try
            {
                await cur.SmtcSession.TryChangePlaybackPositionAsync(clamped.Ticks);
                await Task.Delay(100).ConfigureAwait(false);
                await RefreshAsync().ConfigureAwait(false);
                return true;
            }
            catch { return true; }
        }

        if (cur.IsFallback)
        {
            if (cur.SourceAppId.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase))
            {
                _netEaseElog.CalibratePosition(clamped);
            }
            if (_fallbackClocks.TryGetValue(cur.Id, out var clock))
            {
                clock.Accumulated = clamped;
                clock.LastUpdated = DateTimeOffset.UtcNow;
            }
            await RefreshAsync().ConfigureAwait(false);
            return false;
        }
        return true;
    }

    /// <summary>
    /// 分实例定时暂停到期执行：
    ///   - 若目标实例正在播放，则暂停该实例，返回 (Paused: true, DisplayName)；
    ///   - 若目标实例当前未在播放，则按约定触发该实例播放，返回 (Paused: false, DisplayName)；
    ///   - 若目标实例已退出，则返回 (Paused: true, DisplayName: "") 不误触其他播放器。
    /// </summary>
    public async Task<(bool Paused, string DisplayName)> ExecuteSleepTimerActionAsync(string instanceId)
    {
        var target = _instances.FirstOrDefault(x => string.Equals(x.Id, instanceId, StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            return (true, "");
        }

        if (target.IsPlaying)
        {
            if (target.PotPlayerHwnd != IntPtr.Zero)
            {
                PotPlayerService.Pause(target.PotPlayerHwnd);
            }
            else if (target.SmtcSession is not null)
            {
                try { await target.SmtcSession.TryPauseAsync(); } catch { }
            }
            else if (target.IsFallback)
            {
                if (target.SourceAppId.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase))
                {
                    _netEaseElog.NotifyOptimisticTogglePlayPause();
                }
                PolicyConfigInterop.ControlFallbackPlayer(target.SourceAppId, target.ProcessId, PolicyConfigInterop.APPCOMMAND_MEDIA_PLAY_PAUSE);
            }
            await Task.Delay(180).ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);
            return (true, target.SourceDisplayName);
        }

        // 目标实例未在播放：触发该实例播放
        if (target.PotPlayerHwnd != IntPtr.Zero)
        {
            PotPlayerService.Play(target.PotPlayerHwnd);
        }
        else if (target.SmtcSession is not null)
        {
            try { await target.SmtcSession.TryPlayAsync(); } catch { }
        }
        else if (target.IsFallback)
        {
            if (target.SourceAppId.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase))
            {
                _netEaseElog.NotifyOptimisticTogglePlayPause();
            }
            PolicyConfigInterop.ControlFallbackPlayer(target.SourceAppId, target.ProcessId, PolicyConfigInterop.APPCOMMAND_MEDIA_PLAY_PAUSE);
        }

        await Task.Delay(180).ConfigureAwait(false);
        await RefreshAsync().ConfigureAwait(false);
        return (false, target.SourceDisplayName);
    }

    public bool ActivateCurrentSourceWindow(string? instanceId = null)
    {
        var cur = GetInstanceById(instanceId);
        if (cur is null) return false;
        if (cur.PotPlayerHwnd != IntPtr.Zero)
        {
            return PolicyConfigInterop.ActivateWindowHandle(cur.PotPlayerHwnd);
        }
        return PolicyConfigInterop.ActivateWindowByProcessIdOrName(
            cur.ProcessId,
            cur.SourceAppId,
            cur.SourceDisplayName,
            cur.ExePath,
            cur.HasAppsFolderEntry);
    }

    public bool MinimizeCurrentSourceWindow(string? instanceId = null)
    {
        var cur = GetInstanceById(instanceId);
        if (cur is null) return false;
        if (cur.PotPlayerHwnd != IntPtr.Zero)
        {
            return PolicyConfigInterop.MinimizeWindowHandle(cur.PotPlayerHwnd);
        }
        return PolicyConfigInterop.MinimizeWindowByProcessIdOrName(
            cur.ProcessId,
            cur.SourceAppId,
            cur.SourceDisplayName);
    }

    private async Task<MediaInstanceInfo?> BuildSmtcInfoAsync(
        GlobalSystemMediaTransportControlsSession session,
        string stableId,
        string appId)
    {
        GlobalSystemMediaTransportControlsSessionMediaProperties? props = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                props = await session.TryGetMediaPropertiesAsync();
                if (props is not null && !string.IsNullOrWhiteSpace(props.Title))
                    break;
            }
            catch (Exception ex)
            {
                if (attempt == 1)
                {
                    var now = DateTimeOffset.UtcNow;
                    if (!_smtcErrorLogThrottle.TryGetValue(appId, out var lastLog) || (now - lastLog).TotalSeconds > 30)
                    {
                        _smtcErrorLogThrottle[appId] = now;
                        _log($"SMTC TryGetMediaPropertiesAsync 失败 ({appId})：{ex.GetType().Name} 0x{ex.HResult:X8} {ex.Message}");
                    }
                }
            }
            if (attempt == 0) await Task.Delay(40);
        }

        var playback = session.GetPlaybackInfo();
        var timeline = session.GetTimelineProperties();

        var status = playback?.PlaybackStatus ?? GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed;
        var title = props?.Title?.Trim() ?? "";
        var artist = props?.Artist?.Trim() ?? "";
        var album = props?.AlbumTitle?.Trim() ?? "";

        // 仅当会话已关闭且无任何信息时跳过；Paused 的 Spotify 等有效会话一律保留！
        if (status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed &&
            string.IsNullOrWhiteSpace(title))
        {
            _smtcLastGoodProps.TryRemove(stableId, out _);
            return null;
        }

        // 1) 通过 Windows Shell AppsFolder 解析真实应用名与图标（完美支持 Zen/Firefox 哈希 AUMID 和 Spotify Store 版）
        var resolved = await GetOrResolveAppsFolderAsync(appId).ConfigureAwait(false);

        byte[]? freshThumbBytes = null;
        if (props?.Thumbnail is not null)
        {
            try
            {
                using var stream = await props.Thumbnail.OpenReadAsync();
                if (stream.Size > 0 && stream.Size < 8 * 1024 * 1024)
                {
                    var buf = new byte[stream.Size];
                    await stream.ReadAsync(buf.AsBuffer(), (uint)buf.Length, InputStreamOptions.None);
                    freshThumbBytes = buf;
                }
            }
            catch { }
        }

        byte[]? thumbBytes = freshThumbBytes;
        bool isCoverPending = false;
        _smtcLastGoodProps.TryGetValue(stableId, out var prevCached);

        if (!string.IsNullOrWhiteSpace(title))
        {
            bool sameTrack = prevCached is not null &&
                             string.Equals(prevCached.Title, title, StringComparison.Ordinal) &&
                             string.Equals(prevCached.Artist, artist, StringComparison.Ordinal) &&
                             string.Equals(prevCached.Album, album, StringComparison.Ordinal);

            DateTimeOffset trackChangedAt = sameTrack
                ? prevCached!.TrackChangedAt
                : DateTimeOffset.UtcNow;
            byte[]? suppressedPrev = sameTrack
                ? prevCached!.SuppressedPrevThumb
                : (prevCached?.Thumb ?? prevCached?.SuppressedPrevThumb);

            if (!sameTrack)
            {
                // 曲目刚发生切换：若首拍尚未拿到新封面，安排快速追帧捕获异步写入的新缩略图
                if (thumbBytes is null)
                {
                    RequestFastRefresh(200);
                }
            }

            bool sameNonEmptyAlbum = !string.IsNullOrWhiteSpace(album) &&
                                     prevCached is not null &&
                                     string.Equals(prevCached.Album, album, StringComparison.Ordinal);

            // 防串台保护：浏览器（无专辑名或专辑改变）切歌后的前 1.2s 内，若 SMTC 仍返回上一首完全相同的封面字节，判定为旧封面残留并暂予屏蔽
            if (thumbBytes is not null &&
                suppressedPrev is not null &&
                !sameNonEmptyAlbum &&
                (DateTimeOffset.UtcNow - trackChangedAt).TotalMilliseconds < 1200 &&
                thumbBytes.AsSpan().SequenceEqual(suppressedPrev))
            {
                thumbBytes = null;
                RequestFastRefresh(220);
            }
            else if (thumbBytes is not null &&
                     prevCached?.Thumb is not null &&
                     thumbBytes.AsSpan().SequenceEqual(prevCached.Thumb))
            {
                // 字节内容完全一致时复用旧 byte[] 引用，让 UI 侧 ReferenceEquals 零开销命中，同时不阻碍后续真封面到达时自动更新
                thumbBytes = prevCached.Thumb;
            }
            else if (thumbBytes is not null)
            {
                // 已拿到全新封面字节，解除上一首残留屏蔽参考
                suppressedPrev = null;
            }

            if (thumbBytes is null)
            {
                double sinceChangeMs = (DateTimeOffset.UtcNow - trackChangedAt).TotalMilliseconds;
                if (sinceChangeMs < SmtcCoverPendingWindowMs)
                {
                    isCoverPending = true;
                    int remainMs = Math.Max(80, (int)Math.Ceiling(SmtcCoverPendingWindowMs - sinceChangeMs) + 35);
                    SchedulePendingWindowExpiry(remainMs);
                }
            }

            _smtcLastGoodProps[stableId] = new SmtcCachedProps(
                Title: title,
                Artist: artist,
                Album: album,
                Thumb: thumbBytes,
                SuppressedPrevThumb: suppressedPrev,
                TrackChangedAt: trackChangedAt);
        }
        else if (prevCached is not null)
        {
            // 浏览器 SMTC 偶发瞬态空标题 RPC 抖动时，仅回退保留最近一次有效信息
            title = prevCached.Title;
            artist = prevCached.Artist;
            album = prevCached.Album;
            if (thumbBytes is not null &&
                prevCached.Thumb is not null &&
                thumbBytes.AsSpan().SequenceEqual(prevCached.Thumb))
            {
                thumbBytes = prevCached.Thumb;
            }
            thumbBytes ??= prevCached.Thumb;
        }

        var hint = PolicyConfigInterop.CleanProcessHint(appId);
        string displayName = !string.IsNullOrWhiteSpace(resolved?.DisplayName)
            ? resolved.DisplayName
            : FriendlyAppName(hint);

        int pid = 0;
        string? exePath = null;
        TryFindProcessInfo(hint, displayName, out pid, out exePath);

        byte[]? iconBytes = resolved?.IconPngBytes;
        if (iconBytes is null && !string.IsNullOrWhiteSpace(exePath))
        {
            iconBytes = await GetOrLoadExeIconAsync(hint, exePath).ConfigureAwait(false);
        }

        return new MediaInstanceInfo
        {
            Id = stableId,
            SourceAppId = appId,
            SourceDisplayName = displayName,
            ProcessId = pid,
            ExePath = exePath,
            HasAppsFolderEntry = resolved is not null,
            IsFallback = false,
            Title = string.IsNullOrWhiteSpace(title) ? displayName : title,
            Artist = artist,
            Album = album,
            IsPlaying = status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
            Position = timeline?.Position ?? TimeSpan.Zero,
            Duration = timeline?.EndTime ?? TimeSpan.Zero,
            TimelineUpdatedAt = timeline?.LastUpdatedTime ?? DateTimeOffset.UtcNow,
            ThumbnailBytes = thumbBytes,
            IsCoverPending = thumbBytes is null && isCoverPending,
            AppIconBytes = iconBytes,
            SmtcSession = session,
        };
    }

    private async Task<MediaInstanceInfo?> BuildFallbackInfoAsync(MixerSessionInfo ms)
    {
        IntPtr hwnd = PolicyConfigInterop.FindMainWindowForProcessGroup(ms.ProcessId, ms.ProcessName);
        string rawTitle = hwnd != IntPtr.Zero ? PolicyConfigInterop.GetWindowTitle(hwnd) : "";

        string? exePath = PolicyConfigInterop.TryGetProcessImagePath(ms.ProcessId);

        var iconBytes = ms.AppIconBytes ?? await GetOrLoadExeIconAsync(ms.ProcessName, exePath).ConfigureAwait(false);
        string id = $"fallback:{ms.ProcessName}";

        // 1) 网易云音乐专属 elog + playingList 深度解析（支持精准播放/暂停状态、真实封面、真实时长与 Seek 同步）
        if (ms.ProcessName.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase))
        {
            var elogSnap = await _netEaseElog.PollSnapshotAsync(ms.IsActive, ms.IsGeneratingSound, rawTitle).ConfigureAwait(false);
            if (elogSnap is not null)
            {
                return new MediaInstanceInfo
                {
                    Id = id,
                    SourceAppId = ms.ProcessName,
                    SourceDisplayName = ms.DisplayName,
                    ProcessId = ms.ProcessId,
                    ExePath = exePath,
                    HasAppsFolderEntry = false,
                    IsFallback = true,
                    NetEaseSongId = elogSnap.SongId,
                    Title = elogSnap.Title,
                    Artist = elogSnap.Artist,
                    Album = elogSnap.Album,
                    IsPlaying = elogSnap.IsPlaying,
                    Position = elogSnap.Position,
                    Duration = elogSnap.Duration,
                    TimelineUpdatedAt = elogSnap.UpdatedAt,
                    ThumbnailBytes = elogSnap.CoverBytes,
                    IsCoverPending = elogSnap.IsCoverPending,
                    AppIconBytes = iconBytes,
                };
            }
        }

        if (string.IsNullOrWhiteSpace(rawTitle)) return null;

        string title = rawTitle;
        string artist = "";
        var parts = rawTitle.Split(" - ", StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            title = parts[0].Trim();
            artist = parts[1].Trim();
        }

        string trackKey = $"{title}||{artist}";
        var now = DateTimeOffset.UtcNow;
        bool isPlayingNow = ms.IsGeneratingSound || ms.IsActive;

        var clock = _fallbackClocks.GetOrAdd(id, _ => new FallbackClock { TrackKey = trackKey, LastUpdated = now });
        if (!string.Equals(clock.TrackKey, trackKey, StringComparison.OrdinalIgnoreCase))
        {
            clock.TrackKey = trackKey;
            clock.Accumulated = TimeSpan.Zero;
            clock.LastUpdated = now;
        }
        else if (clock.WasPlaying)
        {
            var delta = now - clock.LastUpdated;
            if (delta > TimeSpan.Zero && delta < TimeSpan.FromSeconds(15))
            {
                clock.Accumulated += delta;
            }
            clock.LastUpdated = now;
        }
        else
        {
            clock.LastUpdated = now;
        }
        clock.WasPlaying = isPlayingNow;

        TimeSpan duration = TimeSpan.Zero;
        if (_lyricsService.TryGetCachedDuration(title, artist, out var cachedDur))
        {
            duration = cachedDur;
            if (clock.Accumulated > duration) clock.Accumulated = duration;
        }

        return new MediaInstanceInfo
        {
            Id = id,
            SourceAppId = ms.ProcessName,
            SourceDisplayName = ms.DisplayName,
            ProcessId = ms.ProcessId,
            ExePath = exePath,
            HasAppsFolderEntry = false,
            IsFallback = true,
            Title = title,
            Artist = artist,
            IsPlaying = isPlayingNow,
            Position = clock.Accumulated,
            Duration = duration,
            TimelineUpdatedAt = now,
            AppIconBytes = iconBytes,
        };
    }

    private void SyncSmtcSessionSubscriptions(IReadOnlyList<GlobalSystemMediaTransportControlsSession> currentSessions)
    {
        var activeSet = new HashSet<GlobalSystemMediaTransportControlsSession>(currentSessions);

        var removed = _sessionHandlers.Keys.Where(s => !activeSet.Contains(s)).ToList();
        foreach (var oldSession in removed)
        {
            if (_sessionHandlers.Remove(oldSession, out var oldPair))
            {
                try { oldSession.MediaPropertiesChanged -= oldPair.PropHandler; } catch { }
                try { oldSession.PlaybackInfoChanged -= oldPair.PlayHandler; } catch { }
            }
        }

        foreach (var s in currentSessions)
        {
            if (_sessionHandlers.ContainsKey(s)) continue;
            TypedEventHandler<GlobalSystemMediaTransportControlsSession, MediaPropertiesChangedEventArgs> propHandler =
                (_, _) =>
                {
                    _potSmtcColdStartRetries = 0;
                    RequestFastRefresh(65);
                };
            TypedEventHandler<GlobalSystemMediaTransportControlsSession, PlaybackInfoChangedEventArgs> playHandler =
                (_, _) =>
                {
                    _potSmtcColdStartRetries = 0;
                    RequestFastRefresh(65);
                };
            try
            {
                s.MediaPropertiesChanged += propHandler;
                s.PlaybackInfoChanged += playHandler;
                _sessionHandlers[s] = (propHandler, playHandler);
            }
            catch { }
        }
    }

    private void RequestFastRefresh(int delayMs)
    {
        if (_disposed) return;
        if (Interlocked.CompareExchange(ref _fastRefreshPending, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(Math.Max(15, delayMs)).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Exchange(ref _fastRefreshPending, 0);
            }
            if (!_disposed)
            {
                await RefreshAsync().ConfigureAwait(false);
            }
        });
    }

    private void SchedulePendingWindowExpiry(int delayMs)
    {
        if (_disposed) return;
        if (Interlocked.CompareExchange(ref _expiryRefreshPending, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(Math.Max(60, delayMs)).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Exchange(ref _expiryRefreshPending, 0);
            }
            if (!_disposed)
            {
                await RefreshAsync().ConfigureAwait(false);
            }
        });
    }

    private async Task<ResolvedAppInfo?> GetOrResolveAppsFolderAsync(string aumid)
    {
        if (_appsFolderCache.TryGetValue(aumid, out var cached)) return cached;
        var resolved = await PolicyConfigInterop.ResolveFromAppsFolderAsync(aumid).ConfigureAwait(false);
        _appsFolderCache[aumid] = resolved;
        return resolved;
    }

    private async Task<byte[]?> GetOrLoadExeIconAsync(string key, string? exePath)
    {
        if (_exeIconCache.TryGetValue(key, out var cached)) return cached;
        var bytes = await PolicyConfigInterop.ExtractExeIconPngAsync(exePath).ConfigureAwait(false);
        _exeIconCache[key] = bytes;
        return bytes;
    }

    private void TryFindProcessInfo(string hint, string displayName, out int pid, out string? exePath)
    {
        string cacheKey = $"{hint}||{displayName}";
        long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        if (_procLookupCache.TryGetValue(cacheKey, out var cached) &&
            cached.Pid > 0 &&
            (nowTicks - cached.CachedAtTicks) < TimeSpan.FromSeconds(15).Ticks)
        {
            var alivePath = PolicyConfigInterop.TryGetProcessImagePath(cached.Pid);
            if (!string.IsNullOrWhiteSpace(alivePath))
            {
                pid = cached.Pid;
                exePath = cached.ExePath ?? alivePath;
                return;
            }
        }

        pid = 0;
        exePath = null;

        var names = new List<string> { hint };
        var low = displayName.ToLowerInvariant();
        if (low.Contains("zen")) names.Add("zen");
        if (low.Contains("firefox")) names.Add("firefox");
        if (low.Contains("spotify")) names.Add("Spotify");
        if (low.Contains("edge")) names.Add("msedge");
        if (low.Contains("chrome")) names.Add("chrome");

        foreach (var n in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(n)) continue;
            try
            {
                var procs = Process.GetProcessesByName(n);
                foreach (var p in procs)
                {
                    try
                    {
                        if (pid == 0) pid = p.Id;
                        exePath ??= PolicyConfigInterop.TryGetProcessImagePath(p.Id);
                        if (pid != 0 && exePath is not null) break;
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
                if (pid != 0)
                {
                    _procLookupCache[cacheKey] = (pid, exePath, nowTicks);
                    return;
                }
            }
            catch { }
        }
    }

    private static string FriendlyAppName(string hint) => hint.ToLowerInvariant() switch
    {
        "cloudmusic" => "网易云音乐",
        "qqmusic" => "QQ音乐",
        "kugou" => "酷狗音乐",
        "kwmusic" => "酷我音乐",
        "spotify" => "Spotify",
        "msedge" => "Microsoft Edge",
        "chrome" => "Chrome",
        "firefox" => "Firefox",
        "zen" => "Zen Browser",
        "potplayermini64" or "potplayermini" => "PotPlayer",
        "music.ui" or "microsoft.zunemusic" => "媒体播放器",
        "applemusic" => "Apple Music",
        _ => string.IsNullOrWhiteSpace(hint) ? "媒体" : hint,
    };

    public void Dispose()
    {
        _disposed = true;
        foreach (var kv in _sessionHandlers)
        {
            try { kv.Key.MediaPropertiesChanged -= kv.Value.PropHandler; } catch { }
            try { kv.Key.PlaybackInfoChanged -= kv.Value.PlayHandler; } catch { }
        }
        _sessionHandlers.Clear();
        _potPlayer.Dispose();
        _netEaseElog.Dispose();
        _refreshGate.Dispose();
    }
}
