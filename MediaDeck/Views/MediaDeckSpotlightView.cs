using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using MediaDeck.Services;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.UI;
using WinIsland.Core;

namespace MediaDeck.Views;

/// <summary>
/// 「声枢」现代化聚光卡（支持宽松双页视图与紧凑单页视图）：
///   - 左上角品牌图标使用项目官方 logo.png；
///   - 第 1 页保留三列顶部环境散射光，列标题采用与散射光同色的简约线性图标；
///   - 音频输出设备条目统一使用与文本同色的线性图标（不含蓝牙角标）；
///   - 空间音效条目采用品牌标志（Windows 11 窗户徽标 / Dolby Access 图标 / DTS Sound Unbound 程序图标）；
///   - 全条目光学垂直居中，悬停具备悬浮阴影反馈，已选条目悬停保持并加深高亮颜色。
/// </summary>
public sealed class MediaDeckSpotlightView : UserControl
{
    private const string DolbyAccessAumid = "DolbyLaboratories.DolbyAccess_rz1tebttyb220!App";
    private const string DtsSoundUnboundAumid = "DTSInc.DTSSoundUnbound_t5j2fzbtdg37r!App";

    // Quietify SVG 动画关键帧（viewBox 0 0 135 140）
    private static readonly double[] WaveHeights = [120, 110, 100, 90, 80, 70, 60, 50, 40, 140, 120];
    private static readonly double[] WaveYs = [10, 15, 20, 25, 30, 35, 40, 45, 50, 0, 10];
    private static readonly double[] BarPhaseOffsets = [0.50, 0.25, 0.00, 0.25, 0.50];

    // 三列顶部环境散射光主色（左：晴空蓝，中：翡翠青，右：极光紫）
    private static readonly Color SkyLight = Color.FromArgb(255, 56, 189, 248);
    private static readonly Color SkyDark = Color.FromArgb(255, 2, 132, 199);
    private static readonly Color TealLight = Color.FromArgb(255, 45, 212, 191);
    private static readonly Color TealDark = Color.FromArgb(255, 13, 148, 136);
    private static readonly Color VioletLight = Color.FromArgb(255, 192, 132, 252);
    private static readonly Color VioletDark = Color.FromArgb(255, 124, 58, 237);

    private sealed class QuietifyBadgeController
    {
        public required Border BadgeHost { get; init; }
        public required Rectangle[] Bars { get; init; }
        public bool IsMuted { get; set; }
        public bool IsGeneratingSound { get; set; }
    }

    private readonly IIslandTheme _theme;
    private readonly AudioDeviceService _audioService;
    private readonly SleepTimerService _sleepTimer;
    private readonly Func<IReadOnlyList<(MediaInstanceInfo Info, LyricTriplet Lyrics)>> _mediaSnapshotProvider;
    private readonly DispatcherQueueTimer _timer;
    private readonly DispatcherQueueTimer _waveTimer;
    private readonly DispatcherQueueTimer _cardVisualTimer;
    private readonly DispatcherQueueTimer _pageAnimTimer;
    private readonly DispatcherQueueTimer _hintDelayTimer;
    private readonly Dictionary<string, BitmapImage> _appIconBitmaps = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, BitmapImage> _brandIconBitmaps = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _brandIconProbed = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<QuietifyBadgeController> _activeBadges = [];
    private readonly Dictionary<string, SpotlightMediaCard> _mediaCards = new(StringComparer.OrdinalIgnoreCase);

    // 共享主题画刷
    private readonly SolidColorBrush _textBrush = new();
    private readonly SolidColorBrush _mutedBrush = new();
    private readonly SolidColorBrush _faintBrush = new();
    private readonly SolidColorBrush _paneBgBrush = new();
    private readonly SolidColorBrush _paneBorderBrush = new();
    private readonly SolidColorBrush _itemBgBrush = new();
    private readonly SolidColorBrush _itemBorderBrush = new();
    private readonly SolidColorBrush _itemHoverBrush = new();
    private readonly SolidColorBrush _itemHoverBorderBrush = new();
    private readonly SolidColorBrush _trackBgBrush = new();
    private readonly SolidColorBrush _hintBgBrush = new();
    private readonly SolidColorBrush _accentSoftBgBrush = new();
    private readonly SolidColorBrush _accentBrush = new(Color.FromArgb(255, 56, 189, 248));
    private readonly SolidColorBrush _coralMutedTextBrush = new(Color.FromArgb(255, 251, 113, 133));
    private readonly SolidColorBrush _whiteBrush = new(Colors.White);

    // 三列顶部环境散射光渐变停止点与列标题图标底色
    private readonly GradientStop _devicesAmbientStop = new() { Offset = 0.0 };
    private readonly GradientStop _mixerAmbientStop = new() { Offset = 0.0 };
    private readonly GradientStop _spatialAmbientStop = new() { Offset = 0.0 };
    private readonly SolidColorBrush _devicesHeaderIconBg = new();
    private readonly SolidColorBrush _mixerHeaderIconBg = new();
    private readonly SolidColorBrush _spatialHeaderIconBg = new();

    // 三列列表容器与真实阴影接收层
    private readonly StackPanel _devicesPanel;
    private readonly StackPanel _mixerPanel;
    private readonly StackPanel _spatialPanel;
    private readonly Grid _devicesShadowReceiver = new() { IsHitTestVisible = false };
    private readonly Grid _mixerShadowReceiver = new() { IsHitTestVisible = false };
    private readonly Grid _spatialShadowReceiver = new() { IsHitTestVisible = false };

    private readonly StackPanel _mediaCardsPanel;
    private readonly TextBlock _mediaCountBadgeText;

    // 布局与翻页控件
    private readonly Grid _headerShadowReceiver = new() { IsHitTestVisible = false };
    private readonly Image _brandLogoImage;
    private readonly FontIcon _brandLogoFallback;
    private readonly Grid _bodyGrid;
    private readonly RowDefinition _audioRowDef;
    private readonly RowDefinition _mediaRowDef;
    private readonly Grid _columnsGrid;
    private readonly Grid _mediaSection;
    private readonly Border _pageDotsHost;
    private readonly Border _pageDot0;
    private readonly Border _pageDot1;
    private readonly Grid _pageSwitchHost;
    private readonly FontIcon _pageSwitchLeftGlyph;
    private readonly TextBlock _pageSwitchLabel;
    private readonly FontIcon _pageSwitchRightGlyph;
    private readonly CompositeTransform _bodySlideTx = new();

    private bool _compactView;
    private int _currentPage; // 0 = 音频控制首页, 1 = 媒体实例页
    private DateTimeOffset _pageAnimStart;
    private double _pageAnimFromX;

    // 延迟 1000ms 显示的固定锚点悬停提示层（离开按钮才隐藏）
    private readonly Canvas _hintCanvas;
    private readonly Border _hintPill;
    private readonly TextBlock _hintText;
    private UIElement? _hintTarget;
    private Func<string>? _hintTextProvider;
    private Point _hintPendingPt;
    private bool _hintVisible;

    // 视觉配置（与主卡片同步）
    private VisualEffectMode _visualMode = VisualEffectMode.AuroraWave;
    private double _contourReactivity = 0.50;
    private bool _cursorGlowEnabled = true;
    private double _cursorGlowSize = 96.0;
    private double _cursorGlowOpacity = 0.30;

    private bool _isDraggingSlider;
    private bool _isLoaded;
    private long _renderedDevicesVer = -1;
    private long _renderedMixerVer = -1;
    private long _renderedSpatialVer = -1;

    public event Action<string>? ActivateSourceRequested;
    public event Action<string>? MinimizeSourceRequested;
    public event Action<string>? PlayPauseRequested;
    public event Action<string>? PreviousRequested;
    public event Action<string>? NextRequested;
    public event Action<string, double>? SeekRatioRequested;
    public event Action<string, int>? SetSleepTimerRequested;

    public MediaDeckSpotlightView(
        IIslandTheme theme,
        AudioDeviceService audioService,
        SleepTimerService sleepTimer,
        Func<IReadOnlyList<(MediaInstanceInfo Info, LyricTriplet Lyrics)>> mediaSnapshotProvider)
    {
        _theme = theme;
        _audioService = audioService;
        _sleepTimer = sleepTimer;
        _mediaSnapshotProvider = mediaSnapshotProvider;

        ApplyThemeColors();
        _theme.Changed += OnThemeChanged;

        // ==================== 顶部栏：项目官方 logo.png + 标题 + 居中页面指示器 + 右侧胶囊按钮 ====================
        _brandLogoImage = new Image
        {
            Width = 34,
            Height = 34,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _brandLogoFallback = new FontIcon
        {
            Glyph = "\uE8D6",
            FontSize = 16,
            Foreground = _accentBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var brandHost = new Grid
        {
            Width = 34,
            Height = 34,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _brandLogoFallback, _brandLogoImage },
        };
        LoadEmbeddedProjectLogoAsync();

        var titleStack = new StackPanel
        {
            Spacing = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = "声枢",
                    FontSize = 15.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = _textBrush,
                    Margin = new Thickness(0, -1, 0, 0),
                },
                new TextBlock
                {
                    Text = "媒体与音频控制中心",
                    FontSize = 11,
                    Foreground = _mutedBrush,
                    Margin = new Thickness(0, -1, 0, 0),
                },
            },
        };

