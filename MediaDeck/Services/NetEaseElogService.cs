using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaDeck.Services;

public sealed record NetEaseTrackSnapshot(
    string SongId,
    string Title,
    string Artist,
    string Album,
    bool IsPlaying,
    TimeSpan Position,
    TimeSpan Duration,
    DateTimeOffset UpdatedAt,
    string? CoverUrl,
    byte[]? CoverBytes,
    bool IsCoverPending);

/// <summary>
/// 网易云音乐 3.x 深度状态追踪服务（移植自 MIT 开源方案 netease-cloudmusic-detector）：
///   - 自动发现桌面版与 Microsoft Store (MSIX) 版的 cloudmusic.elog 及 webdata\file\playingList；
///   - 实时解码 cloudmusic.elog 中的播放事件流：
///     · checkPlayPrivilege / playOneTrackInPlayingList → 歌曲 ID、歌名、歌手、专辑、时长、封面 URL
///     · native播放资源load完成 → 真实出声锚点
///     · setPlayingPosition → 用户在网易云内拖动进度条的真实秒数
///     · native播放state → 1=正在播放，2=已暂停
///   - 自动下载并缓存专辑封面字节流，供灵动岛卡片直接展示。
/// </summary>
public sealed partial class NetEaseElogService : IDisposable
{
    private const int MaxInitialTailBytes = 1536 * 1024; // 首次启动读取末尾 1.5MB
    private const int MaxCarryBytes = 512 * 1024;

    private static readonly byte[] DecodeTable = BuildDecodeTable();
    private static readonly byte EncodedNewline = FindEncodedByte((byte)'\n');

    [GeneratedRegex(@"^\[(\d+):(\d+):(\d{4}/\d{6}):(\d+):([A-Z]+):([\w.\-]+)\((\d+)\)\](?:\s+\[(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\])?")]
    private static partial Regex HeaderRegex();

    [GeneratedRegex(@"""setPlayingPosition""\s*,\s*(-?\d+(?:\.\d+)?)")]
    private static partial Regex SetPositionRegex();

    [GeneratedRegex(@"""native[^""]*state""\s*,\s*(\d+)")]
    private static partial Regex NativeStateRegex();

    private sealed record TrackMeta(
        string SongId,
        string Title,
        string Artist,
        string Album,
        TimeSpan Duration,
        string? CoverUrl);

    private readonly Action<string> _log;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, byte[]?> _coverCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<byte[]?>> _coverTasks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _coverFailCooldown = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TrackMeta> _playingListMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _playingListOrder = [];

    /// <summary>当前曲目封面异步下载完成时触发，供上层立即刷新 UI 而无需苦等轮询。</summary>
    public event Action? CoverDownloaded;

    private string? _elogPath;
    private string? _playingListPath;
    private DateTime _playingListLastWrite = DateTime.MinValue;
    private long _offset;
    private byte[] _carry = [];
    private bool _bootstrapped;

    // 播放状态机（以 elog 明确状态为准；仅在尚未读到任何明确状态事件时用持续发声做只读兜底）
    private string _songId = "";
    private TrackMeta? _track;
    private bool _isPlaying;
    private bool _hasExplicitState;
    private bool? _optimisticIsPlaying;
    private DateTimeOffset _optimisticUntilUtc = DateTimeOffset.MinValue;
    private DateTimeOffset? _continuousSoundSinceUtc;
    private double _pausedPositionSec;
    private DateTimeOffset _playingAnchorUtc = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastEventUtc = DateTimeOffset.UtcNow;

    public NetEaseElogService(Action<string> log)
    {
        _log = log;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
    }

    private static byte[] BuildDecodeTable()
    {
        var table = new byte[256];
        for (int b = 0; b < 256; b++)
        {
            int high = b >> 4;
            int low = b & 0x0f;
            int hex = (high ^ ((low + 8) % 16)) % 16;
            table[b] = (byte)((hex * 16 + (b >> 6) * 4 + ((~high) & 3)) & 0xff);
        }
        return table;
    }

    private static byte FindEncodedByte(byte plain)
    {
        for (int b = 0; b < 256; b++)
        {
            if (DecodeTable[b] == plain) return (byte)b;
        }
        return 0x91;
    }

    /// <summary>轮询增量日志并返回当前网易云快照（新歌封面未命中缓存时短等最多 120ms，超时则标记 IsCoverPending 并在下载完成瞬间回调）。</summary>
    public async Task<NetEaseTrackSnapshot?> PollSnapshotAsync(
        bool audioSessionActive,
        bool audioSessionGeneratingSound,
        string? windowTitleFallback)
    {
        EnsurePaths();
        RefreshPlayingListIfNeeded();

        if (!string.IsNullOrEmpty(_elogPath) && File.Exists(_elogPath))
        {
            PollElogFile(_elogPath);
        }

        // 若日志里只有 songId 但缺歌名/封面，从 playingList 补齐
        if (!string.IsNullOrEmpty(_songId) &&
            (_track is null || string.IsNullOrWhiteSpace(_track.Title) || string.IsNullOrWhiteSpace(_track.CoverUrl)) &&
            _playingListMap.TryGetValue(_songId, out var fromList))
        {
            _track = fromList;
        }

        // 若窗口标题切到了新歌但 elog 尚未刷出，用窗口标题在 playingList 中匹配
        if (!string.IsNullOrWhiteSpace(windowTitleFallback))
        {
            var parts = windowTitleFallback.Split(" - ", StringSplitOptions.RemoveEmptyEntries);
            var winTitle = parts.Length > 0 ? parts[0].Trim() : windowTitleFallback.Trim();
            if (!string.IsNullOrWhiteSpace(winTitle) &&
                (_track is null || !winTitle.Contains(_track.Title, StringComparison.OrdinalIgnoreCase)))
            {
                var matched = _playingListMap.Values.FirstOrDefault(m =>
                    !string.IsNullOrWhiteSpace(m.Title) &&
                    (string.Equals(m.Title, winTitle, StringComparison.OrdinalIgnoreCase) ||
                     winTitle.StartsWith(m.Title, StringComparison.OrdinalIgnoreCase)));
                if (matched is not null && !string.Equals(matched.SongId, _songId, StringComparison.OrdinalIgnoreCase))
                {
                    _songId = matched.SongId;
                    _track = matched;
                    _pausedPositionSec = 0;
                    _playingAnchorUtc = DateTimeOffset.UtcNow;
                }
            }
        }

        if (_track is null && string.IsNullOrWhiteSpace(windowTitleFallback))
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;

        // 跟踪音频会话连续发声时长（仅在会话 Active 且有实际峰值时计时，一旦中断立即归零）
        if (audioSessionActive && audioSessionGeneratingSound)
        {
            _continuousSoundSinceUtc ??= now;
        }
        else
        {
            _continuousSoundSinceUtc = null;
        }

        // 播放态判定：
        // 1) 若用户在灵动岛刚刚点击过播放/暂停且处于短暂乐观窗口内（尚未被新 elog 事件覆盖），显示乐观态；
        // 2) 若 elog 已读到明确的播放/暂停事件（_hasExplicitState），严格以 elog 为准，绝不用音频峰值推翻它；
        // 3) 仅当尚未读到任何明确状态事件（如刚启动日志无记录）时，才在连续发声 ≥ 2.5s 时临时返回播放态，且不写回 _isPlaying。
        bool isPlaying;
        if (_optimisticIsPlaying.HasValue && now < _optimisticUntilUtc)
        {
            isPlaying = _optimisticIsPlaying.Value;
        }
        else
        {
            _optimisticIsPlaying = null;
            if (_hasExplicitState)
            {
                isPlaying = _isPlaying;
            }
            else
            {
                isPlaying = _continuousSoundSinceUtc.HasValue &&
                            (now - _continuousSoundSinceUtc.Value).TotalSeconds >= 2.5;
            }
        }

        double posSec;
        if (isPlaying)
        {
            var anchor = !_hasExplicitState && _continuousSoundSinceUtc.HasValue
                ? _continuousSoundSinceUtc.Value - TimeSpan.FromSeconds(_pausedPositionSec)
                : _playingAnchorUtc;
            posSec = Math.Max(0, (now - anchor).TotalSeconds);
        }
        else
        {
            posSec = Math.Max(0, _pausedPositionSec);
        }

        TimeSpan duration = _track?.Duration ?? TimeSpan.Zero;
        if (duration > TimeSpan.Zero && posSec > duration.TotalSeconds)
        {
            posSec = duration.TotalSeconds;
        }

        string title = _track?.Title ?? "";
        string artist = _track?.Artist ?? "";
        if (string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(windowTitleFallback))
        {
            var parts = windowTitleFallback.Split(" - ", StringSplitOptions.RemoveEmptyEntries);
            title = parts[0].Trim();
            if (parts.Length >= 2) artist = parts[1].Trim();
        }

        if (string.IsNullOrWhiteSpace(title)) return null;

        byte[]? coverBytes = null;
        bool isCoverPending = false;
        var coverUrl = _track?.CoverUrl;
        if (!string.IsNullOrEmpty(_songId))
        {
            PrefetchAdjacentCovers(_songId);
        }

        if (!string.IsNullOrWhiteSpace(coverUrl))
        {
            if (!_coverCache.TryGetValue(coverUrl, out coverBytes))
            {
                var dlTask = EnsureCoverDownloadedAsync(coverUrl, notifyOnComplete: true);
                if (!dlTask.IsCompleted)
                {
                    await Task.WhenAny(dlTask, Task.Delay(120)).ConfigureAwait(false);
                }

                if (dlTask.IsCompletedSuccessfully)
                {
                    coverBytes = dlTask.Result;
                }
                else if (!_coverCache.TryGetValue(coverUrl, out coverBytes))
                {
                    bool inFailCooldown = _coverFailCooldown.TryGetValue(coverUrl, out var cd) && DateTimeOffset.UtcNow < cd;
                    isCoverPending = !dlTask.IsCompleted && !inFailCooldown;
                }
            }
        }

        return new NetEaseTrackSnapshot(
            SongId: _songId,
            Title: title,
            Artist: artist,
            Album: _track?.Album ?? "",
            IsPlaying: isPlaying,
            Position: TimeSpan.FromSeconds(posSec),
            Duration: duration,
            UpdatedAt: now,
            CoverUrl: coverUrl,
            CoverBytes: coverBytes,
            IsCoverPending: coverBytes is null && isCoverPending);
    }

    /// <summary>用户点击播放/暂停后短暂显示乐观状态（2.5s），不篡改底层 elog 状态机，等待 elog 确认。</summary>
    public void NotifyOptimisticTogglePlayPause()
    {
        var now = DateTimeOffset.UtcNow;
        bool current = (_optimisticIsPlaying.HasValue && now < _optimisticUntilUtc)
            ? _optimisticIsPlaying.Value
            : _isPlaying;
        bool next = !current;
        _optimisticIsPlaying = next;
        _optimisticUntilUtc = now.AddSeconds(2.5);
        if (!next && _isPlaying)
        {
            _pausedPositionSec = Math.Max(0, (now - _playingAnchorUtc).TotalSeconds);
        }
        else if (next && !_isPlaying)
        {
            _playingAnchorUtc = now - TimeSpan.FromSeconds(_pausedPositionSec);
        }
    }

    /// <summary>手动校准本地歌词进度。</summary>
    public void CalibratePosition(TimeSpan target)
    {
        var now = DateTimeOffset.UtcNow;
        double sec = Math.Max(0, target.TotalSeconds);
        _pausedPositionSec = sec;
        _playingAnchorUtc = now - TimeSpan.FromSeconds(sec);
        _lastEventUtc = now;
    }

    private void EnsurePaths()
    {
        if (!string.IsNullOrEmpty(_elogPath) && File.Exists(_elogPath)) return;

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        // 1) 标准 Win32 版路径
        var directDir = Path.Combine(localAppData, "NetEase", "CloudMusic");
        var directElog = Path.Combine(directDir, "cloudmusic.elog");
        if (File.Exists(directElog))
        {
            _elogPath = directElog;
            _playingListPath = Path.Combine(directDir, "webdata", "file", "playingList");
            return;
        }

        // 2) Microsoft Store (MSIX) 版虚拟化路径
        var packagesDir = Path.Combine(localAppData, "Packages");
        if (Directory.Exists(packagesDir))
        {
            try
            {
                foreach (var pkg in Directory.EnumerateDirectories(packagesDir, "1F8B0F94*"))
                {
                    var msixDir = Path.Combine(pkg, "LocalCache", "Local", "NetEase", "CloudMusic");
                    var msixElog = Path.Combine(msixDir, "cloudmusic.elog");
                    if (File.Exists(msixElog))
                    {
                        _elogPath = msixElog;
                        _playingListPath = Path.Combine(msixDir, "webdata", "file", "playingList");
                        return;
                    }
                }
            }
            catch { }
        }
    }

    private void RefreshPlayingListIfNeeded()
    {
        if (string.IsNullOrEmpty(_playingListPath) || !File.Exists(_playingListPath)) return;

        try
        {
            var lastWrite = File.GetLastWriteTimeUtc(_playingListPath);
            if (lastWrite == _playingListLastWrite && _playingListMap.Count > 0) return;
            _playingListLastWrite = lastWrite;

            using var fs = new FileStream(_playingListPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var doc = JsonDocument.Parse(fs);
            if (!doc.RootElement.TryGetProperty("list", out var listProp) || listProp.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            _playingListMap.Clear();
            _playingListOrder.Clear();
            foreach (var item in listProp.EnumerateArray())
            {
                var meta = ParseTrackMeta(item);
                if (meta is not null && !string.IsNullOrEmpty(meta.SongId))
                {
                    if (!_playingListMap.ContainsKey(meta.SongId))
                    {
                        _playingListOrder.Add(meta.SongId);
                    }
                    _playingListMap[meta.SongId] = meta;
                }
            }
        }
        catch { }
    }

    private void PollElogFile(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long size = fs.Length;

            if (!_bootstrapped || size < _offset)
            {
                long start = Math.Max(0, size - MaxInitialTailBytes);
                int len = (int)(size - start);
                var buf = new byte[len];
                fs.Seek(start, SeekOrigin.Begin);
                int read = fs.Read(buf, 0, len);
                if (read > 0)
                {
                    if (read < len) Array.Resize(ref buf, read);
                    if (start > 0)
                    {
                        int firstNl = Array.IndexOf(buf, EncodedNewline);
                        if (firstNl >= 0 && firstNl + 1 < buf.Length)
                        {
                            buf = buf[(firstNl + 1)..];
                        }
                    }
                    IngestBytes(buf);
                }
                _offset = size;
                _bootstrapped = true;
                return;
            }

            if (size == _offset) return;

            int delta = (int)Math.Min(MaxInitialTailBytes, size - _offset);
            var deltaBuf = new byte[delta];
            fs.Seek(_offset, SeekOrigin.Begin);
            int got = fs.Read(deltaBuf, 0, delta);
            _offset += got;
            if (got > 0)
            {
                if (got < delta) Array.Resize(ref deltaBuf, got);
                IngestBytes(deltaBuf);
            }
        }
        catch { }
    }

    private void IngestBytes(byte[] chunk)
    {
        byte[] joined;
        if (_carry.Length > 0)
        {
            joined = new byte[_carry.Length + chunk.Length];
            Buffer.BlockCopy(_carry, 0, joined, 0, _carry.Length);
            Buffer.BlockCopy(chunk, 0, joined, _carry.Length, chunk.Length);
        }
        else
        {
            joined = chunk;
        }

        int lastNl = Array.LastIndexOf(joined, EncodedNewline);
        if (lastNl < 0)
        {
            _carry = joined.Length > MaxCarryBytes ? joined[^MaxCarryBytes..] : joined;
            return;
        }

        int rem = joined.Length - (lastNl + 1);
        if (rem > 0)
        {
            int copyLen = Math.Min(rem, MaxCarryBytes);
            _carry = new byte[copyLen];
            Buffer.BlockCopy(joined, joined.Length - copyLen, _carry, 0, copyLen);
        }
        else
        {
            _carry = [];
        }

        int decodeLen = lastNl + 1;
        var decoded = new byte[decodeLen];
        for (int i = 0; i < decodeLen; i++)
        {
            decoded[i] = DecodeTable[joined[i]];
        }

        var text = Encoding.UTF8.GetString(decoded);
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            HandleDecodedLine(line);
        }
    }

    private void HandleDecodedLine(string line)
    {
        if (!line.Contains("【playing】", StringComparison.Ordinal) &&
            !line.Contains("setPlayingPosition", StringComparison.Ordinal))
        {
            return;
        }

        var eventUtc = ParseEventTimeUtc(line);

        if (line.Contains("\"checkPlayPrivilege\"", StringComparison.Ordinal) ||
            line.Contains("\"playOneTrackInPlayingList\"", StringComparison.Ordinal))
        {
            var meta = ExtractTrackFromLine(line);
            if (meta is not null && !string.IsNullOrEmpty(meta.SongId))
            {
                bool isNewSong = !string.Equals(meta.SongId, _songId, StringComparison.OrdinalIgnoreCase);
                _songId = meta.SongId;
                _track = meta;
                if (!string.IsNullOrWhiteSpace(meta.CoverUrl))
                {
                    _ = EnsureCoverDownloadedAsync(meta.CoverUrl, notifyOnComplete: true);
                }
                PrefetchAdjacentCovers(meta.SongId);

                bool startsPlaying = line.Contains("\"playOneTrackInPlayingList\"", StringComparison.Ordinal);
                if (isNewSong)
                {
                    _isPlaying = startsPlaying;
                    if (startsPlaying)
                    {
                        _hasExplicitState = true;
                        _optimisticIsPlaying = null;
                    }
                    _pausedPositionSec = 0;
                    _playingAnchorUtc = eventUtc;
                    _lastEventUtc = eventUtc;
                }
                else if (startsPlaying)
                {
                    _isPlaying = true;
                    _hasExplicitState = true;
                    _optimisticIsPlaying = null;
                    _pausedPositionSec = 0;
                    _playingAnchorUtc = eventUtc;
                    _lastEventUtc = eventUtc;
                }
            }
            return;
        }

        if (line.Contains("\"native", StringComparison.Ordinal) &&
            line.Contains("load", StringComparison.Ordinal) &&
            line.Contains("\"songId\"", StringComparison.Ordinal))
        {
            var json = ExtractJsonElement(line);
            if (json.HasValue && json.Value.TryGetProperty("songId", out var sidProp))
            {
                var sid = sidProp.ValueKind == JsonValueKind.String ? sidProp.GetString() : sidProp.ToString();
                if (!string.IsNullOrWhiteSpace(sid))
                {
                    if (!string.Equals(sid, _songId, StringComparison.OrdinalIgnoreCase))
                    {
                        _songId = sid;
                        _track = _playingListMap.TryGetValue(sid, out var m) ? m : null;
                        if (!string.IsNullOrWhiteSpace(_track?.CoverUrl))
                        {
                            _ = EnsureCoverDownloadedAsync(_track.CoverUrl, notifyOnComplete: true);
                        }
                        PrefetchAdjacentCovers(sid);
                    }
                    _isPlaying = true;
                    _hasExplicitState = true;
                    _optimisticIsPlaying = null;
                    _pausedPositionSec = 0;
                    _playingAnchorUtc = eventUtc;
                    _lastEventUtc = eventUtc;
                }
            }
            return;
        }

        if (line.Contains("\"setPlayingPosition\"", StringComparison.Ordinal))
        {
            var m = SetPositionRegex().Match(line);
            if (m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double seekSec))
            {
                seekSec = Math.Max(0, seekSec);
                _pausedPositionSec = seekSec;
                _playingAnchorUtc = eventUtc - TimeSpan.FromSeconds(seekSec);
                _lastEventUtc = eventUtc;
            }
            return;
        }

        if (line.Contains("【playing】,\"pause\"", StringComparison.Ordinal))
        {
            double currentSec = _isPlaying
                ? Math.Max(0, (eventUtc - _playingAnchorUtc).TotalSeconds)
                : Math.Max(0, _pausedPositionSec);
            _isPlaying = false;
            _hasExplicitState = true;
            _optimisticIsPlaying = null;
            _pausedPositionSec = currentSec;
            _playingAnchorUtc = eventUtc - TimeSpan.FromSeconds(currentSec);
            _lastEventUtc = eventUtc;
            return;
        }

        if (line.Contains("【playing】,\"resume\"", StringComparison.Ordinal))
        {
            double currentSec = _isPlaying
                ? Math.Max(0, (eventUtc - _playingAnchorUtc).TotalSeconds)
                : Math.Max(0, _pausedPositionSec);
            _isPlaying = true;
            _hasExplicitState = true;
            _optimisticIsPlaying = null;
            _pausedPositionSec = currentSec;
            _playingAnchorUtc = eventUtc - TimeSpan.FromSeconds(currentSec);
            _lastEventUtc = eventUtc;
            return;
        }

        if (line.Contains("\"native", StringComparison.Ordinal) &&
            line.Contains("state\"", StringComparison.Ordinal))
        {
            var m = NativeStateRegex().Match(line);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int stateCode))
            {
                double currentSec = _isPlaying
                    ? Math.Max(0, (eventUtc - _playingAnchorUtc).TotalSeconds)
                    : Math.Max(0, _pausedPositionSec);

                bool nowPlaying = stateCode == 1;
                _isPlaying = nowPlaying;
                _hasExplicitState = true;
                _optimisticIsPlaying = null;
                _pausedPositionSec = currentSec;
                _playingAnchorUtc = eventUtc - TimeSpan.FromSeconds(currentSec);
                _lastEventUtc = eventUtc;
            }
        }
    }

    private static DateTimeOffset ParseEventTimeUtc(string line)
    {
        var m = HeaderRegex().Match(line);
        if (m.Success && m.Groups[8].Success &&
            DateTimeOffset.TryParse(m.Groups[8].Value, out var parsedLocal))
        {
            return parsedLocal.ToUniversalTime();
        }
        return DateTimeOffset.UtcNow;
    }

    private static TrackMeta? ExtractTrackFromLine(string line)
    {
        var el = ExtractJsonElement(line);
        return el.HasValue ? ParseTrackMeta(el.Value) : null;
    }

    private static JsonElement? ExtractJsonElement(string line)
    {
        int start = line.IndexOf('{');
        int end = line.LastIndexOf('}');
        if (start < 0 || end <= start) return null;

        var slice = line[start..(end + 1)];
        try
        {
            using var doc = JsonDocument.Parse(slice);
            return doc.RootElement.Clone();
        }
        catch
        {
            return null;
        }
    }

    private static TrackMeta? ParseTrackMeta(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        var t = root.TryGetProperty("track", out var trackObj) && trackObj.ValueKind == JsonValueKind.Object
            ? trackObj
            : root;

        string songId = "";
        if (t.TryGetProperty("id", out var idProp))
        {
            songId = idProp.ValueKind == JsonValueKind.String ? (idProp.GetString() ?? "") : idProp.ToString();
        }
        if (string.IsNullOrWhiteSpace(songId)) return null;

        string title = t.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
            ? (nameProp.GetString() ?? "")
            : "";

        string artist = "";
        if (t.TryGetProperty("artists", out var artistsProp) && artistsProp.ValueKind == JsonValueKind.Array)
        {
            var names = new List<string>();
            foreach (var a in artistsProp.EnumerateArray())
            {
                if (a.ValueKind == JsonValueKind.Object &&
                    a.TryGetProperty("name", out var an) &&
                    an.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(an.GetString()))
                {
                    names.Add(an.GetString()!.Trim());
                }
            }
            artist = string.Join(" / ", names);
        }

        string album = "";
        string? coverUrl = null;
        if (t.TryGetProperty("album", out var albumProp) && albumProp.ValueKind == JsonValueKind.Object)
        {
            if (albumProp.TryGetProperty("name", out var alName) && alName.ValueKind == JsonValueKind.String)
            {
                album = alName.GetString() ?? "";
            }
            if (string.IsNullOrWhiteSpace(album) &&
                albumProp.TryGetProperty("albumName", out var alName2) &&
                alName2.ValueKind == JsonValueKind.String)
            {
                album = alName2.GetString() ?? "";
            }
            if (albumProp.TryGetProperty("picUrl", out var picProp) && picProp.ValueKind == JsonValueKind.String)
            {
                coverUrl = picProp.GetString();
            }
            if (string.IsNullOrWhiteSpace(coverUrl) &&
                albumProp.TryGetProperty("cover", out var covProp) &&
                covProp.ValueKind == JsonValueKind.String)
            {
                coverUrl = covProp.GetString();
            }
        }

        double durMs = 0;
        if (t.TryGetProperty("duration", out var durProp))
        {
            if (durProp.ValueKind == JsonValueKind.Number && durProp.TryGetDouble(out var d))
            {
                durMs = d;
            }
            else if (durProp.ValueKind == JsonValueKind.String && double.TryParse(durProp.GetString(), out var ds))
            {
                durMs = ds;
            }
        }

        return new TrackMeta(
            SongId: songId,
            Title: title,
            Artist: artist,
            Album: album,
            Duration: durMs > 0 ? TimeSpan.FromMilliseconds(durMs) : TimeSpan.Zero,
            CoverUrl: coverUrl);
    }

    private void PrefetchAdjacentCovers(string currentSongId)
    {
        if (string.IsNullOrWhiteSpace(currentSongId) || _playingListOrder.Count <= 1) return;
        int idx = _playingListOrder.FindIndex(id => string.Equals(id, currentSongId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return;

        int count = _playingListOrder.Count;
        int[] offsets = [-1, 1, 2];
        foreach (int off in offsets)
        {
            int neighborIdx = (idx + off % count + count) % count;
            var neighborId = _playingListOrder[neighborIdx];
            if (_playingListMap.TryGetValue(neighborId, out var meta) &&
                !string.IsNullOrWhiteSpace(meta.CoverUrl) &&
                !_coverCache.ContainsKey(meta.CoverUrl))
            {
                _ = EnsureCoverDownloadedAsync(meta.CoverUrl, notifyOnComplete: false);
            }
        }
    }

    private Task<byte[]?> EnsureCoverDownloadedAsync(string coverUrl, bool notifyOnComplete)
    {
        if (string.IsNullOrWhiteSpace(coverUrl))
        {
            return Task.FromResult<byte[]?>(null);
        }
        if (_coverCache.TryGetValue(coverUrl, out var cached))
        {
            return Task.FromResult(cached);
        }
        if (_coverFailCooldown.TryGetValue(coverUrl, out var retryAfter) && DateTimeOffset.UtcNow < retryAfter)
        {
            return Task.FromResult<byte[]?>(null);
        }

        return _coverTasks.GetOrAdd(coverUrl, key => DownloadCoverCoreAsync(key, notifyOnComplete));
    }

    private async Task<byte[]?> DownloadCoverCoreAsync(string coverUrl, bool notifyOnComplete)
    {
        try
        {
            var normalized = coverUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                ? "https://" + coverUrl["http://".Length..]
                : coverUrl;
            var url = normalized.Contains('?') ? normalized : $"{normalized}?param=240y240";
            var bytes = await _http.GetByteArrayAsync(url).ConfigureAwait(false);
            if (bytes.Length > 0 && bytes.Length < 4 * 1024 * 1024)
            {
                _coverCache[coverUrl] = bytes;
                _coverFailCooldown.TryRemove(coverUrl, out _);
                if (notifyOnComplete || string.Equals(coverUrl, _track?.CoverUrl, StringComparison.OrdinalIgnoreCase))
                {
                    try { CoverDownloaded?.Invoke(); } catch { }
                }
                return bytes;
            }
            return null;
        }
        catch (Exception ex)
        {
            bool firstOrExpired = !_coverFailCooldown.ContainsKey(coverUrl);
            _coverFailCooldown[coverUrl] = DateTimeOffset.UtcNow.AddSeconds(45);
            if (firstOrExpired)
            {
                _log($"网易云封面下载失败：{ex.Message}");
            }
            if (string.Equals(coverUrl, _track?.CoverUrl, StringComparison.OrdinalIgnoreCase))
            {
                // 下载失败时同样通知上层解除 IsCoverPending，及时回退到默认轮廓光而不悬停卡死
                try { CoverDownloaded?.Invoke(); } catch { }
            }
            return null;
        }
        finally
        {
            _coverTasks.TryRemove(coverUrl, out _);
        }
    }

    public void Dispose() => _http.Dispose();
}