        var headerLeft = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Children = { brandHost, titleStack },
        };

        // 顶部居中页面指示器
        _pageDot0 = new Border
        {
            Width = 18,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Background = _accentBrush,
            Opacity = 1,
        };
        _pageDot0.Tapped += (_, e) => { e.Handled = true; SwitchPage(0, animate: true); };

        _pageDot1 = new Border
        {
            Width = 6,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Background = _faintBrush,
            Opacity = 0.5,
        };
        _pageDot1.Tapped += (_, e) => { e.Handled = true; SwitchPage(1, animate: true); };

        var dotsStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { _pageDot0, _pageDot1 },
        };

        _pageDotsHost = new Border
        {
            Background = new SolidColorBrush(Colors.Transparent),
            Padding = new Thickness(12, 8, 12, 8),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = dotsStack,
        };
        AttachCursorHint(_pageDotsHost, () => "点击指示器或在标题栏滚动滚轮切换页面（音频控制 / 媒体实例）");

        // 刷新按钮
        var refreshContent = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new FontIcon { Glyph = "\uE72C", FontSize = 11.5, Foreground = _textBrush, VerticalAlignment = VerticalAlignment.Center },
                CreateCenteredText("刷新", 11.5, FontWeights.Medium, _textBrush),
            },
        };
        var refreshBtn = CreateHeaderPillButton(
            refreshContent,
            isAccent: false,
            onClick: () => _audioService.RequestRefreshAll());
        AttachCursorHint(refreshBtn, () => "立即刷新音频输出设备、音量合成器与空间音效");

        // 下一页 / 上一页按钮
        _pageSwitchLeftGlyph = new FontIcon
        {
            Glyph = "\uE76B",
            FontSize = 10.5,
            Foreground = _accentBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        _pageSwitchLabel = CreateCenteredText("下一页", 11.5, FontWeights.SemiBold, _accentBrush);
        _pageSwitchRightGlyph = new FontIcon
        {
            Glyph = "\uE76C",
            FontSize = 10.5,
            Foreground = _accentBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var switchContent = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _pageSwitchLeftGlyph, _pageSwitchLabel, _pageSwitchRightGlyph },
        };
        _pageSwitchHost = CreateHeaderPillButton(
            switchContent,
            isAccent: true,
            onClick: () => SwitchPage(_currentPage == 0 ? 1 : 0, animate: true));
        AttachCursorHint(_pageSwitchHost, () => _currentPage == 0 ? "切换到第 2 页：查看全部媒体播放实例" : "返回第 1 页：音频输出、音量合成器与空间音效");

        var headerRight = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { refreshBtn, _pageSwitchHost },
        };

        var headerGrid = new Grid
        {
            Background = new SolidColorBrush(Colors.Transparent),
            Children = { _headerShadowReceiver, headerLeft, _pageDotsHost, headerRight },
        };
        headerGrid.PointerWheelChanged += OnHeaderPointerWheelChanged;

        // ==================== 第 1 页 / 上半区：三列保留顶部环境散射光 + 同色线性标题图标 ====================
        _devicesPanel = new StackPanel { Spacing = 5, Padding = new Thickness(3, 2, 5, 6) };
        _mixerPanel = new StackPanel { Spacing = 5, Padding = new Thickness(3, 2, 5, 6) };
        _spatialPanel = new StackPanel { Spacing = 5, Padding = new Thickness(3, 2, 5, 6) };

        var colDevices = BuildColumnCard(
            title: "音频输出设备",
            glyph: "\uE7F6",
            accentColor: SkyLight,
            headerIconBg: _devicesHeaderIconBg,
            ambientStop: _devicesAmbientStop,
            shadowReceiver: _devicesShadowReceiver,
            listPanel: _devicesPanel,
            settingsUri: "ms-settings:sound",
            settingsTooltip: "打开 Windows 音频输出设备设置");

        var colMixer = BuildColumnCard(
            title: "音量合成器",
            glyph: "\uE995",
            accentColor: TealLight,
            headerIconBg: _mixerHeaderIconBg,
            ambientStop: _mixerAmbientStop,
            shadowReceiver: _mixerShadowReceiver,
            listPanel: _mixerPanel,
            settingsUri: "ms-settings:apps-volume",
            settingsTooltip: "打开 Windows 音量合成器设置");

        var colSpatial = BuildColumnCard(
            title: "空间音效",
            glyph: "\uE909",
            accentColor: VioletLight,
            headerIconBg: _spatialHeaderIconBg,
            ambientStop: _spatialAmbientStop,
            shadowReceiver: _spatialShadowReceiver,
            listPanel: _spatialPanel,
            settingsUri: "ms-settings:sound-defaultoutputproperties",
            settingsTooltip: "打开 Windows 空间音效设置");

        _columnsGrid = new Grid
        {
            ColumnSpacing = 12,
        };
        _columnsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.06, GridUnitType.Star) });
        _columnsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.30, GridUnitType.Star) });
        _columnsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.96, GridUnitType.Star) });

        Grid.SetColumn(colDevices, 0);
        Grid.SetColumn(colMixer, 1);
        Grid.SetColumn(colSpatial, 2);
        _columnsGrid.Children.Add(colDevices);
        _columnsGrid.Children.Add(colMixer);
        _columnsGrid.Children.Add(colSpatial);

        // ==================== 第 2 页 / 下半区：全部媒体播放实例（一行一张，可滚动） ====================
        _mediaCountBadgeText = CreateCenteredText("0 个实例", 11, FontWeights.SemiBold, _accentBrush);
        var countBadge = new Border
        {
            Height = 20,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 0, 8, 0),
            Background = _accentSoftBgBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Child = _mediaCountBadgeText,
        };

        var mediaHeader = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(2, 2, 2, 0),
            Children =
            {
                new FontIcon { Glyph = "\uE8D6", FontSize = 13, Foreground = _accentBrush, VerticalAlignment = VerticalAlignment.Center },
                CreateCenteredText("媒体播放实例", 13, FontWeights.SemiBold, _textBrush),
                countBadge,
            },
        };

        _mediaCardsPanel = new StackPanel
        {
            Spacing = 10,
            Padding = new Thickness(0, 0, 4, 4),
        };

        var mediaScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _mediaCardsPanel,
        };

        _mediaSection = new Grid { RowSpacing = 8 };
        _mediaSection.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _mediaSection.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(mediaHeader, 0);
        Grid.SetRow(mediaScroll, 1);
        _mediaSection.Children.Add(mediaHeader);
        _mediaSection.Children.Add(mediaScroll);

        // ==================== 主体容器（支持紧凑单页 / 宽松双页无缝切换） ====================
        _audioRowDef = new RowDefinition { Height = new GridLength(1, GridUnitType.Star) };
        _mediaRowDef = new RowDefinition { Height = new GridLength(0) };
        _bodyGrid = new Grid
        {
            RowSpacing = 0,
            RenderTransform = _bodySlideTx,
        };
        _bodyGrid.RowDefinitions.Add(_audioRowDef);
        _bodyGrid.RowDefinitions.Add(_mediaRowDef);
        Grid.SetRow(_columnsGrid, 0);
        Grid.SetRow(_mediaSection, 1);
        _bodyGrid.Children.Add(_columnsGrid);
        _bodyGrid.Children.Add(_mediaSection);

        var layoutGrid = new Grid
        {
            Padding = new Thickness(20, 14, 20, 16),
            RowSpacing = 12,
        };
        layoutGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layoutGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        Grid.SetRow(headerGrid, 0);
        Grid.SetRow(_bodyGrid, 1);
        layoutGrid.Children.Add(headerGrid);
        layoutGrid.Children.Add(_bodyGrid);

        // 悬停文本提示层
        _hintText = new TextBlock { FontSize = 11, Foreground = _textBrush };
        _hintPill = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3, 8, 3),
            Background = _hintBgBrush,
            BorderBrush = _paneBorderBrush,
            BorderThickness = new Thickness(1),
            Opacity = 0,
            IsHitTestVisible = false,
            Child = _hintText,
        };
        _hintCanvas = new Canvas
        {
            IsHitTestVisible = false,
            Children = { _hintPill },
        };

        Content = new Grid
        {
            Children = { layoutGrid, _hintCanvas },
        };

        _audioService.CacheUpdated += OnAudioCacheUpdated;

        // 每 800ms 刷新一次音量合成器发声状态
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(800);
        _timer.IsRepeating = true;
        _timer.Tick += (_, _) =>
        {
            if (!_isDraggingSlider)
            {
                _audioService.RequestRefreshMixer();
            }
        };

        // Quietify 5柱发声角标逐帧波形定时器
        _waveTimer = DispatcherQueue.CreateTimer();
        _waveTimer.Interval = TimeSpan.FromMilliseconds(50);
        _waveTimer.IsRepeating = true;
        _waveTimer.Tick += (_, _) => OnWaveTick();

        // 聚光卡媒体卡片 30fps 视觉特效定时器（仅聚光卡打开时运行）
        _cardVisualTimer = DispatcherQueue.CreateTimer();
        _cardVisualTimer.Interval = TimeSpan.FromMilliseconds(33);
        _cardVisualTimer.IsRepeating = true;
        _cardVisualTimer.Tick += (_, _) => OnCardVisualTick();

        // 翻页滑动动画定时器
        _pageAnimTimer = DispatcherQueue.CreateTimer();
        _pageAnimTimer.Interval = TimeSpan.FromMilliseconds(16);
        _pageAnimTimer.IsRepeating = true;
        _pageAnimTimer.Tick += (_, _) => OnPageAnimTick();

        // 悬停提示 1000ms 延迟触发定时器
        _hintDelayTimer = DispatcherQueue.CreateTimer();
        _hintDelayTimer.Interval = TimeSpan.FromMilliseconds(1000);
        _hintDelayTimer.IsRepeating = false;
        _hintDelayTimer.Tick += (_, _) => OnHintDelayElapsed();

        ApplyLayoutMode(resetToHomePage: true);

        Loaded += (_, _) =>
        {
            _isLoaded = true;
            ApplyLayoutMode(resetToHomePage: true);
            RenderChangedSectionsFromCache();
            RefreshMediaInstances();
            _audioService.RequestRefreshDevices();
            _audioService.RequestRefreshMixer();
            _timer.Start();
            _waveTimer.Start();
            _cardVisualTimer.Start();
        };
        Unloaded += (_, _) => OnHostClosed();
    }

    private async void LoadEmbeddedProjectLogoAsync()
    {
        try
        {
            using var resStream = typeof(MediaDeckSpotlightView).Assembly.GetManifestResourceStream("MediaDeck.logo.png");
            if (resStream is null) return;

            byte[] bytes = new byte[resStream.Length];
            int offset = 0;
            while (offset < bytes.Length)
            {
                int read = await resStream.ReadAsync(bytes.AsMemory(offset, bytes.Length - offset));
                if (read <= 0) break;
                offset += read;
            }

            using var winrtStream = new InMemoryRandomAccessStream();
            await winrtStream.WriteAsync(bytes.AsBuffer(0, offset));
            winrtStream.Seek(0);

            var bmp = new BitmapImage { DecodePixelWidth = 72 };
            await bmp.SetSourceAsync(winrtStream);
            _brandLogoImage.Source = bmp;
            _brandLogoFallback.Opacity = 0;
        }
        catch
        {
            _brandLogoFallback.Opacity = 1;
        }
    }

    public void OnHostClosed()
    {
        _isLoaded = false;
        _isDraggingSlider = false;
        _timer.Stop();
        _waveTimer.Stop();
        _cardVisualTimer.Stop();
        _pageAnimTimer.Stop();
        _hintDelayTimer.Stop();
        foreach (var card in _mediaCards.Values)
        {
            card.CloseAlarmPopup(immediate: true);
        }
        HideHint();
    }

    public void SetCompactView(bool compact)
    {
        if (_compactView == compact) return;
        _compactView = compact;
        ApplyLayoutMode(resetToHomePage: true);
    }

    public void SetVisualConfig(VisualEffectMode mode, double contourReactivity, bool cursorGlowEnabled, double cursorGlowSize, double cursorGlowOpacity)
    {
        _visualMode = mode;
        _contourReactivity = Math.Clamp(contourReactivity, 0.0, 5.0);
        _cursorGlowEnabled = cursorGlowEnabled;
        _cursorGlowSize = Math.Clamp(cursorGlowSize, 40.0, 320.0);
        _cursorGlowOpacity = Math.Clamp(cursorGlowOpacity, 0.0, 1.0);

        foreach (var card in _mediaCards.Values)
        {
            card.SetVisualConfig(_visualMode, _contourReactivity, _cursorGlowEnabled, _cursorGlowSize, _cursorGlowOpacity);
        }
    }

    private void ApplyLayoutMode(bool resetToHomePage)
    {
        if (resetToHomePage)
        {
            _currentPage = 0;
        }
        _pageAnimTimer.Stop();
        _bodySlideTx.TranslateX = 0;
        _bodyGrid.Opacity = 1;

        if (_compactView)
        {
            _pageDotsHost.Visibility = Visibility.Collapsed;
            _pageSwitchHost.Visibility = Visibility.Collapsed;

            _bodyGrid.RowSpacing = 12;
            _audioRowDef.Height = GridLength.Auto;
            _mediaRowDef.Height = new GridLength(1, GridUnitType.Star);
            _columnsGrid.Height = 246;
            _columnsGrid.Visibility = Visibility.Visible;
            _mediaSection.Visibility = Visibility.Visible;
        }
        else
        {
            _pageDotsHost.Visibility = Visibility.Visible;
            _pageSwitchHost.Visibility = Visibility.Visible;

            _bodyGrid.RowSpacing = 0;
            _columnsGrid.Height = double.NaN;
            ApplySpaciousPageVisibility();
        }
    }

    private void ApplySpaciousPageVisibility()
    {
        bool isHome = _currentPage == 0;
        _audioRowDef.Height = isHome ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        _mediaRowDef.Height = isHome ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        _columnsGrid.Visibility = isHome ? Visibility.Visible : Visibility.Collapsed;
        _mediaSection.Visibility = isHome ? Visibility.Collapsed : Visibility.Visible;

        _pageDot0.Width = isHome ? 18 : 6;
        _pageDot0.Background = isHome ? _accentBrush : _faintBrush;
        _pageDot0.Opacity = isHome ? 1 : 0.48;

        _pageDot1.Width = isHome ? 6 : 18;
        _pageDot1.Background = isHome ? _faintBrush : _accentBrush;
        _pageDot1.Opacity = isHome ? 0.48 : 1;

        _pageSwitchLeftGlyph.Visibility = isHome ? Visibility.Collapsed : Visibility.Visible;
        _pageSwitchRightGlyph.Visibility = isHome ? Visibility.Visible : Visibility.Collapsed;
        _pageSwitchLabel.Text = isHome ? "下一页" : "上一页";
    }

    private void SwitchPage(int targetPage, bool animate)
    {
        if (_compactView) return;
        int clamped = Math.Clamp(targetPage, 0, 1);
        if (clamped == _currentPage) return;

        int dir = clamped > _currentPage ? 1 : -1;
        _currentPage = clamped;
        HideHint();
        foreach (var card in _mediaCards.Values)
        {
            card.CloseAlarmPopup(immediate: true);
        }
        ApplySpaciousPageVisibility();

        if (animate)
        {
            _pageAnimFromX = dir > 0 ? 38 : -38;
            _pageAnimStart = DateTimeOffset.UtcNow;
            _bodySlideTx.TranslateX = _pageAnimFromX;
            _bodyGrid.Opacity = 0.25;
            _pageAnimTimer.Start();
        }
    }

    private void OnPageAnimTick()
    {
        const double durationMs = 200;
        double t = Math.Clamp((DateTimeOffset.UtcNow - _pageAnimStart).TotalMilliseconds / durationMs, 0, 1);
        double ease = 1 - Math.Pow(1 - t, 3);
        _bodySlideTx.TranslateX = _pageAnimFromX * (1 - ease);
        _bodyGrid.Opacity = 0.25 + 0.75 * ease;
        if (t >= 1)
        {
            _pageAnimTimer.Stop();
            _bodySlideTx.TranslateX = 0;
            _bodyGrid.Opacity = 1;
        }
    }

    private void OnHeaderPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_compactView) return;
        int delta = e.GetCurrentPoint(this).Properties.MouseWheelDelta;
        if (delta == 0) return;

        e.Handled = true;
        int target = delta < 0 ? 1 : 0;
        SwitchPage(target, animate: true);
    }

    public void RefreshAllSections()
    {
        if (!_isLoaded) return;
        RenderChangedSectionsFromCache();
    }

    public void RefreshMediaInstances()
    {
        if (!_isLoaded) return;

        var snapshot = _mediaSnapshotProvider();
        _mediaCountBadgeText.Text = $"{snapshot.Count} 个实例";

        if (snapshot.Count == 0)
        {
            if (_mediaCards.Count > 0 || _mediaCardsPanel.Children.Count == 0)
            {
                _mediaCards.Clear();
                _mediaCardsPanel.Children.Clear();
                _mediaCardsPanel.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(14),
                    Background = _paneBgBrush,
                    BorderBrush = _paneBorderBrush,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(20, 36, 20, 36),
                    Child = new StackPanel
                    {
                        Spacing = 6,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Children =
                        {
                            new FontIcon { Glyph = "\uE8D6", FontSize = 24, Foreground = _faintBrush, HorizontalAlignment = HorizontalAlignment.Center },
                            new TextBlock { Text = "当前没有正在运行的媒体播放实例", FontSize = 12.5, Foreground = _mutedBrush, HorizontalAlignment = HorizontalAlignment.Center },
                        },
                    },
                });
            }
            return;
        }

        if (_mediaCards.Count == 0 && _mediaCardsPanel.Children.Count > 0)
        {
            _mediaCardsPanel.Children.Clear();
        }

        var activeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var desiredOrder = new List<SpotlightMediaCard>(snapshot.Count);

        foreach (var (info, lyrics) in snapshot)
        {
            activeIds.Add(info.Id);
            if (!_mediaCards.TryGetValue(info.Id, out var card))
            {
                card = new SpotlightMediaCard(_theme, info.Id, AttachCursorHint, HideHint);
                card.SetVisualConfig(_visualMode, _contourReactivity, _cursorGlowEnabled, _cursorGlowSize, _cursorGlowOpacity);
                card.ActivateSourceRequested += id => ActivateSourceRequested?.Invoke(id);
                card.MinimizeSourceRequested += id => MinimizeSourceRequested?.Invoke(id);
                card.PlayPauseRequested += id => PlayPauseRequested?.Invoke(id);
                card.PreviousRequested += id => PreviousRequested?.Invoke(id);
                card.NextRequested += id => NextRequested?.Invoke(id);
                card.SeekRatioRequested += (id, ratio) => SeekRatioRequested?.Invoke(id, ratio);
                card.SetSleepTimerRequested += (id, mins) => SetSleepTimerRequested?.Invoke(id, mins);
                _mediaCards[info.Id] = card;
            }

            bool hasTimer = _sleepTimer.IsActive(info.Id);
            TimeSpan remaining = _sleepTimer.GetRemaining(info.Id);
            card.UpdateData(info, lyrics, hasTimer, remaining);
            desiredOrder.Add(card);
        }

        var toRemove = _mediaCards.Keys.Where(id => !activeIds.Contains(id)).ToList();
        foreach (var id in toRemove)
        {
            if (_mediaCards.Remove(id, out var removed))
            {
                _mediaCardsPanel.Children.Remove(removed);
            }
        }

        bool orderMatches = _mediaCardsPanel.Children.Count == desiredOrder.Count;
        if (orderMatches)
        {
            for (int i = 0; i < desiredOrder.Count; i++)
            {
                if (!ReferenceEquals(_mediaCardsPanel.Children[i], desiredOrder[i]))
                {
                    orderMatches = false;
                    break;
                }
            }
        }

        if (!orderMatches)
        {
            _mediaCardsPanel.Children.Clear();
            foreach (var card in desiredOrder)
            {
                _mediaCardsPanel.Children.Add(card);
            }
        }
    }

    public void RefreshSleepTimersOnly()
    {
        if (!_isLoaded) return;
        foreach (var kv in _mediaCards)
        {
            kv.Value.UpdateTimerDisplay(_sleepTimer.IsActive(kv.Key), _sleepTimer.GetRemaining(kv.Key));
        }
    }

    private void OnCardVisualTick()
    {
        if (!_isLoaded || _mediaCards.Count == 0) return;
        if (!_compactView && _currentPage != 1) return;
        var peak = _audioService.GetCurrentAudioPeak();
        foreach (var card in _mediaCards.Values)
        {
            card.TickVisual(peak);
        }
    }

    private void OnAudioCacheUpdated()
    {
        if (!_isLoaded || _isDraggingSlider) return;
        DispatcherQueue?.TryEnqueue(RenderChangedSectionsFromCache);
    }

    private void RenderChangedSectionsFromCache()
    {
        var dVer = _audioService.DevicesVersion;
        if (dVer != _renderedDevicesVer)
        {
            _renderedDevicesVer = dVer;
            RenderDevicesSection(_audioService.CachedOutputDevices);
        }

        var mVer = _audioService.MixerVersion;
        if (mVer != _renderedMixerVer)
        {
            _renderedMixerVer = mVer;
            RenderMixerSection(_audioService.CachedMixerSessions);
        }

        var sVer = _audioService.SpatialVersion;
        if (sVer != _renderedSpatialVer)
        {
            _renderedSpatialVer = sVer;
            RenderSpatialSection(_audioService.CachedSpatialOptions);
        }
    }

    // ==================== 简约现代列容器 + 散射光同色线性图标 + 悬浮阴影卡片 ====================

    private static TextBlock CreateCenteredText(string text, double fontSize, Windows.UI.Text.FontWeight weight, Brush foreground)
        => new()
        {
            Text = text,
            FontSize = fontSize,
            FontWeight = weight,
            Foreground = foreground,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            LineHeight = Math.Ceiling(fontSize * 1.32),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, -1, 0, 0),
        };

    private Grid CreateHeaderPillButton(UIElement content, bool isAccent, Action onClick)
    {
        var tx = new TranslateTransform();
        var underShadow = new Border
        {
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(1, 2, 1, -2),
            Background = new SolidColorBrush(isAccent
                ? Color.FromArgb(60, 14, 165, 233)
                : Color.FromArgb(65, 0, 0, 0)),
            Opacity = 0,
            IsHitTestVisible = false,
        };

        Brush MakeRestBg()
        {
            if (!isAccent) return _itemBgBrush;
            return _accentSoftBgBrush;
        }

        Brush MakeHoverBg()
        {
            if (!isAccent) return _itemHoverBrush;
            return new SolidColorBrush(_theme.IsLight
                ? Color.FromArgb(44, 14, 165, 233)
                : Color.FromArgb(62, 56, 189, 248));
        }

        var restBorder = isAccent
            ? new SolidColorBrush(Color.FromArgb(90, 56, 189, 248))
            : _paneBorderBrush;
        var hoverBorder = isAccent
            ? new SolidColorBrush(Color.FromArgb(165, 56, 189, 248))
            : _itemHoverBorderBrush;

        var shadow = new ThemeShadow();
        shadow.Receivers.Add(_headerShadowReceiver);

        var pill = new Border
        {
            Height = 30,
            Padding = new Thickness(11, 0, 11, 0),
            CornerRadius = new CornerRadius(10),
            Background = MakeRestBg(),
            BorderBrush = restBorder,
            BorderThickness = new Thickness(1),
            Shadow = shadow,
            Translation = new Vector3(0, 0, 0),
            Child = content,
        };

        var host = new Grid
        {
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = tx,
            Children = { underShadow, pill },
        };

        host.PointerEntered += (_, _) =>
        {
            pill.Background = MakeHoverBg();
            pill.BorderBrush = hoverBorder;
            pill.Translation = new Vector3(0, 0, 12);
            underShadow.Opacity = 1;
            tx.Y = -0.8;
        };
        host.PointerExited += (_, _) =>
        {
            pill.Background = MakeRestBg();
            pill.BorderBrush = restBorder;
            pill.Translation = new Vector3(0, 0, 0);
            underShadow.Opacity = 0;
            tx.Y = 0;
        };
        host.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            tx.Y = 0.5;
            pill.Translation = new Vector3(0, 0, 4);
        };
        host.PointerReleased += (_, _) =>
        {
            tx.Y = -0.8;
            pill.Translation = new Vector3(0, 0, 12);
        };
        host.Tapped += (_, e) =>
        {
            e.Handled = true;
            onClick();
        };

        return host;
    }

    private Border BuildColumnCard(
        string title,
        string glyph,
        Color accentColor,
        SolidColorBrush headerIconBg,
        GradientStop ambientStop,
        Grid shadowReceiver,
        StackPanel listPanel,
        string settingsUri,
        string settingsTooltip)
    {
        var iconPill = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(7),
            Background = headerIconBg,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new FontIcon
            {
                Glyph = glyph,
                FontSize = 12,
                Foreground = new SolidColorBrush(accentColor),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };

        var titleLeft = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                iconPill,
                CreateCenteredText(title, 12.5, FontWeights.SemiBold, _textBrush),
            },
        };

        var settingsIcon = new FontIcon
        {
            Glyph = "\uE8A7",
            FontSize = 11.5,
            Foreground = _mutedBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var settingsBtn = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(7),
            Background = new SolidColorBrush(Colors.Transparent),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Child = settingsIcon,
        };
        settingsBtn.PointerEntered += (_, _) =>
        {
            settingsBtn.Background = _itemHoverBrush;
            settingsIcon.Foreground = _textBrush;
        };
        settingsBtn.PointerExited += (_, _) =>
        {
            settingsBtn.Background = new SolidColorBrush(Colors.Transparent);
            settingsIcon.Foreground = _mutedBrush;
        };
        settingsBtn.Tapped += (_, e) =>
        {
            e.Handled = true;
            try { Process.Start(new ProcessStartInfo(settingsUri) { UseShellExecute = true }); }
            catch { }
        };
        AttachCursorHint(settingsBtn, () => settingsTooltip);

        var header = new Grid { Height = 26, Padding = new Thickness(2, 0, 2, 0), Margin = new Thickness(0, 0, 0, 7) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(titleLeft, 0);
        Grid.SetColumn(settingsBtn, 1);
        header.Children.Add(titleLeft);
        header.Children.Add(settingsBtn);

        var divGrad = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
        divGrad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, accentColor.R, accentColor.G, accentColor.B), Offset = 0.0 });
        divGrad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(68, accentColor.R, accentColor.G, accentColor.B), Offset = 0.22 });
        divGrad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(26, 148, 163, 184), Offset = 0.78 });
        divGrad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, 148, 163, 184), Offset = 1.0 });
        var divider = new Border { Height = 1, Background = divGrad, Margin = new Thickness(0, 0, 0, 6) };

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = listPanel,
        };

        var ambientBrush = new RadialGradientBrush
        {
            Center = new Point(0.18, -0.06),
            GradientOrigin = new Point(0.18, -0.06),
            RadiusX = 0.90,
            RadiusY = 0.44,
        };
        ambientBrush.GradientStops.Add(ambientStop);
        ambientBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, accentColor.R, accentColor.G, accentColor.B), Offset = 1.0 });

        var ambientGlow = new Border
        {
            CornerRadius = new CornerRadius(14),
            Background = ambientBrush,
            IsHitTestVisible = false,
        };

        var inner = new Grid { Padding = new Thickness(11, 10, 9, 8) };
        inner.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        inner.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        inner.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        Grid.SetRow(header, 0);
        Grid.SetRow(divider, 1);
        Grid.SetRow(shadowReceiver, 2);
        Grid.SetRow(scroll, 2);
        inner.Children.Add(header);
        inner.Children.Add(divider);
        inner.Children.Add(shadowReceiver);
        inner.Children.Add(scroll);

        return new Border
        {
            CornerRadius = new CornerRadius(15),
            Background = _paneBgBrush,
            BorderBrush = _paneBorderBrush,
            BorderThickness = new Thickness(1),
            Child = new Grid
            {
                Children = { ambientGlow, inner },
            },
        };
    }

    /// <summary>
    /// 通用可选择条目容器：
    ///   - 等高光学垂直居中（38px）；
    ///   - 普通条目悬停带真实阴影反馈；
    ///   - 已选条目悬停保持并加深高亮颜色，绝不退回普通灰色。
    /// </summary>
    private Grid CreateSelectableRowCard(
        UIElement content,
        bool isSelected,
        Color accentLight,
        Color accentDark,
        Grid shadowReceiver,
        Action onClick)
    {
        bool light = _theme.IsLight;
        var liftTx = new TranslateTransform();

        Brush restBg;
        Brush hoverBg;
        Brush restBorder;
        Brush hoverBorder;

        if (isSelected)
        {
            var selRest = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0.4) };
            selRest.GradientStops.Add(new GradientStop { Color = Color.FromArgb((byte)(light ? 40 : 54), accentLight.R, accentLight.G, accentLight.B), Offset = 0.0 });
            selRest.GradientStops.Add(new GradientStop { Color = Color.FromArgb((byte)(light ? 18 : 26), accentDark.R, accentDark.G, accentDark.B), Offset = 1.0 });
            restBg = selRest;

            var selHover = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0.4) };
            selHover.GradientStops.Add(new GradientStop { Color = Color.FromArgb((byte)(light ? 62 : 80), accentLight.R, accentLight.G, accentLight.B), Offset = 0.0 });
            selHover.GradientStops.Add(new GradientStop { Color = Color.FromArgb((byte)(light ? 30 : 42), accentDark.R, accentDark.G, accentDark.B), Offset = 1.0 });
            hoverBg = selHover;

            restBorder = new SolidColorBrush(Color.FromArgb((byte)(light ? 110 : 130), accentLight.R, accentLight.G, accentLight.B));
            hoverBorder = new SolidColorBrush(Color.FromArgb((byte)(light ? 175 : 205), accentLight.R, accentLight.G, accentLight.B));
        }
        else
        {
            restBg = _itemBgBrush;
            hoverBg = _itemHoverBrush;
            restBorder = _itemBorderBrush;
            hoverBorder = _itemHoverBorderBrush;
        }

        var underShadow = new Border
        {
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(1.5, 2.5, 1.5, -2.5),
            Background = new SolidColorBrush(isSelected
                ? Color.FromArgb((byte)(light ? 50 : 88), accentDark.R, accentDark.G, accentDark.B)
                : Color.FromArgb((byte)(light ? 34 : 95), 0, 0, 0)),
            Opacity = isSelected ? 0.35 : 0,
            IsHitTestVisible = false,
        };

        var shadow = new ThemeShadow();
        shadow.Receivers.Add(shadowReceiver);

        var cardBorder = new Border
        {
            Height = 38,
            Padding = new Thickness(8, 0, 10, 0),
            CornerRadius = new CornerRadius(10),
            Background = restBg,
            BorderBrush = restBorder,
            BorderThickness = new Thickness(1),
            Shadow = shadow,
            Translation = new Vector3(0, 0, isSelected ? 6 : 0),
            Child = content,
        };

        var wrapper = new Grid
        {
            RenderTransform = liftTx,
            Children = { underShadow, cardBorder },
        };

        wrapper.PointerEntered += (_, _) =>
        {
            cardBorder.Background = hoverBg;
            cardBorder.BorderBrush = hoverBorder;
            cardBorder.Translation = new Vector3(0, 0, isSelected ? 18 : 15);
            underShadow.Opacity = 1;
            liftTx.Y = -0.8;
        };
        wrapper.PointerExited += (_, _) =>
        {
            cardBorder.Background = restBg;
            cardBorder.BorderBrush = restBorder;
            cardBorder.Translation = new Vector3(0, 0, isSelected ? 6 : 0);
            underShadow.Opacity = isSelected ? 0.35 : 0;
            liftTx.Y = 0;
        };
        wrapper.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            liftTx.Y = 0.4;
            cardBorder.Translation = new Vector3(0, 0, 3);
        };
        wrapper.PointerReleased += (_, _) =>
        {
            liftTx.Y = -0.8;
            cardBorder.Translation = new Vector3(0, 0, isSelected ? 18 : 15);
        };
        wrapper.Tapped += (_, e) =>
        {
            e.Handled = true;
            onClick();
        };

        return wrapper;
    }

    // ==================== 1. 左列：音频输出设备（统一文本同色线性图标，无蓝牙角标） ====================

    private void RenderDevicesSection(IReadOnlyList<AudioDeviceInfo> devices)
    {
        _devicesPanel.Children.Clear();
        if (devices.Count == 0)
        {
            _devicesPanel.Children.Add(EmptyHint("未检测到音频输出设备"));
            return;
        }

        foreach (var dev in devices)
        {
            var accentBar = new Border
            {
                Width = 3,
                Height = 16,
                CornerRadius = new CornerRadius(1.5),
                Background = new SolidColorBrush(SkyLight),
                Opacity = dev.IsDefault ? 1 : 0,
                VerticalAlignment = VerticalAlignment.Center,
            };

            // 统一使用普通线性图标，着色与文本颜色完全一致（移除聚光卡内的蓝牙角标）
            var iconHost = new Grid
            {
                Width = 20,
                Height = 20,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new FontIcon
                    {
                        Glyph = dev.Glyph,
                        FontSize = 14,
                        Foreground = _textBrush,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                },
            };

            var nameText = CreateCenteredText(
                dev.Name,
                12,
                dev.IsDefault ? FontWeights.SemiBold : FontWeights.Normal,
                _textBrush);

            var row = new Grid { ColumnSpacing = 7, VerticalAlignment = VerticalAlignment.Stretch };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(accentBar, 0);
            Grid.SetColumn(iconHost, 1);
            Grid.SetColumn(nameText, 2);
            row.Children.Add(accentBar);
            row.Children.Add(iconHost);
            row.Children.Add(nameText);

            var id = dev.Id;
            var itemCard = CreateSelectableRowCard(
                row,
                dev.IsDefault,
                SkyLight,
                SkyDark,
                _devicesShadowReceiver,
                () => _audioService.SwitchOutputDeviceAsync(id));
            _devicesPanel.Children.Add(itemCard);
        }
    }

    // ==================== 2. 中列：音量合成器（保留真实程序图标 + 纤细滑轨 + 光学居中） ====================

    private void RenderMixerSection(IReadOnlyList<MixerSessionInfo> sessions)
    {
        _mixerPanel.Children.Clear();
        _activeBadges.Clear();

        if (sessions.Count == 0)
        {
            _mixerPanel.Children.Add(EmptyHint("暂无发声程序"));
            return;
        }

        bool light = _theme.IsLight;

        foreach (var s in sessions)
        {
            int pid = s.ProcessId;
            bool muted = s.IsMuted;
            bool generating = s.IsGeneratingSound;
            double currentPct = Math.Clamp(Math.Round(s.Volume * 100), 0, 100);

            var appImg = new Image { Width = 20, Height = 20, Stretch = Stretch.UniformToFill };
            var fallbackIcon = new FontIcon
            {
                Glyph = "\uE767",
                FontSize = 13.5,
                Foreground = _textBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            LoadOrBindAppIcon(s.ProcessName, s.AppIconBytes, appImg, fallbackIcon);

            var badgeCtrl = CreateQuietifyBadge(muted, generating);
            _activeBadges.Add(badgeCtrl);

            var iconHoverBox = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(7),
                Background = new SolidColorBrush(Colors.Transparent),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new Grid
                {
                    Width = 20,
                    Height = 20,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { fallbackIcon, appImg },
                },
            };

            var muteHost = new Grid
            {
                Width = 30,
                Height = 28,
                VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(Colors.Transparent),
                Children = { iconHoverBox, badgeCtrl.BadgeHost },
            };
            muteHost.PointerEntered += (_, _) => iconHoverBox.Background = _itemHoverBrush;
            muteHost.PointerExited += (_, _) => iconHoverBox.Background = new SolidColorBrush(Colors.Transparent);
            AttachCursorHint(muteHost, () => muted ? "取消静音该应用" : "静音该应用");

            var nameText = CreateCenteredText(s.DisplayName, 12, FontWeights.Normal, _textBrush);
            nameText.Width = 80;

            var pctText = CreateCenteredText(
                muted ? "静音" : $"{(int)currentPct}%",
                11,
                muted ? FontWeights.SemiBold : FontWeights.Normal,
                muted ? _coralMutedTextBrush : _mutedBrush);
            pctText.HorizontalAlignment = HorizontalAlignment.Right;

            var pctHost = new Grid
            {
                Width = 35,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { pctText },
            };

            var activeGrad = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
            activeGrad.GradientStops.Add(new GradientStop { Color = TealLight, Offset = 0.0 });
            activeGrad.GradientStops.Add(new GradientStop { Color = SkyLight, Offset = 1.0 });
            var mutedTrackFill = new SolidColorBrush(light ? Color.FromArgb(75, 100, 116, 139) : Color.FromArgb(95, 148, 163, 184));

            var trackBg = new Border
            {
                Height = 4.5,
                CornerRadius = new CornerRadius(2.25),
                Background = _trackBgBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var fillBar = new Border
            {
                Height = 4.5,
                Width = 0,
                CornerRadius = new CornerRadius(2.25),
                Background = muted ? mutedTrackFill : activeGrad,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var thumb = new Border
            {
                Width = 11,
                Height = 11,
                CornerRadius = new CornerRadius(5.5),
                Background = _whiteBrush,
                BorderBrush = new SolidColorBrush(muted
                    ? Color.FromArgb(140, 148, 163, 184)
                    : Color.FromArgb(220, 20, 184, 166)),
                BorderThickness = new Thickness(1.8),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var sliderHit = new Grid
            {
                Height = 22,
                Background = new SolidColorBrush(Colors.Transparent),
                VerticalAlignment = VerticalAlignment.Center,
                Children = { trackBg, fillBar, thumb },
            };

            void SyncSliderVisual()
            {
                double w = sliderHit.ActualWidth;
                if (w <= 0) return;
                double ratio = Math.Clamp(currentPct / 100.0, 0, 1);
                double fillW = w * ratio;
                fillBar.Width = fillW;
                double tw = thumb.Width;
                double leftPos = Math.Clamp(fillW - tw * 0.5, 0, Math.Max(0, w - tw));
                thumb.Margin = new Thickness(leftPos, 0, 0, 0);
            }

            void ApplyPointerVolume(PointerRoutedEventArgs e)
            {
                double w = sliderHit.ActualWidth;
                if (w <= 0) return;
                double ratio = Math.Clamp(e.GetCurrentPoint(sliderHit).Position.X / w, 0, 1);
                currentPct = Math.Round(ratio * 100.0);
                float vol = (float)(currentPct / 100.0);
                _audioService.SetSessionVolume(pid, vol);
                if (muted && vol > 0)
                {
                    muted = false;
                    badgeCtrl.IsMuted = false;
                    _audioService.SetSessionMute(pid, false);
                    ApplyBadgeStaticState(badgeCtrl);
                    fillBar.Background = activeGrad;
                    thumb.BorderBrush = new SolidColorBrush(Color.FromArgb(220, 20, 184, 166));
                }
                pctText.Text = muted ? "静音" : $"{(int)currentPct}%";
                pctText.Foreground = muted ? _coralMutedTextBrush : _mutedBrush;
                pctText.FontWeight = muted ? FontWeights.SemiBold : FontWeights.Normal;
                SyncSliderVisual();
            }

            bool localDragging = false;
            sliderHit.SizeChanged += (_, _) => SyncSliderVisual();
            sliderHit.PointerEntered += (_, _) =>
            {
                thumb.Width = 13;
                thumb.Height = 13;
                thumb.CornerRadius = new CornerRadius(6.5);
                SyncSliderVisual();
            };
            sliderHit.PointerExited += (_, _) =>
            {
                if (localDragging) return;
                thumb.Width = 11;
                thumb.Height = 11;
                thumb.CornerRadius = new CornerRadius(5.5);
                SyncSliderVisual();
            };
            sliderHit.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(sliderHit).Properties.IsLeftButtonPressed) return;
                e.Handled = true;
                localDragging = true;
                _isDraggingSlider = true;
                sliderHit.CapturePointer(e.Pointer);
                ApplyPointerVolume(e);
            };
            sliderHit.PointerMoved += (_, e) =>
            {
                if (!localDragging) return;
                e.Handled = true;
                ApplyPointerVolume(e);
            };
            sliderHit.PointerReleased += (_, e) =>
            {
                if (!localDragging) return;
                e.Handled = true;
                localDragging = false;
                _isDraggingSlider = false;
                sliderHit.ReleasePointerCapture(e.Pointer);
            };
            sliderHit.PointerCaptureLost += (_, _) =>
            {
                localDragging = false;
                _isDraggingSlider = false;
                thumb.Width = 11;
                thumb.Height = 11;
                thumb.CornerRadius = new CornerRadius(5.5);
                SyncSliderVisual();
            };
            sliderHit.Tapped += (_, e) => e.Handled = true;

            muteHost.Tapped += (_, e) =>
            {
                e.Handled = true;
                muted = !muted;
                badgeCtrl.IsMuted = muted;
                _audioService.SetSessionMute(pid, muted);
                ApplyBadgeStaticState(badgeCtrl);
                fillBar.Background = muted ? mutedTrackFill : activeGrad;
                thumb.BorderBrush = new SolidColorBrush(muted
                    ? Color.FromArgb(140, 148, 163, 184)
                    : Color.FromArgb(220, 20, 184, 166));
                pctText.Text = muted ? "静音" : $"{(int)currentPct}%";
                pctText.Foreground = muted ? _coralMutedTextBrush : _mutedBrush;
                pctText.FontWeight = muted ? FontWeights.SemiBold : FontWeights.Normal;
            };

            var row = new Grid { ColumnSpacing = 6, VerticalAlignment = VerticalAlignment.Stretch };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Grid.SetColumn(muteHost, 0);
            Grid.SetColumn(nameText, 1);
            Grid.SetColumn(sliderHit, 2);
            Grid.SetColumn(pctHost, 3);
            row.Children.Add(muteHost);
            row.Children.Add(nameText);
            row.Children.Add(sliderHit);
            row.Children.Add(pctHost);

            var rowLift = new TranslateTransform();
            var underShadow = new Border
            {
                CornerRadius = new CornerRadius(10),
                Margin = new Thickness(1.5, 2.5, 1.5, -2.5),
                Background = new SolidColorBrush(Color.FromArgb((byte)(light ? 30 : 88), 0, 0, 0)),
                Opacity = 0,
                IsHitTestVisible = false,
            };
            var rowShadow = new ThemeShadow();
            rowShadow.Receivers.Add(_mixerShadowReceiver);

            var mixerCard = new Border
            {
                Height = 38,
                CornerRadius = new CornerRadius(10),
                Background = _itemBgBrush,
                BorderBrush = _itemBorderBrush,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 0, 9, 0),
                Shadow = rowShadow,
                Translation = new Vector3(0, 0, 0),
                Child = row,
            };
            var mixerWrapper = new Grid
            {
                RenderTransform = rowLift,
                Children = { underShadow, mixerCard },
            };
            mixerWrapper.PointerEntered += (_, _) =>
            {
                mixerCard.Background = _itemHoverBrush;
                mixerCard.BorderBrush = _itemHoverBorderBrush;
                mixerCard.Translation = new Vector3(0, 0, 14);
                underShadow.Opacity = 1;
                rowLift.Y = -0.8;
            };
            mixerWrapper.PointerExited += (_, _) =>
            {
                mixerCard.Background = _itemBgBrush;
                mixerCard.BorderBrush = _itemBorderBrush;
                mixerCard.Translation = new Vector3(0, 0, 0);
                underShadow.Opacity = 0;
                rowLift.Y = 0;
            };

            _mixerPanel.Children.Add(mixerWrapper);
        }

        OnWaveTick();
    }

    private QuietifyBadgeController CreateQuietifyBadge(bool isMuted, bool isGeneratingSound)
    {
        var canvas = new Canvas { Width = 135, Height = 140 };
        var bars = new Rectangle[5];
        double[] xs = [0, 30, 60, 90, 120];

        for (int i = 0; i < 5; i++)
        {
            var rect = new Rectangle
            {
                Width = 15,
                Height = 15,
                RadiusX = 6,
                RadiusY = 6,
                Fill = _whiteBrush,
            };
            Canvas.SetLeft(rect, xs[i]);
            Canvas.SetTop(rect, 70);
            canvas.Children.Add(rect);
            bars[i] = rect;
        }

        var host = new Border
        {
            Width = 14,
            Height = 14,
            Background = new SolidColorBrush(Colors.Transparent),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -1, -1, 0),
            Child = new Viewbox { Width = 11.5, Height = 11.5, Stretch = Stretch.Uniform, Child = canvas },
        };

        var ctrl = new QuietifyBadgeController
        {
            BadgeHost = host,
            Bars = bars,
            IsMuted = isMuted,
            IsGeneratingSound = isGeneratingSound,
        };
        ApplyBadgeStaticState(ctrl);
        return ctrl;
    }

    private void ApplyBadgeStaticState(QuietifyBadgeController ctrl)
    {
        if (ctrl.IsMuted)
        {
            ctrl.BadgeHost.Opacity = 1;
            for (int i = 0; i < 5; i++)
            {
                ctrl.Bars[i].Fill = _textBrush;
                ctrl.Bars[i].Height = 15;
                Canvas.SetTop(ctrl.Bars[i], 70);
            }
        }
        else if (ctrl.IsGeneratingSound)
        {
            ctrl.BadgeHost.Opacity = 1;
            var tealBrush = new SolidColorBrush(TealLight);
            for (int i = 0; i < 5; i++)
            {
                ctrl.Bars[i].Fill = tealBrush;
            }
        }
        else
        {
            ctrl.BadgeHost.Opacity = 0;
        }
    }

    private void OnWaveTick()
    {
        if (_activeBadges.Count == 0) return;
        double sec = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

        foreach (var ctrl in _activeBadges)
        {
            if (ctrl.IsMuted || !ctrl.IsGeneratingSound) continue;

            for (int i = 0; i < 5; i++)
            {
                double phase = ((sec - BarPhaseOffsets[i]) % 1.0 + 1.0) % 1.0;
                double pos = phase * (WaveHeights.Length - 1);
                int idx = Math.Clamp((int)pos, 0, WaveHeights.Length - 2);
                double frac = pos - idx;

                ctrl.Bars[i].Height = WaveHeights[idx] + (WaveHeights[idx + 1] - WaveHeights[idx]) * frac;
                Canvas.SetTop(ctrl.Bars[i], WaveYs[idx] + (WaveYs[idx + 1] - WaveYs[idx]) * frac);
            }
        }
    }

    private async void LoadOrBindAppIcon(string processName, byte[]? iconBytes, Image targetImg, FontIcon fallback)
    {
        if (string.IsNullOrWhiteSpace(processName) || iconBytes is null || iconBytes.Length == 0)
        {
            targetImg.Source = null;
            fallback.Opacity = 1;
            return;
        }

        if (_appIconBitmaps.TryGetValue(processName, out var cachedBmp))
        {
            targetImg.Source = cachedBmp;
            fallback.Opacity = 0;
            return;
        }

        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(iconBytes.AsBuffer());
            stream.Seek(0);
            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(stream);
            _appIconBitmaps[processName] = bmp;
            targetImg.Source = bmp;
            fallback.Opacity = 0;
        }
        catch
        {
            fallback.Opacity = 1;
        }
    }

    // ==================== 3. 右列：Windows 空间音效（品牌 Logo：Win11 窗户 / Dolby / DTS） ====================

    private void RenderSpatialSection(IReadOnlyList<SpatialSoundOption> options)
    {
        _spatialPanel.Children.Clear();
        if (options.Count == 0)
        {
            _spatialPanel.Children.Add(EmptyHint("当前设备不支持空间音效"));
            return;
        }

        foreach (var opt in options)
        {
            var accentBar = new Border
            {
                Width = 3,
                Height = 16,
                CornerRadius = new CornerRadius(1.5),
                Background = new SolidColorBrush(VioletLight),
                Opacity = opt.IsActive ? 1 : 0,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var brandIcon = BuildSpatialBrandIcon(opt);

            var label = CreateCenteredText(
                opt.DisplayName,
                12,
                opt.IsActive ? FontWeights.SemiBold : FontWeights.Normal,
                _textBrush);

            var row = new Grid { ColumnSpacing = 8, VerticalAlignment = VerticalAlignment.Stretch };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(accentBar, 0);
            Grid.SetColumn(brandIcon, 1);
            Grid.SetColumn(label, 2);
            row.Children.Add(accentBar);
            row.Children.Add(brandIcon);
            row.Children.Add(label);

            var subtype = opt.Subtype;
            var itemCard = CreateSelectableRowCard(
                row,
                opt.IsActive,
                VioletLight,
                VioletDark,
                _spatialShadowReceiver,
                () => _audioService.SetSpatialSoundAsync(subtype));
            _spatialPanel.Children.Add(itemCard);
        }
    }

    private FrameworkElement BuildSpatialBrandIcon(SpatialSoundOption opt)
    {
        string name = opt.DisplayName ?? "";

        // 1) 「关」：简约线性禁用圆环斜线图标（与文本同色）
        if (string.IsNullOrEmpty(opt.Subtype))
        {
            return new Grid
            {
                Width = 18,
                Height = 18,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.82,
                Children =
                {
                    new Ellipse
                    {
                        Width = 14,
                        Height = 14,
                        Stroke = _textBrush,
                        StrokeThickness = 1.35,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                    new Line
                    {
                        X1 = 4.2,
                        Y1 = 13.8,
                        X2 = 13.8,
                        Y2 = 4.2,
                        Stroke = _textBrush,
                        StrokeThickness = 1.35,
                    },
                },
            };
        }

        // 2) Dolby Atmos（Dolby Access 真实程序图标 + 1:1 渐变双 D 矢量兜底）
        if (name.Contains("Dolby", StringComparison.OrdinalIgnoreCase))
        {
            return BuildStoreBrandTileWithFallback(
                cacheKey: "dolby",
                aumid: DolbyAccessAumid,
                fallbackArt: BuildDolbyTileFallback());
        }

        // 3) DTS Headphone:X（DTS Sound Unbound 真实程序图标 + 1:1 橙底 dts 矢量兜底）
        if (name.Contains("DTS", StringComparison.OrdinalIgnoreCase))
        {
            return BuildStoreBrandTileWithFallback(
                cacheKey: "dts",
                aumid: DtsSoundUnboundAumid,
                fallbackArt: BuildDtsTileFallback());
        }

        // 4) Windows Sonic（Windows 11 官方四格窗户徽标）
        return BuildWindows11WindowLogo();
    }

    /// <summary>Windows 11 四格窗户品牌图标。</summary>
    private static Grid BuildWindows11WindowLogo()
    {
        var paneTopBrush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        paneTopBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 56, 198, 255), Offset = 0.0 });
        paneTopBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 0, 120, 212), Offset = 1.0 });

        var paneBotBrush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        paneBotBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 24, 158, 242), Offset = 0.0 });
        paneBotBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 0, 103, 192), Offset = 1.0 });

        var winGrid = new Grid
        {
            Width = 15.5,
            Height = 15.5,
            RowSpacing = 1.5,
            ColumnSpacing = 1.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        winGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        winGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        winGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        winGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var tl = new Border { Background = paneTopBrush, CornerRadius = new CornerRadius(2, 0.4, 0.4, 0.4) };
        var tr = new Border { Background = paneTopBrush, CornerRadius = new CornerRadius(0.4, 2, 0.4, 0.4) };
        var bl = new Border { Background = paneBotBrush, CornerRadius = new CornerRadius(0.4, 0.4, 0.4, 2) };
        var br = new Border { Background = paneBotBrush, CornerRadius = new CornerRadius(0.4, 0.4, 2, 0.4) };

        Grid.SetRow(tl, 0); Grid.SetColumn(tl, 0);
        Grid.SetRow(tr, 0); Grid.SetColumn(tr, 1);
        Grid.SetRow(bl, 1); Grid.SetColumn(bl, 0);
        Grid.SetRow(br, 1); Grid.SetColumn(br, 1);
        winGrid.Children.Add(tl);
        winGrid.Children.Add(tr);
        winGrid.Children.Add(bl);
        winGrid.Children.Add(br);

        return new Grid
        {
            Width = 18,
            Height = 18,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { winGrid },
        };
    }

    /// <summary>Dolby Access 品牌瓷贴兜底（青→蓝→紫对角渐变方块 + 白色双 D 标志）。</summary>
    private static Border BuildDolbyTileFallback()
    {
        var grad = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        grad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 0, 184, 169), Offset = 0.0 });
        grad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 14, 108, 209), Offset = 0.50 });
        grad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(255, 104, 33, 168), Offset = 1.0 });

        var white = new SolidColorBrush(Colors.White);
        var dLeft = new Border { Width = 4.6, Height = 8.4, Background = white, CornerRadius = new CornerRadius(0.6, 4.2, 4.2, 0.6) };
        var dRight = new Border { Width = 4.6, Height = 8.4, Background = white, CornerRadius = new CornerRadius(4.2, 0.6, 0.6, 4.2) };

        return new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(3),
            Background = grad,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 1.4,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { dLeft, dRight },
            },
        };
    }

    /// <summary>DTS Sound Unbound 品牌瓷贴兜底（官方珊瑚橙方块 + 粗体白色 dts 标志）。</summary>
    private static Border BuildDtsTileFallback()
    {
        return new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(Color.FromArgb(255, 239, 96, 53)),
            Child = new TextBlock
            {
                Text = "dts",
                FontSize = 8.5,
                FontWeight = FontWeights.Black,
                Foreground = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, -1, 0, 0),
            },
        };
    }

    /// <summary>优先从系统 Shell AppsFolder 加载已安装的真实品牌程序图标（Dolby Access / DTS Sound Unbound），未安装时无缝展示 1:1 矢量瓷贴。</summary>
    private Grid BuildStoreBrandTileWithFallback(string cacheKey, string aumid, UIElement fallbackArt)
    {
        var img = new Image
        {
            Width = 18,
            Height = 18,
            Stretch = Stretch.UniformToFill,
        };
        var imgClip = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(3),
            Child = img,
        };

        var host = new Grid
        {
            Width = 18,
            Height = 18,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { fallbackArt, imgClip },
        };

        if (_brandIconBitmaps.TryGetValue(cacheKey, out var cachedBmp))
        {
            img.Source = cachedBmp;
            fallbackArt.Opacity = 0;
            return host;
        }

        if (_brandIconProbed.Add(cacheKey))
        {
            _ = LoadStoreBrandIconAsync(cacheKey, aumid);
        }

        return host;
    }

    private async Task LoadStoreBrandIconAsync(string cacheKey, string aumid)
    {
        try
        {
            var resolved = await PolicyConfigInterop.ResolveFromAppsFolderAsync(aumid).ConfigureAwait(false);
            if (resolved?.IconPngBytes is not { Length: > 0 } pngBytes) return;

            DispatcherQueue?.TryEnqueue(async () =>
            {
                try
                {
                    using var stream = new InMemoryRandomAccessStream();
                    await stream.WriteAsync(pngBytes.AsBuffer());
                    stream.Seek(0);
                    var bmp = new BitmapImage { DecodePixelWidth = 48 };
                    await bmp.SetSourceAsync(stream);
                    _brandIconBitmaps[cacheKey] = bmp;
                    _renderedSpatialVer = -1;
                    if (_isLoaded)
                    {
                        RenderSpatialSection(_audioService.CachedSpatialOptions);
                    }
                }
                catch { }
            });
        }
        catch { }
    }

    // ==================== 延迟 1000ms 固定锚点悬停提示（离开按钮隐藏） ====================

    private void AttachCursorHint(UIElement target, Func<string> textProvider)
    {
        target.PointerEntered += (_, e) => ScheduleCursorHint(target, textProvider, e);
        target.PointerMoved += (_, e) =>
        {
            if (ReferenceEquals(_hintTarget, target) && !_hintVisible)
            {
                _hintPendingPt = e.GetCurrentPoint(_hintCanvas).Position;
            }
        };
        target.PointerExited += (_, _) =>
        {
            if (ReferenceEquals(_hintTarget, target))
            {
                _hintTarget = null;
                _hintTextProvider = null;
                _hintDelayTimer.Stop();
                HideHint();
            }
        };
    }

    private void ScheduleCursorHint(UIElement target, Func<string> textProvider, PointerRoutedEventArgs e)
    {
        _hintTarget = target;
        _hintTextProvider = textProvider;
        _hintPendingPt = e.GetCurrentPoint(_hintCanvas).Position;
        HideHint();
        _hintDelayTimer.Stop();
        _hintDelayTimer.Start();
    }

    private void OnHintDelayElapsed()
    {
        if (!_isLoaded || _hintTarget is null || _hintTextProvider is null)
        {
            HideHint();
            return;
        }

        _hintText.Text = _hintTextProvider();
        _hintPill.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

        double pillW = _hintPill.DesiredSize.Width > 0 ? _hintPill.DesiredSize.Width : 100;
        double pillH = _hintPill.DesiredSize.Height > 0 ? _hintPill.DesiredSize.Height : 24;
        double canvasW = _hintCanvas.ActualWidth > 10 ? _hintCanvas.ActualWidth : 880;
        double canvasH = _hintCanvas.ActualHeight > 10 ? _hintCanvas.ActualHeight : 500;

        double x = _hintPendingPt.X + 7;
        double y = _hintPendingPt.Y + 11;

        if (x + pillW > canvasW - 6)
        {
            x = Math.Max(6, canvasW - pillW - 6);
        }
        if (y + pillH > canvasH - 6)
        {
            y = Math.Max(6, _hintPendingPt.Y - pillH - 8);
        }

        Canvas.SetLeft(_hintPill, Math.Clamp(x, 6, Math.Max(6, canvasW - pillW - 6)));
        Canvas.SetTop(_hintPill, Math.Clamp(y, 6, Math.Max(6, canvasH - pillH - 6)));
        _hintPill.Opacity = 1;
        _hintVisible = true;
    }

    private void HideHint()
    {
        _hintDelayTimer.Stop();
        _hintPill.Opacity = 0;
        _hintVisible = false;
    }

    private TextBlock EmptyHint(string text) => new()
    {
        Text = text,
        FontSize = 11.5,
        Foreground = _faintBrush,
        Margin = new Thickness(6, 8, 6, 8),
    };

    private void OnThemeChanged()
    {
        ApplyThemeColors();
        _renderedDevicesVer = -1;
        _renderedMixerVer = -1;
        _renderedSpatialVer = -1;
        if (_isLoaded)
        {
            RenderChangedSectionsFromCache();
        }
        foreach (var card in _mediaCards.Values)
        {
            card.ApplyThemeColors();
        }
    }

    private void ApplyThemeColors()
    {
        bool light = _theme.IsLight;
        _textBrush.Color = Neutral(255);
        _mutedBrush.Color = Neutral(175);
        _faintBrush.Color = Neutral(125);
        _paneBgBrush.Color = light ? Color.FromArgb(16, 0, 0, 0) : Color.FromArgb(20, 255, 255, 255);
        _paneBorderBrush.Color = light ? Color.FromArgb(26, 0, 0, 0) : Color.FromArgb(34, 255, 255, 255);
        _itemBgBrush.Color = light ? Color.FromArgb(14, 0, 0, 0) : Color.FromArgb(20, 255, 255, 255);
        _itemBorderBrush.Color = light ? Color.FromArgb(18, 0, 0, 0) : Color.FromArgb(24, 255, 255, 255);
        _itemHoverBrush.Color = light ? Color.FromArgb(28, 0, 0, 0) : Color.FromArgb(40, 255, 255, 255);
        _itemHoverBorderBrush.Color = light ? Color.FromArgb(52, 0, 0, 0) : Color.FromArgb(78, 255, 255, 255);
        _trackBgBrush.Color = light ? Color.FromArgb(36, 0, 0, 0) : Color.FromArgb(52, 255, 255, 255);
        _hintBgBrush.Color = light ? Color.FromArgb(244, 255, 255, 255) : Color.FromArgb(240, 24, 28, 36);
        _accentSoftBgBrush.Color = light ? Color.FromArgb(26, 14, 165, 233) : Color.FromArgb(36, 56, 189, 248);

        byte ambA = light ? (byte)22 : (byte)32;
        _devicesAmbientStop.Color = Color.FromArgb(ambA, SkyLight.R, SkyLight.G, SkyLight.B);
        _mixerAmbientStop.Color = Color.FromArgb(ambA, TealLight.R, TealLight.G, TealLight.B);
        _spatialAmbientStop.Color = Color.FromArgb(ambA, VioletLight.R, VioletLight.G, VioletLight.B);

        byte iconBgA = light ? (byte)24 : (byte)34;
        _devicesHeaderIconBg.Color = Color.FromArgb(iconBgA, SkyLight.R, SkyLight.G, SkyLight.B);
        _mixerHeaderIconBg.Color = Color.FromArgb(iconBgA, TealLight.R, TealLight.G, TealLight.B);
        _spatialHeaderIconBg.Color = Color.FromArgb(iconBgA, VioletLight.R, VioletLight.G, VioletLight.B);
    }

    private Color Neutral(byte alpha) => _theme.IsLight
        ? Color.FromArgb(alpha, 0, 0, 0)
        : Color.FromArgb(alpha, 255, 255, 255);
}
