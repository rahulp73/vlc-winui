using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using LibVLCSharp.Platforms.Windows;
using LibVLCSharp.Shared;
using LibVLCSharp.Shared.Structures;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;
using VlcWinUI.Models;

namespace VlcWinUI;

public sealed partial class MainWindow : Window
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
    private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_VISIBLE_FRAME_BORDER_THICKNESS = 37;
    private const uint DWMWCP_DEFAULT = 0;
    private const uint DWMWCP_DONOTROUND = 1;
    private const uint DWMWA_COLOR_BLACK = 0x00000000;
    private const uint DWMWA_COLOR_DEFAULT = 0xFFFFFFFF;
    private SystemBackdrop? _windowBackdrop;
    private int _savedFrameBorderThickness = -1;

    private LibVLC? _libVLC;
    private MediaPlayer? _mediaPlayer;
    private Equalizer? _equalizer;
    private readonly IntPtr _hwnd;
    private readonly AppWindow _appWindow;
    private OverlappedPresenter? _overlappedPresenter;

    private readonly SolidColorBrush _blackBrush = new(Colors.Black);
    private readonly SolidColorBrush _transparentBrush = new(Colors.Transparent);
    private readonly ScalarTransition _barOpacityTransition = new() { Duration = TimeSpan.FromMilliseconds(160) };
    private readonly Vector3Transition _barTranslationTransition = new() { Duration = TimeSpan.FromMilliseconds(160) };
    private readonly DispatcherTimer _dwmTransitionRestoreTimer;
    private int _fullscreenTransitionSeq;
    private long _fsEnteredAt;
    private int _seekWheelAccum;
    private long _wheelEventAt;
    private long _wheelSeekTargetMs = -1;
    private long _wheelSeekAt;
    private bool _wasMaximized;
    private bool _wasPlaylistOpen;
    private static readonly PropertyInfo? ProtectedCursorProp =
        typeof(UIElement).GetProperty("ProtectedCursor", BindingFlags.Instance | BindingFlags.NonPublic);
    private InputCursor? _blankCursor;
    private bool _isCursorHidden;

    private readonly ObservableCollection<PlaylistItem> _allItems = new();
    private readonly ObservableCollection<PlaylistItem> _visibleItems = new();
    private readonly List<string> _recentMedia = new();
    private string RecentFilePath => Path.Combine(AppContext.BaseDirectory, "recent.txt");
    private string SettingsFilePath => Path.Combine(AppContext.BaseDirectory, "settings.txt");
    private bool _isDense;
    private bool _showRemainingTime;
    private Style? _densePlaylistItemStyle;
    private string? _activeWindowVideoTitle;
    private TextBlock? _titleMeasureBlock;

    private PlaylistItem? _currentItem;
    private int _currentIndex = -1;

    private enum LoopMode { Off, All, One }
    private LoopMode _loopMode = LoopMode.Off;
    private bool _isShuffle;
    private bool _isFullscreen;
    private bool _isSeeking;
    private bool _updatingSeekFromVlc;
    private bool _updatingEqFromPreset;
    private bool _isDisposed;
    private bool _isDialogOpen;
    private bool _controlsVisibleInFs = true;
    private float _currentRate = 1.0f;
    private int _savedVolume = 100;
    private readonly Random _rng = new();

    // Classic VLC video state trackers (for cycling shortcuts & checkmarks)
    private int _aspectIdx;
    private int _cropIdx;
    private int _zoomIdx;
    private string _currentDeinterlace = "";
    private AudioOutputChannel _currentStereo = AudioOutputChannel.Stereo;
    private long _audioDelayUs;
    private long _subDelayUs;

    // A-B Loop
    private long _abStartMs = -1;
    private long _abEndMs = -1;

    private static readonly (string Label, string Value)[] AspectOptions =
    {
        ("Default", ""), ("16:9", "16:9"), ("16:10", "16:10"), ("4:3", "4:3"),
        ("5:4", "5:4"), ("1:1", "1:1"), ("2.21:1", "221:100"), ("2.35:1", "235:100"), ("2.39:1", "239:100")
    };

    private static readonly (string Label, string Value)[] CropOptions =
    {
        ("Default", ""), ("16:9", "16:9"), ("16:10", "16:10"), ("4:3", "4:3"),
        ("5:4", "5:4"), ("1:1", "1:1"), ("2.21:1", "221:100"), ("2.35:1", "235:100"), ("2.39:1", "239:100")
    };

    private static readonly (string Label, float Scale, string Tag)[] ZoomOptions =
    {
        ("Fit Window", 0f, "0"), ("1:4 Quarter", 0.25f, "0.25"), ("1:2 Half", 0.5f, "0.5"),
        ("1:1 Original", 1.0f, "1.0"), ("2:1 Double", 2.0f, "2.0")
    };

    private static readonly (string Label, string Mode)[] DeinterlaceOptions =
    {
        ("Off", ""), ("Blend", "blend"), ("Bob", "bob"), ("Discard", "discard"),
        ("Linear", "linear"), ("Mean", "mean"), ("X", "x"), ("Yadif", "yadif"), ("Yadif (2x)", "yadif2x")
    };

    private readonly Slider[] _eqBandSliders = new Slider[10];
    private readonly TextBlock[] _eqBandLabels = new TextBlock[10];
    private Slider? _eqPreampSlider;
    private TextBlock? _eqPreampLabel;

    private readonly DispatcherTimer _fsHideTimer;
    private readonly DispatcherTimer _osdHideTimer;
    private Windows.Foundation.Point _lastPointerPos;

    private static readonly string[] MediaExtensions =
    {
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".m4v", ".mpg", ".mpeg", ".ts", ".m2ts", ".3gp", ".ogv",
        ".mp3", ".flac", ".wav", ".ogg", ".opus", ".aac", ".m4a", ".wma", ".alac", ".aiff"
    };

    private static readonly string[] EqFreqLabels =
        { "PRE", "60", "170", "310", "600", "1K", "3K", "6K", "12K", "14K", "16K" };

    public MainWindow()
    {
        this.InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        _hwnd = WindowNative.GetWindowHandle(this);
        WindowId winId = Win32Interop.GetWindowIdFromWindow(_hwnd);
        _appWindow = AppWindow.GetFromWindowId(winId);
        _overlappedPresenter = _appWindow.Presenter as OverlappedPresenter;
        _appWindow.Resize(new SizeInt32(1180, 740));

        // Official VLC icon + classic Christmas Santa-hat cone Easter egg (QT_XMAS_JOKE_DAY = 354)
        bool isXmas = DateTime.Now.DayOfYear >= 354;
        string coneFile = isXmas ? "vlc_xmas.png" : "vlc_cone.png";
        string icoFile  = isXmas ? "vlc_xmas.ico" : "vlc_cone.ico";
        var coneUri = new BitmapImage(new Uri($"ms-appx:///Assets/{coneFile}"));
        TitleBarCone.Source = coneUri;
        IdleCone.Source = coneUri;

        string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", icoFile);
        if (File.Exists(iconPath))
            _appWindow.SetIcon(iconPath);
        _appWindow.Title = "VLC media player";

        PlaylistView.ItemsSource = _visibleItems;
        LoadRecentMedia();
        LoadSettings();
        BuildEqualizerUi();

        _fsHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
        _fsHideTimer.Tick += (_, _) =>
        {
            if (_isFullscreen && _mediaPlayer?.IsPlaying == true)
                SetFullscreenControlsVisible(false);
            _fsHideTimer.Stop();
        };

        _dwmTransitionRestoreTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _dwmTransitionRestoreTimer.Tick += (_, _) =>
        {
            SetDwmTransitionsDisabled(false);
            _dwmTransitionRestoreTimer.Stop();
        };

        RootGrid.ActualThemeChanged += (_, _) =>
        {
            if (_isFullscreen)
                ControlBar.Background = GetThemeBrush("FullscreenControlBarBrush");
        };

        _osdHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.3) };
        _osdHideTimer.Tick += (_, _) =>
        {
            OsdBadge.Opacity = 0;
            _osdHideTimer.Stop();
        };

        // Use PreviewKeyDown so A/C/V/B/Z/G/H/J/K/Space/Arrows intercept before Buttons/Sliders double-handle them;
        // attach RightTapped with handledEventsToo=true so SwapChainPanel never swallows right-clicks.
        RootGrid.Loaded += (_, _) => UpdateTitleBarInsets();
        RootGrid.SizeChanged += (_, _) => UpdateTitleBarInsets();
        RootGrid.PreviewKeyDown += RootGrid_PreviewKeyDown;
        VideoHost.AddHandler(UIElement.RightTappedEvent, new RightTappedEventHandler(VideoHost_RightTapped), true);
        SeekSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(SeekSlider_PointerPressed), true);
        SeekSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(SeekSlider_PointerReleased), true);
        SeekRowGrid.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(SeekRow_PointerWheelChanged), true);
        VolumeSlider.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(Volume_PointerWheelChanged), true);
        MuteBtn.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(Volume_PointerWheelChanged), true);
        VolumePercentText.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(Volume_PointerWheelChanged), true);

        this.Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated)
                SetCursorHidden(false);
        };
        this.Closed += MainWindow_Closed;
    }

    private static void Log(string msg)
    {
        try
        {
            File.AppendAllText(
                Path.Combine(AppContext.BaseDirectory, "vlc_debug.log"),
                $"[{DateTime.Now:HH:mm:ss.fff}] {msg}\r\n");
        }
        catch { }
    }

    // ==================== LIBVLC INITIALIZATION ====================
    private void VideoView_Initialized(object sender, InitializedEventArgs e)
    {
        if (_libVLC != null) return;
        try
        {
            string libVlcDir = Path.Combine(AppContext.BaseDirectory, "libvlc", "win-x64");
            if (Directory.Exists(libVlcDir))
                Core.Initialize(libVlcDir);
            else
                Core.Initialize();

            var opts = new List<string>();
            if (e.SwapChainOptions != null) opts.AddRange(e.SwapChainOptions);
            opts.Add("--no-osd");
            _libVLC = new LibVLC(opts.ToArray());

            _mediaPlayer = new MediaPlayer(_libVLC) { Volume = 100 };
            VideoView.MediaPlayer = _mediaPlayer;

            _equalizer = new Equalizer();
            for (uint i = 0; i < _equalizer.PresetCount; i++)
                EqPresetCombo.Items.Add(_equalizer.PresetName(i));
            if (EqPresetCombo.Items.Count > 0)
                EqPresetCombo.SelectedIndex = 0;

            _mediaPlayer.Playing += (_, _) => DispatcherQueue.TryEnqueue(OnPlaying);
            _mediaPlayer.Paused += (_, _) => DispatcherQueue.TryEnqueue(OnPaused);
            _mediaPlayer.Stopped += (_, _) => DispatcherQueue.TryEnqueue(OnStopped);
            _mediaPlayer.EndReached += (_, _) => DispatcherQueue.TryEnqueue(OnEndReached);
            _mediaPlayer.LengthChanged += (_, args) => DispatcherQueue.TryEnqueue(() => OnLengthChanged(args.Length));
            _mediaPlayer.TimeChanged += (_, args) => DispatcherQueue.TryEnqueue(() => OnTimeChanged(args.Time));
            _mediaPlayer.ESAdded += (_, _) => DispatcherQueue.TryEnqueue(RefreshAllDynamicMenus);
            _mediaPlayer.ESDeleted += (_, _) => DispatcherQueue.TryEnqueue(RefreshAllDynamicMenus);
            _mediaPlayer.ChapterChanged += (_, _) => DispatcherQueue.TryEnqueue(RefreshTitleChapterMenus);
            _mediaPlayer.TitleChanged += (_, _) => DispatcherQueue.TryEnqueue(RefreshTitleChapterMenus);
            _mediaPlayer.EncounteredError += (_, _) => DispatcherQueue.TryEnqueue(() => ShowOsd("Playback error"));

            RefreshAudioDeviceMenu();

            var cliArgs = Environment.GetCommandLineArgs().Skip(1).Where(a => !string.IsNullOrWhiteSpace(a)).ToList();
            if (cliArgs.Count > 0)
                AddSourcesAndPlay(cliArgs, playFirst: true);
        }
        catch (Exception ex)
        {
            Log($"INIT FAILED: {ex}");
            ShowOsd($"LibVLC init failed: {ex.Message}");
        }
    }

    // ==================== PLAYBACK EVENTS ====================
    private void ShowIdleScreen(bool show)
    {
        var vis = show ? Visibility.Visible : Visibility.Collapsed;
        VideoMask.Visibility = vis;
        IdleEmblem.Visibility = vis;
    }

    private void OnPlaying()
    {
        PlayPauseIcon.Glyph = "\uE769";
        MenuPlayPause.Text = "Pause";
        ShowIdleScreen((_mediaPlayer?.VideoTrackCount ?? 0) <= 0);
        if (_isFullscreen && _controlsVisibleInFs)
        {
            _fsHideTimer.Stop();
            _fsHideTimer.Start();
        }
        RefreshAllDynamicMenus();
        UpdateTitle();
    }

    private void OnPaused()
    {
        PlayPauseIcon.Glyph = "\uE768";
        MenuPlayPause.Text = "Play";
        _fsHideTimer.Stop();
        if (_isFullscreen) SetFullscreenControlsVisible(true);
    }

    private void OnStopped()
    {
        PlayPauseIcon.Glyph = "\uE768";
        MenuPlayPause.Text = "Play";
        ShowIdleScreen(true);
        ElapsedText.Text = "00:00";
        UpdateDurationText(0, 0);
        _updatingSeekFromVlc = true;
        SeekSlider.Value = 0;
        _updatingSeekFromVlc = false;
        SetWindowTitle(null);
        _abStartMs = -1;
        _abEndMs = -1;
        MenuABLoop.Text = "A→B Loop: Set Point A";
    }

    private void OnEndReached()
    {
        if (_isDisposed) return;
        if (_loopMode == LoopMode.One && _currentItem != null)
        {
            PlayItem(_currentItem);
            return;
        }
        PlayNextInternal(fromEndReached: true);
    }

    private void OnLengthChanged(long lengthMs)
    {
        if (lengthMs <= 0) return;
        UpdateDurationText(_mediaPlayer?.Time ?? 0, lengthMs);
        if (_currentItem != null)
            _currentItem.DurationText = FormatTime(lengthMs);
        if (_mediaPlayer?.VideoTrackCount > 0 && _mediaPlayer.IsPlaying)
            ShowIdleScreen(false);
        RefreshTitleChapterMenus();
    }

    private void OnTimeChanged(long timeMs)
    {
        if (_mediaPlayer == null) return;

        // Enforce A-B Loop
        if (_abStartMs >= 0 && _abEndMs > _abStartMs && timeMs >= _abEndMs)
        {
            _mediaPlayer.Time = _abStartMs;
            return;
        }

        if (_isSeeking) return;
        ElapsedText.Text = FormatTime(timeMs);
        long len = _mediaPlayer.Length;
        if (len > 0)
        {
            UpdateDurationText(timeMs, len);
            _updatingSeekFromVlc = true;
            SeekSlider.Value = Math.Clamp((double)timeMs / len * 1000.0, 0, 1000);
            _updatingSeekFromVlc = false;
        }
        if (_mediaPlayer.VideoTrackCount > 0 && _mediaPlayer.IsPlaying && IdleEmblem.Visibility == Visibility.Visible)
            ShowIdleScreen(false);
    }

    private void UpdateDurationText(long timeMs, long lengthMs)
    {
        if (lengthMs <= 0)
        {
            DurationText.Text = _showRemainingTime ? "−00:00" : "00:00";
            return;
        }
        if (_showRemainingTime)
        {
            long rem = Math.Max(0, lengthMs - Math.Max(0, timeMs));
            DurationText.Text = $"−{FormatTime(rem)}";
        }
        else
        {
            DurationText.Text = FormatTime(lengthMs);
        }
    }

    private void DurationBtn_Click(object sender, RoutedEventArgs e)
    {
        _showRemainingTime = !_showRemainingTime;
        ToolTipService.SetToolTip(
            DurationBtn,
            _showRemainingTime
                ? "Remaining time (click for total)"
                : "Total time (click for remaining)");
        UpdateDurationText(_mediaPlayer?.Time ?? 0, _mediaPlayer?.Length ?? 0);
        SaveSettings();
    }

    private void UpdateTitleBarInsets()
    {
        try
        {
            double scale = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;
            if (scale <= 0) scale = 1.0;
            double leftDip = 14;
            double rightDip = 152;
            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                double li = _appWindow.TitleBar.LeftInset / scale;
                double ri = _appWindow.TitleBar.RightInset / scale;
                if (li > 0) leftDip = li + 8;
                if (ri > 0) rightDip = ri + 12;
            }
            AppTitleBar.Padding = new Thickness(leftDip, 0, rightDip, 0);
            UpdateTitleDisplay();
        }
        catch { }
    }

    private void UpdateTitle() => SetWindowTitle(_currentItem?.Title);

    private void SetWindowTitle(string? videoTitle)
    {
        _activeWindowVideoTitle = string.IsNullOrWhiteSpace(videoTitle) ? null : videoTitle;
        _appWindow.Title = _activeWindowVideoTitle != null
            ? $"{_activeWindowVideoTitle} - VLC media player"
            : "VLC media player";
        UpdateTitleDisplay();
    }

    private void UpdateTitleDisplay()
    {
        const string suffix = " - VLC media player";
        string full = _activeWindowVideoTitle != null ? $"{_activeWindowVideoTitle}{suffix}" : "VLC media player";

        double barWidth = AppTitleBar.ActualWidth;
        if (barWidth <= 0)
        {
            TitleBarText.Text = full;
            return;
        }

        double coneWidth = TitleBarCone.ActualWidth > 0 ? TitleBarCone.ActualWidth : TitleBarCone.Width;
        double maxWidth = barWidth - AppTitleBar.Padding.Left - AppTitleBar.Padding.Right - coneWidth - 11;
        if (maxWidth <= 24 || MeasureTitleWidth(full) <= maxWidth)
        {
            TitleBarText.Text = full;
            return;
        }

        // Prefer middle-ellipsis inside the video filename while keeping " - VLC media player" readable
        if (_activeWindowVideoTitle != null)
        {
            double suffixWidth = MeasureTitleWidth(suffix);
            double videoBudget = maxWidth - suffixWidth;
            if (videoBudget >= 70)
            {
                string trimmedVideo = MiddleEllipsize(_activeWindowVideoTitle, videoBudget);
                TitleBarText.Text = $"{trimmedVideo}{suffix}";
                return;
            }
        }

        TitleBarText.Text = MiddleEllipsize(full, maxWidth);
    }

    private string MiddleEllipsize(string text, double maxWidth)
    {
        if (string.IsNullOrEmpty(text) || MeasureTitleWidth(text) <= maxWidth)
            return text;

        const string ellipsis = "...";
        if (text.Length <= 4 || MeasureTitleWidth(ellipsis) >= maxWidth)
            return ellipsis;

        int lo = 2;
        int hi = text.Length - 1;
        string best = ellipsis;

        while (lo <= hi)
        {
            int keep = (lo + hi) / 2;
            int headLen = Math.Max(1, (int)Math.Ceiling(keep * 0.56));
            int tailLen = keep - headLen;
            if (tailLen < 1) { tailLen = 1; headLen = Math.Max(1, keep - 1); }

            string candidate = text.Substring(0, headLen) + ellipsis + text.Substring(text.Length - tailLen);
            if (MeasureTitleWidth(candidate) <= maxWidth)
            {
                best = candidate;
                lo = keep + 1;
            }
            else
            {
                hi = keep - 1;
            }
        }

        return best;
    }

    private double MeasureTitleWidth(string text)
    {
        _titleMeasureBlock ??= new TextBlock
        {
            FontFamily = TitleBarText.FontFamily,
            FontSize = TitleBarText.FontSize,
            FontWeight = TitleBarText.FontWeight,
            FontStyle = TitleBarText.FontStyle
        };
        _titleMeasureBlock.Text = text;
        _titleMeasureBlock.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        return _titleMeasureBlock.DesiredSize.Width;
    }

    // ==================== RECENT MEDIA (stored inside portable folder) ====================
    private void LoadRecentMedia()
    {
        try
        {
            if (File.Exists(RecentFilePath))
            {
                _recentMedia.Clear();
                _recentMedia.AddRange(File.ReadAllLines(RecentFilePath).Where(l => !string.IsNullOrWhiteSpace(l)).Take(10));
            }
        }
        catch { }
        RefreshRecentMediaMenu();
    }

    private void RecordRecentMedia(string source)
    {
        _recentMedia.RemoveAll(r => string.Equals(r, source, StringComparison.OrdinalIgnoreCase));
        _recentMedia.Insert(0, source);
        if (_recentMedia.Count > 10) _recentMedia.RemoveRange(10, _recentMedia.Count - 10);
        try { File.WriteAllLines(RecentFilePath, _recentMedia); } catch { }
        RefreshRecentMediaMenu();
    }

    private void RefreshRecentMediaMenu()
    {
        RecentMediaMenu.Items.Clear();
        if (_recentMedia.Count == 0)
        {
            RecentMediaMenu.Items.Add(new MenuFlyoutItem { Text = "No recent media", IsEnabled = false });
            return;
        }
        foreach (string path in _recentMedia)
        {
            string display = path.Contains("://", StringComparison.Ordinal) ? path : Path.GetFileName(path);
            var mi = new MenuFlyoutItem { Text = display, Tag = path };
            mi.Click += (s, _) =>
            {
                if (s is MenuFlyoutItem item && item.Tag is string src)
                    AddSourcesAndPlay(new[] { src }, playFirst: true);
            };
            RecentMediaMenu.Items.Add(mi);
        }
        RecentMediaMenu.Items.Add(new MenuFlyoutSeparator());
        var clear = new MenuFlyoutItem { Text = "Clear Recent Media" };
        clear.Click += (_, _) =>
        {
            _recentMedia.Clear();
            try { if (File.Exists(RecentFilePath)) File.Delete(RecentFilePath); } catch { }
            RefreshRecentMediaMenu();
        };
        RecentMediaMenu.Items.Add(clear);
    }

    // ==================== PLAYLIST & MEDIA LOADING ====================
    private void AddSourcesAndPlay(IEnumerable<string> sources, bool playFirst)
    {
        PlaylistItem? firstAdded = null;
        foreach (string src in sources)
        {
            if (string.IsNullOrWhiteSpace(src)) continue;
            string title = src.Contains("://", StringComparison.Ordinal) ? src : Path.GetFileName(src);
            var item = new PlaylistItem { Title = title, Source = src };
            _allItems.Add(item);
            firstAdded ??= item;
        }
        ApplyPlaylistFilter();
        if (playFirst && firstAdded != null)
            PlayItem(firstAdded);
    }

    private void PlayItem(PlaylistItem item)
    {
        if (_libVLC == null || _mediaPlayer == null)
        {
            ShowOsd("Video engine not ready");
            return;
        }

        foreach (var it in _allItems) it.IsPlaying = false;
        _currentItem = item;
        _currentIndex = _allItems.IndexOf(item);
        item.IsPlaying = true;
        PlaylistView.SelectedItem = item;
        _audioDelayUs = 0;
        _subDelayUs = 0;
        _abStartMs = -1;
        _abEndMs = -1;
        MenuABLoop.Text = "A→B Loop: Set Point A";

        using var media = item.IsNetworkUri
            ? new Media(_libVLC, new Uri(item.Source))
            : new Media(_libVLC, item.Source, FromType.FromPath);
        _mediaPlayer.Play(media);
        _mediaPlayer.SetRate(_currentRate);
        RecordRecentMedia(item.Source);
        UpdateTitle();
    }

    private void PlayNextInternal(bool fromEndReached)
    {
        if (_allItems.Count == 0) return;
        if (_isShuffle && _allItems.Count > 1)
        {
            int next;
            do { next = _rng.Next(_allItems.Count); } while (next == _currentIndex);
            PlayItem(_allItems[next]);
            return;
        }
        int target = _currentIndex + 1;
        if (target >= _allItems.Count)
        {
            if (_loopMode == LoopMode.All || !fromEndReached) target = 0;
            else { ShowIdleScreen(true); _mediaPlayer?.Stop(); return; }
        }
        PlayItem(_allItems[target]);
    }

    private void ApplyPlaylistFilter()
    {
        string q = PlaylistSearchBox.Text?.Trim() ?? string.Empty;
        _visibleItems.Clear();
        foreach (var item in _allItems)
            if (string.IsNullOrEmpty(q) || item.Title.Contains(q, StringComparison.OrdinalIgnoreCase))
                _visibleItems.Add(item);
    }

    // ==================== PICKERS, M3U PLAYLIST & DISC ====================
    private FileOpenPicker CreateFilePicker(params string[] exts)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.VideosLibrary };
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        foreach (string ext in exts) picker.FileTypeFilter.Add(ext);
        return picker;
    }

    private async void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        var file = await CreateFilePicker(MediaExtensions.Append("*").ToArray()).PickSingleFileAsync();
        if (file != null) AddSourcesAndPlay(new[] { file.Path }, playFirst: true);
    }

    private async void OpenMultipleFiles_Click(object sender, RoutedEventArgs e)
    {
        var files = await CreateFilePicker(MediaExtensions.Append("*").ToArray()).PickMultipleFilesAsync();
        if (files != null && files.Count > 0)
            AddSourcesAndPlay(files.Select(f => f.Path), playFirst: _mediaPlayer?.IsPlaying != true);
    }

    private async void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.VideosLibrary };
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add("*");
        var folder = await picker.PickSingleFolderAsync();
        if (folder == null) return;
        var files = Directory.EnumerateFiles(folder.Path, "*.*", SearchOption.TopDirectoryOnly)
            .Where(f => MediaExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        if (files.Count > 0) AddSourcesAndPlay(files, playFirst: _mediaPlayer?.IsPlaying != true);
    }

    private async void OpenDisc_Click(object sender, RoutedEventArgs e)
    {
        var input = new TextBox { Text = "dvd:///D:/", PlaceholderText = "dvd:///D:/ or bluray:///D:/", Width = 360 };
        if (await ShowDialogAsync("Open Disc", input, "Play", "Cancel") == ContentDialogResult.Primary
            && !string.IsNullOrWhiteSpace(input.Text))
            AddSourcesAndPlay(new[] { input.Text.Trim() }, playFirst: true);
    }

    private async void OpenNetwork_Click(object sender, RoutedEventArgs e)
    {
        var input = new TextBox { PlaceholderText = "https://... or rtsp://... or http://...", Width = 380 };
        if (await ShowDialogAsync("Open Network Stream", input, "Play", "Cancel") == ContentDialogResult.Primary
            && !string.IsNullOrWhiteSpace(input.Text))
            AddSourcesAndPlay(new[] { input.Text.Trim() }, playFirst: true);
    }

    private async void SavePlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (_allItems.Count == 0) { ShowOsd("Playlist is empty"); return; }
        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.MusicLibrary,
            SuggestedFileName = "playlist"
        };
        picker.FileTypeChoices.Add("M3U Playlist", new List<string> { ".m3u" });
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        var file = await picker.PickSaveFileAsync();
        if (file == null) return;
        var lines = new List<string> { "#EXTM3U" };
        foreach (var it in _allItems)
        {
            lines.Add($"#EXTINF:-1,{it.Title}");
            lines.Add(it.Source);
        }
        await File.WriteAllLinesAsync(file.Path, lines);
        ShowOsd("Playlist saved");
    }

    private async void LoadPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var file = await CreateFilePicker(".m3u", ".m3u8", ".pls").PickSingleFileAsync();
        if (file == null) return;
        var entries = (await File.ReadAllLinesAsync(file.Path))
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrEmpty(l) && !l.StartsWith('#'))
            .ToList();
        if (entries.Count > 0)
            AddSourcesAndPlay(entries, playFirst: _mediaPlayer?.IsPlaying != true);
    }

    private async void AddSubtitle_Click(object sender, RoutedEventArgs e)
    {
        if (_mediaPlayer == null) return;
        var file = await CreateFilePicker(".srt", ".ass", ".ssa", ".sub", ".vtt", "*").PickSingleFileAsync();
        if (file != null)
        {
            _mediaPlayer.AddSlave(MediaSlaveType.Subtitle, new Uri(file.Path).AbsoluteUri, true);
            ShowOsd($"Subtitle: {file.Name}");
            RefreshAllDynamicMenus();
        }
    }

    // ==================== DRAG & DROP ====================
    private void RootGrid_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
            e.AcceptedOperation = DataPackageOperation.Copy;
    }

    private async void RootGrid_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        var mediaPaths = new List<string>();
        foreach (var si in items)
        {
            if (si is StorageFile f)
            {
                string ext = Path.GetExtension(f.Path).ToLowerInvariant();
                if (ext is ".srt" or ".ass" or ".ssa" or ".sub" or ".vtt")
                {
                    _mediaPlayer?.AddSlave(MediaSlaveType.Subtitle, new Uri(f.Path).AbsoluteUri, true);
                    ShowOsd($"Subtitle loaded: {f.Name}");
                }
                else mediaPaths.Add(f.Path);
            }
            else if (si is StorageFolder dir)
            {
                mediaPaths.AddRange(Directory.EnumerateFiles(dir.Path, "*.*", SearchOption.TopDirectoryOnly)
                    .Where(p => MediaExtensions.Contains(Path.GetExtension(p).ToLowerInvariant()))
                    .OrderBy(p => p));
            }
        }
        if (mediaPaths.Count > 0) AddSourcesAndPlay(mediaPaths, playFirst: true);
    }

    // ==================== RIGHT-CLICK CONTEXT MENU (Full Classic VLC!) ====================
    private void VideoHost_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        SetCursorHidden(false);
        _fsHideTimer.Stop();
        var menu = BuildVideoContextMenu();
        menu.Opened += (_, _) => _fsHideTimer.Stop();
        menu.Closed += (_, _) =>
        {
            if (_isFullscreen && _mediaPlayer?.IsPlaying == true)
                _fsHideTimer.Start();
        };
        menu.ShowAt(VideoHost, e.GetPosition(VideoHost));
        e.Handled = true;
    }

    private MenuFlyout BuildVideoContextMenu()
    {
        var menu = new MenuFlyout();

        // Transport
        bool playing = _mediaPlayer?.IsPlaying == true;
        menu.Items.Add(MakeItem(playing ? "Pause" : "Play", playing ? "\uE769" : "\uE768", PlayPause_Click));
        menu.Items.Add(MakeItem("Stop", "\uE71A", Stop_Click));
        menu.Items.Add(MakeItem("Previous", "\uE892", Prev_Click));
        menu.Items.Add(MakeItem("Next", "\uE893", Next_Click));
        menu.Items.Add(new MenuFlyoutSeparator());

        // Playback submenu
        var playbackSub = new MenuFlyoutSubItem { Text = "Playback" };
        playbackSub.Items.Add(BuildTitleSubmenu());
        playbackSub.Items.Add(BuildChapterSubmenu());
        playbackSub.Items.Add(new MenuFlyoutSeparator());
        playbackSub.Items.Add(MakeItem("Faster (+0.25×)", null, SpeedFaster_Click));
        playbackSub.Items.Add(MakeItem("Normal (1.00×)", null, SpeedReset_Click));
        playbackSub.Items.Add(MakeItem("Slower (−0.25×)", null, SpeedSlower_Click));
        playbackSub.Items.Add(new MenuFlyoutSeparator());
        playbackSub.Items.Add(MakeItem("Jump +10s", null, JumpForward_Click));
        playbackSub.Items.Add(MakeItem("Jump −10s", null, JumpBackward_Click));
        playbackSub.Items.Add(MakeItem("Go to Time...", null, GoToTime_Click));
        playbackSub.Items.Add(MakeItem(MenuABLoop.Text, null, ABLoop_Click));
        playbackSub.Items.Add(MakeItem("Next Frame", null, NextFrame_Click));
        menu.Items.Add(playbackSub);

        // Audio submenu
        var audioSub = new MenuFlyoutSubItem { Text = "Audio" };
        audioSub.Items.Add(CloneTrackSubmenu("Audio Track", _mediaPlayer?.AudioTrackDescription, _mediaPlayer?.AudioTrack ?? -1, id => { _mediaPlayer?.SetAudioTrack(id); RefreshAllDynamicMenus(); }));
        audioSub.Items.Add(BuildAudioDeviceSubmenu());
        audioSub.Items.Add(BuildStereoSubmenu());
        audioSub.Items.Add(new MenuFlyoutSeparator());
        audioSub.Items.Add(MakeItem("Delay +50 ms", null, AudioDelayPlus_Click));
        audioSub.Items.Add(MakeItem("Delay −50 ms", null, AudioDelayMinus_Click));
        audioSub.Items.Add(MakeItem("Reset Delay (0 ms)", null, AudioDelayReset_Click));
        audioSub.Items.Add(new MenuFlyoutSeparator());
        audioSub.Items.Add(MakeItem("Volume +5%", null, VolUp_Click));
        audioSub.Items.Add(MakeItem("Volume −5%", null, VolDown_Click));
        audioSub.Items.Add(MakeItem(_mediaPlayer?.Mute == true ? "Unmute" : "Mute", "\uE74F", Mute_Click));
        audioSub.Items.Add(MakeItem("Audio Equalizer...", "\uE9E9", ToggleEqualizer_Click));
        menu.Items.Add(audioSub);

        // Video submenu (no icons mixed with tick marks; toggles grouped at the end)
        var videoSub = new MenuFlyoutSubItem { Text = "Video" };
        videoSub.Items.Add(CloneTrackSubmenu("Video Track", _mediaPlayer?.VideoTrackDescription, _mediaPlayer?.VideoTrack ?? -1, id => { _mediaPlayer?.SetVideoTrack(id); RefreshAllDynamicMenus(); }));
        videoSub.Items.Add(BuildZoomSubmenu());
        videoSub.Items.Add(BuildAspectSubmenu());
        videoSub.Items.Add(BuildCropSubmenu());
        videoSub.Items.Add(BuildDeinterlaceSubmenu());
        videoSub.Items.Add(new MenuFlyoutSeparator());
        videoSub.Items.Add(MakeItem("Take Snapshot", null, Snapshot_Click));
        videoSub.Items.Add(new MenuFlyoutSeparator());
        var aotToggle = new ToggleMenuFlyoutItem { Text = "Always on Top", IsChecked = _overlappedPresenter?.IsAlwaysOnTop == true };
        aotToggle.Click += (_, _) => { MenuAlwaysOnTop.IsChecked = aotToggle.IsChecked; ToggleAlwaysOnTop_Click(this, new RoutedEventArgs()); };
        videoSub.Items.Add(aotToggle);
        menu.Items.Add(videoSub);

        // Subtitle submenu
        var subSub = new MenuFlyoutSubItem { Text = "Subtitle" };
        subSub.Items.Add(MakeItem("Add Subtitle File...", "\uE8E5", AddSubtitle_Click));
        subSub.Items.Add(CloneTrackSubmenu("Sub Track", _mediaPlayer?.SpuDescription, _mediaPlayer?.Spu ?? -1, id => { _mediaPlayer?.SetSpu(id); RefreshAllDynamicMenus(); }));
        subSub.Items.Add(new MenuFlyoutSeparator());
        subSub.Items.Add(MakeItem("Delay +50 ms", null, SubDelayPlus_Click));
        subSub.Items.Add(MakeItem("Delay −50 ms", null, SubDelayMinus_Click));
        subSub.Items.Add(MakeItem("Reset Delay (0 ms)", null, SubDelayReset_Click));
        menu.Items.Add(subSub);

        menu.Items.Add(new MenuFlyoutSeparator());

        // Root menu keeps icons with zero ticks; pure tick-mark toggles live in View submenu
        menu.Items.Add(MakeItem(
            _isFullscreen ? "Leave Fullscreen" : "Fullscreen",
            _isFullscreen ? "\uE73F" : "\uE740",
            (_, _) => SetFullscreen(!_isFullscreen)));

        var viewSub = new MenuFlyoutSubItem { Text = "View" };
        var plToggle = new ToggleMenuFlyoutItem { Text = "Playlist", IsChecked = PlaylistSplitView.IsPaneOpen };
        plToggle.Click += TogglePlaylist_Click;
        viewSub.Items.Add(plToggle);

        var minToggle = new ToggleMenuFlyoutItem { Text = "Minimal Interface", IsChecked = MenuMinimal.IsChecked };
        minToggle.Click += (_, _) => { MenuMinimal.IsChecked = minToggle.IsChecked; ToggleMinimal_Click(this, new RoutedEventArgs()); };
        viewSub.Items.Add(minToggle);

        var denseToggle = new ToggleMenuFlyoutItem { Text = "Dense Interface", IsChecked = _isDense };
        denseToggle.Click += (_, _) => SetDense(!_isDense, showOsd: true);
        viewSub.Items.Add(denseToggle);

        var viewAotToggle = new ToggleMenuFlyoutItem { Text = "Always on Top", IsChecked = _overlappedPresenter?.IsAlwaysOnTop == true };
        viewAotToggle.Click += (_, _) => { MenuAlwaysOnTop.IsChecked = viewAotToggle.IsChecked; ToggleAlwaysOnTop_Click(this, new RoutedEventArgs()); };
        viewSub.Items.Add(viewAotToggle);
        menu.Items.Add(viewSub);

        menu.Items.Add(MakeItem("Track Synchronization...", "\uE823", TrackSync_Click));
        menu.Items.Add(MakeItem("Media Information...", "\uE946", MediaInfo_Click));

        menu.Items.Add(new MenuFlyoutSeparator());

        var openSub = new MenuFlyoutSubItem { Text = "Open Media" };
        openSub.Items.Add(MakeItem("Open File...", "\uE8E5", OpenFile_Click));
        openSub.Items.Add(MakeItem("Open Folder...", "\uE8B7", OpenFolder_Click));
        openSub.Items.Add(MakeItem("Open Disc...", "\uE958", OpenDisc_Click));
        openSub.Items.Add(MakeItem("Open Network Stream...", "\uE774", OpenNetwork_Click));
        openSub.Items.Add(new MenuFlyoutSeparator());
        openSub.Items.Add(BuildRecentSubmenu());
        menu.Items.Add(openSub);

        menu.Items.Add(MakeItem("Quit", "\uE7E8", Quit_Click));
        return menu;
    }

    private MenuFlyoutSubItem BuildTitleSubmenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "Title" };
        var titles = _mediaPlayer?.TitleDescription;
        if (titles == null || titles.Length == 0)
        {
            sub.Items.Add(new MenuFlyoutItem { Text = "No titles", IsEnabled = false });
            return sub;
        }
        for (int i = 0; i < titles.Length; i++)
        {
            int idx = i;
            string name = string.IsNullOrWhiteSpace(titles[i].Name) ? $"Title {i + 1}" : titles[i].Name;
            var mi = new ToggleMenuFlyoutItem { Text = name, IsChecked = _mediaPlayer!.Title == i };
            mi.Click += (_, _) => { _mediaPlayer.Title = idx; ShowOsd(name); RefreshTitleChapterMenus(); };
            sub.Items.Add(mi);
        }
        return sub;
    }

    private MenuFlyoutSubItem BuildChapterSubmenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "Chapter" };
        int titleIdx = _mediaPlayer != null ? (_mediaPlayer.Title >= 0 ? _mediaPlayer.Title : 0) : -1;
        var chapters = (_mediaPlayer != null && titleIdx >= 0 && _mediaPlayer.ChapterCount > 0)
            ? _mediaPlayer.ChapterDescription(titleIdx) : null;
        if (chapters == null || chapters.Length == 0)
        {
            sub.Items.Add(new MenuFlyoutItem { Text = "No chapters", IsEnabled = false });
            return sub;
        }
        for (int i = 0; i < chapters.Length; i++)
        {
            int idx = i;
            string name = string.IsNullOrWhiteSpace(chapters[i].Name) ? $"Chapter {i + 1}" : chapters[i].Name;
            var mi = new ToggleMenuFlyoutItem { Text = name, IsChecked = _mediaPlayer!.Chapter == i };
            mi.Click += (_, _) => { _mediaPlayer.Chapter = idx; ShowOsd(name); RefreshTitleChapterMenus(); };
            sub.Items.Add(mi);
        }
        return sub;
    }

    private MenuFlyoutSubItem BuildAudioDeviceSubmenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "Audio Device" };
        try
        {
            var devices = _mediaPlayer?.AudioOutputDeviceEnum;
            string? current = _mediaPlayer?.OutputDevice;
            if (devices == null || devices.Length == 0)
            {
                sub.Items.Add(new MenuFlyoutItem { Text = "Default", IsEnabled = false });
                return sub;
            }
            foreach (var dev in devices)
            {
                string devId = dev.DeviceIdentifier;
                string desc = string.IsNullOrWhiteSpace(dev.Description) ? devId : dev.Description;
                var mi = new ToggleMenuFlyoutItem { Text = desc, IsChecked = devId == current };
                mi.Click += (_, _) => { _mediaPlayer?.SetOutputDevice(devId); ShowOsd($"Audio: {desc}"); RefreshAudioDeviceMenu(); };
                sub.Items.Add(mi);
            }
        }
        catch
        {
            sub.Items.Add(new MenuFlyoutItem { Text = "Default", IsEnabled = false });
        }
        return sub;
    }

    private MenuFlyoutSubItem BuildRecentSubmenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "Open Recent Media" };
        if (_recentMedia.Count == 0)
        {
            sub.Items.Add(new MenuFlyoutItem { Text = "No recent media", IsEnabled = false });
            return sub;
        }
        foreach (string path in _recentMedia)
        {
            string display = path.Contains("://", StringComparison.Ordinal) ? path : Path.GetFileName(path);
            string src = path;
            var mi = new MenuFlyoutItem { Text = display };
            mi.Click += (_, _) => AddSourcesAndPlay(new[] { src }, playFirst: true);
            sub.Items.Add(mi);
        }
        return sub;
    }

    private static MenuFlyoutItem MakeItem(string text, string? glyph, RoutedEventHandler handler)
    {
        var item = new MenuFlyoutItem { Text = text };
        if (glyph != null) item.Icon = new FontIcon { Glyph = glyph };
        item.Click += handler;
        return item;
    }

    private MenuFlyoutSubItem CloneTrackSubmenu(string title, TrackDescription[]? tracks, int activeId, Action<int> onPick)
    {
        var sub = new MenuFlyoutSubItem { Text = title };
        if (tracks == null || tracks.Length == 0)
        {
            sub.Items.Add(new MenuFlyoutItem { Text = "None", IsEnabled = false });
            return sub;
        }
        foreach (var tr in tracks)
        {
            var mi = new ToggleMenuFlyoutItem { Text = tr.Name, IsChecked = tr.Id == activeId };
            int id = tr.Id;
            mi.Click += (_, _) => { onPick(id); ShowOsd($"{title.Split(' ')[0]}: {tr.Name}"); };
            sub.Items.Add(mi);
        }
        return sub;
    }

    private MenuFlyoutSubItem BuildAspectSubmenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "Aspect Ratio" };
        for (int i = 0; i < AspectOptions.Length; i++)
        {
            int idx = i;
            var mi = new ToggleMenuFlyoutItem { Text = AspectOptions[i].Label, IsChecked = idx == _aspectIdx };
            mi.Click += (_, _) => ApplyAspect(idx);
            sub.Items.Add(mi);
        }
        return sub;
    }

    private MenuFlyoutSubItem BuildCropSubmenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "Crop" };
        for (int i = 0; i < CropOptions.Length; i++)
        {
            int idx = i;
            var mi = new ToggleMenuFlyoutItem { Text = CropOptions[i].Label, IsChecked = idx == _cropIdx };
            mi.Click += (_, _) => ApplyCrop(idx);
            sub.Items.Add(mi);
        }
        return sub;
    }

    private MenuFlyoutSubItem BuildZoomSubmenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "Zoom" };
        for (int i = 0; i < ZoomOptions.Length; i++)
        {
            int idx = i;
            var mi = new ToggleMenuFlyoutItem { Text = ZoomOptions[i].Label, IsChecked = idx == _zoomIdx };
            mi.Click += (_, _) => ApplyZoom(idx);
            sub.Items.Add(mi);
        }
        return sub;
    }

    private MenuFlyoutSubItem BuildDeinterlaceSubmenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "Deinterlace" };
        foreach (var opt in DeinterlaceOptions)
        {
            string mode = opt.Mode, label = opt.Label;
            var mi = new ToggleMenuFlyoutItem { Text = label, IsChecked = mode == _currentDeinterlace };
            mi.Click += (_, _) => ApplyDeinterlace(mode, label);
            sub.Items.Add(mi);
        }
        return sub;
    }

    private MenuFlyoutSubItem BuildStereoSubmenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "Stereo Mode" };
        var opts = new[] {
            ("Stereo", AudioOutputChannel.Stereo), ("Reverse Stereo", AudioOutputChannel.RStereo),
            ("Left", AudioOutputChannel.Left), ("Right", AudioOutputChannel.Right),
            ("Dolby Surround", AudioOutputChannel.Dolbys)
        };
        foreach (var o in opts)
        {
            var mi = new ToggleMenuFlyoutItem { Text = o.Item1, IsChecked = o.Item2 == _currentStereo };
            var ch = o.Item2; string lbl = o.Item1;
            mi.Click += (_, _) =>
            {
                _currentStereo = ch;
                _mediaPlayer?.SetChannel(ch);
                SyncRadioGroup(StereoModeMenu, ch.ToString());
                ShowOsd($"Stereo: {lbl}");
            };
            sub.Items.Add(mi);
        }
        return sub;
    }

    private static void SyncRadioGroup(MenuFlyoutSubItem menu, string activeTag)
    {
        foreach (var item in menu.Items)
        {
            if (item is RadioMenuFlyoutItem radio)
                radio.IsChecked = string.Equals(radio.Tag as string ?? "", activeTag, StringComparison.Ordinal);
        }
    }

    // ==================== TRANSPORT & PLAYBACK ACTIONS ====================
    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_mediaPlayer == null) return;
        if (_mediaPlayer.IsPlaying) _mediaPlayer.Pause();
        else if (_mediaPlayer.Media != null) _mediaPlayer.Play();
        else if (_allItems.Count > 0) PlayItem(_allItems[0]);
        else OpenFile_Click(sender, e);
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        ShowIdleScreen(true);
        _mediaPlayer?.Stop();
    }
    private void Prev_Click(object sender, RoutedEventArgs e)
    {
        if (_allItems.Count == 0) return;
        PlayItem(_allItems[(_currentIndex - 1 + _allItems.Count) % _allItems.Count]);
    }
    private void Next_Click(object sender, RoutedEventArgs e) => PlayNextInternal(fromEndReached: false);
    private void NextFrame_Click(object sender, RoutedEventArgs e) { _mediaPlayer?.NextFrame(); ShowOsd("Next frame"); }

    private void JumpForwardShort_Click(object sender, RoutedEventArgs e) => SeekRelative(3_000);
    private void JumpForward_Click(object sender, RoutedEventArgs e) => SeekRelative(10_000);
    private void JumpForwardMed_Click(object sender, RoutedEventArgs e) => SeekRelative(60_000);
    private void JumpBackwardShort_Click(object sender, RoutedEventArgs e) => SeekRelative(-3_000);
    private void JumpBackward_Click(object sender, RoutedEventArgs e) => SeekRelative(-10_000);
    private void JumpBackwardMed_Click(object sender, RoutedEventArgs e) => SeekRelative(-60_000);

    private void SeekRelative(long deltaMs)
    {
        if (_mediaPlayer == null || _mediaPlayer.Length <= 0) return;
        long next = Math.Clamp(_mediaPlayer.Time + deltaMs, 0, _mediaPlayer.Length);
        _mediaPlayer.Time = next;
        ShowOsd($"{FormatTime(next)} / {FormatTime(_mediaPlayer.Length)}");
    }

    private void ABLoop_Click(object sender, RoutedEventArgs e)
    {
        if (_mediaPlayer == null || _mediaPlayer.Length <= 0) return;
        if (_abStartMs < 0)
        {
            _abStartMs = _mediaPlayer.Time;
            _abEndMs = -1;
            MenuABLoop.Text = $"A→B Loop: Set Point B (A={FormatTime(_abStartMs)})";
            ShowOsd($"Loop A: {FormatTime(_abStartMs)}");
        }
        else if (_abEndMs < 0)
        {
            if (_mediaPlayer.Time > _abStartMs + 200)
            {
                _abEndMs = _mediaPlayer.Time;
                MenuABLoop.Text = $"A→B Loop: Clear ({FormatTime(_abStartMs)}–{FormatTime(_abEndMs)})";
                ShowOsd($"Loop A–B: {FormatTime(_abStartMs)} – {FormatTime(_abEndMs)}");
            }
            else ShowOsd("Point B must be after Point A");
        }
        else
        {
            _abStartMs = -1;
            _abEndMs = -1;
            MenuABLoop.Text = "A→B Loop: Set Point A";
            ShowOsd("A–B Loop cleared");
        }
    }

    private void SeekSlider_PointerPressed(object sender, PointerRoutedEventArgs e) => _isSeeking = true;
    private void SeekSlider_PointerReleased(object sender, PointerRoutedEventArgs e) => CommitSeek();
    private void SeekSlider_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => CommitSeek();
    private void SeekSlider_ManipulationStarted(object sender, ManipulationStartedRoutedEventArgs e) => _isSeeking = true;
    private void SeekSlider_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e) => CommitSeek();

    private void SeekSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingSeekFromVlc || _mediaPlayer == null || _mediaPlayer.Length <= 0) return;
        long targetMs = (long)(e.NewValue / 1000.0 * _mediaPlayer.Length);
        ElapsedText.Text = FormatTime(targetMs);
        if (_showRemainingTime)
            UpdateDurationText(targetMs, _mediaPlayer.Length);
        if (!_isSeeking && Math.Abs(e.NewValue - e.OldValue) > 6)
            _mediaPlayer.Time = targetMs;
    }

    private void CommitSeek()
    {
        if (!_isSeeking) return;
        _isSeeking = false;
        if (_mediaPlayer != null && _mediaPlayer.Length > 0)
            _mediaPlayer.Time = (long)(SeekSlider.Value / 1000.0 * _mediaPlayer.Length);
    }

    // ==================== VIDEO: ASPECT, CROP, ZOOM, DEINTERLACE, SNAPSHOT ====================
    private void AspectRatio_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem mi)
        {
            string val = mi.Tag as string ?? "";
            int idx = Array.FindIndex(AspectOptions, o => o.Value == val);
            ApplyAspect(idx >= 0 ? idx : 0);
        }
    }

    private void ApplyAspect(int idx)
    {
        _aspectIdx = ((idx % AspectOptions.Length) + AspectOptions.Length) % AspectOptions.Length;
        string val = AspectOptions[_aspectIdx].Value;
        if (_mediaPlayer != null) _mediaPlayer.AspectRatio = string.IsNullOrEmpty(val) ? null : val;
        SyncRadioGroup(AspectMenu, val);
        ShowOsd($"Aspect ratio: {AspectOptions[_aspectIdx].Label}");
    }

    private void CycleAspectRatio() => ApplyAspect(_aspectIdx + 1);

    private void Crop_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem mi)
        {
            string val = mi.Tag as string ?? "";
            int idx = Array.FindIndex(CropOptions, o => o.Value == val);
            ApplyCrop(idx >= 0 ? idx : 0);
        }
    }

    private void ApplyCrop(int idx)
    {
        _cropIdx = ((idx % CropOptions.Length) + CropOptions.Length) % CropOptions.Length;
        string val = CropOptions[_cropIdx].Value;
        if (_mediaPlayer != null) _mediaPlayer.CropGeometry = string.IsNullOrEmpty(val) ? null : val;
        SyncRadioGroup(CropMenu, val);
        ShowOsd($"Crop: {CropOptions[_cropIdx].Label}");
    }

    private void CycleCrop() => ApplyCrop(_cropIdx + 1);

    private void Zoom_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem mi && float.TryParse(mi.Tag as string, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float scale))
        {
            int idx = Array.FindIndex(ZoomOptions, o => Math.Abs(o.Scale - scale) < 0.01f);
            ApplyZoom(idx >= 0 ? idx : 0);
        }
    }

    private void ApplyZoom(int idx)
    {
        _zoomIdx = ((idx % ZoomOptions.Length) + ZoomOptions.Length) % ZoomOptions.Length;
        if (_mediaPlayer != null) _mediaPlayer.Scale = ZoomOptions[_zoomIdx].Scale;
        SyncRadioGroup(ZoomMenu, ZoomOptions[_zoomIdx].Tag);
        ShowOsd($"Zoom: {ZoomOptions[_zoomIdx].Label}");
    }

    private void CycleZoom() => ApplyZoom(_zoomIdx + 1);

    private void Deinterlace_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem mi)
            ApplyDeinterlace(mi.Tag as string ?? "", mi.Text);
    }

    private void ApplyDeinterlace(string mode, string label)
    {
        _currentDeinterlace = mode;
        _mediaPlayer?.SetDeinterlace(string.IsNullOrEmpty(mode) ? null : mode);
        SyncRadioGroup(DeinterlaceMenu, mode);
        ShowOsd($"Deinterlace: {label}");
    }

    private void Snapshot_Click(object sender, RoutedEventArgs e)
    {
        if (_mediaPlayer == null) return;
        string pics = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        string path = Path.Combine(pics, $"vlc_snap_{DateTime.Now:yyyyMMdd_HHmmss}.png");
        bool ok = _mediaPlayer.TakeSnapshot(0, path, 0, 0);
        ShowOsd(ok ? "Snapshot saved to Pictures" : "Snapshot failed");
    }

    // ==================== AUDIO, SUBTITLE, DELAY & CYCLING ====================
    private void StereoMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem mi && Enum.TryParse<AudioOutputChannel>(mi.Tag as string, out var ch))
        {
            _currentStereo = ch;
            _mediaPlayer?.SetChannel(ch);
            SyncRadioGroup(StereoModeMenu, ch.ToString());
            ShowOsd($"Stereo: {mi.Text}");
        }
    }

    private void AudioDelayPlus_Click(object sender, RoutedEventArgs e) => AdjustAudioDelay(50_000);
    private void AudioDelayMinus_Click(object sender, RoutedEventArgs e) => AdjustAudioDelay(-50_000);
    private void AudioDelayReset_Click(object sender, RoutedEventArgs e) { _audioDelayUs = 0; _mediaPlayer?.SetAudioDelay(0); ShowOsd("Audio delay: 0 ms"); }

    private void AdjustAudioDelay(long deltaUs)
    {
        _audioDelayUs += deltaUs;
        _mediaPlayer?.SetAudioDelay(_audioDelayUs);
        ShowOsd($"Audio delay: {_audioDelayUs / 1000} ms");
    }

    private void SubDelayPlus_Click(object sender, RoutedEventArgs e) => AdjustSubDelay(50_000);
    private void SubDelayMinus_Click(object sender, RoutedEventArgs e) => AdjustSubDelay(-50_000);
    private void SubDelayReset_Click(object sender, RoutedEventArgs e) { _subDelayUs = 0; _mediaPlayer?.SetSpuDelay(0); ShowOsd("Subtitle delay: 0 ms"); }

    private void AdjustSubDelay(long deltaUs)
    {
        _subDelayUs += deltaUs;
        _mediaPlayer?.SetSpuDelay(_subDelayUs);
        ShowOsd($"Subtitle delay: {_subDelayUs / 1000} ms");
    }

    private void CycleAudioTrack()
    {
        if (_mediaPlayer == null) return;
        var tracks = _mediaPlayer.AudioTrackDescription;
        if (tracks.Length == 0) { ShowOsd("No audio tracks"); return; }
        int idx = Array.FindIndex(tracks, t => t.Id == _mediaPlayer.AudioTrack);
        var next = tracks[(idx + 1) % tracks.Length];
        _mediaPlayer.SetAudioTrack(next.Id);
        ShowOsd($"Audio track: {next.Name}");
        RefreshAllDynamicMenus();
    }

    private void CycleSubtitleTrack()
    {
        if (_mediaPlayer == null) return;
        var tracks = _mediaPlayer.SpuDescription;
        if (tracks.Length == 0) { ShowOsd("No subtitle tracks"); return; }
        int idx = Array.FindIndex(tracks, t => t.Id == _mediaPlayer.Spu);
        var next = tracks[(idx + 1) % tracks.Length];
        _mediaPlayer.SetSpu(next.Id);
        ShowOsd($"Subtitle: {next.Name}");
        RefreshAllDynamicMenus();
    }

    // ==================== VOLUME, SPEED, LOOP, SHUFFLE ====================
    private void VolumeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        int vol = (int)Math.Round(e.NewValue);
        if (_mediaPlayer != null)
        {
            _mediaPlayer.Volume = vol;
            if (vol > 0 && _mediaPlayer.Mute) _mediaPlayer.Mute = false;
        }
        if (VolumePercentText != null) VolumePercentText.Text = $"{vol}%";
        UpdateVolumeGlyph(vol, _mediaPlayer?.Mute == true);
    }

    private void Mute_Click(object sender, RoutedEventArgs e)
    {
        if (_mediaPlayer == null) return;
        if (_mediaPlayer.Mute)
        {
            _mediaPlayer.Mute = false;
            VolumeSlider.Value = Math.Max(5, _savedVolume);
            ShowOsd($"Volume {_mediaPlayer.Volume}%");
        }
        else
        {
            _savedVolume = _mediaPlayer.Volume;
            _mediaPlayer.Mute = true;
            ShowOsd("Muted");
        }
        UpdateVolumeGlyph(_mediaPlayer.Volume, _mediaPlayer.Mute);
    }

    private void VolUp_Click(object sender, RoutedEventArgs e) => AdjustVolume(5);
    private void VolDown_Click(object sender, RoutedEventArgs e) => AdjustVolume(-5);
    private void AdjustVolume(int delta)
    {
        double next = Math.Clamp(VolumeSlider.Value + delta, 0, 200);
        VolumeSlider.Value = next;
        ShowOsd($"Volume {(int)next}%");
    }

    private void UpdateVolumeGlyph(int vol, bool muted)
    {
        if (VolumeIcon == null) return;
        VolumeIcon.Glyph = (muted || vol == 0) ? "\uE74F"
            : (vol < 35 ? "\uE993" : (vol < 70 ? "\uE994" : "\uE995"));
    }

    private void SpeedSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e) => SetSpeed((float)e.NewValue, false);
    private void SpeedFaster_Click(object sender, RoutedEventArgs e) => SetSpeed(Math.Min(4.0f, _currentRate + 0.25f), true);
    private void SpeedFasterFine_Click(object sender, RoutedEventArgs e) => SetSpeed(Math.Min(4.0f, _currentRate + 0.10f), true);
    private void SpeedSlowerFine_Click(object sender, RoutedEventArgs e) => SetSpeed(Math.Max(0.25f, _currentRate - 0.10f), true);
    private void SpeedSlower_Click(object sender, RoutedEventArgs e) => SetSpeed(Math.Max(0.25f, _currentRate - 0.25f), true);
    private void SpeedReset_Click(object sender, RoutedEventArgs e) => SetSpeed(1.0f, true);

    private void SetSpeed(float rate, bool showOsd)
    {
        _currentRate = (float)Math.Round(rate, 2);
        _mediaPlayer?.SetRate(_currentRate);
        if (SpeedBtn != null) SpeedBtn.Content = $"{_currentRate:0.00}×";
        if (SpeedSlider != null && Math.Abs(SpeedSlider.Value - _currentRate) > 0.01)
            SpeedSlider.Value = _currentRate;
        if (showOsd) ShowOsd($"Speed {_currentRate:0.00}×");
    }

    private void Loop_Click(object sender, RoutedEventArgs e)
    {
        _loopMode = _loopMode switch { LoopMode.Off => LoopMode.All, LoopMode.All => LoopMode.One, _ => LoopMode.Off };
        LoopBtn.IsChecked = _loopMode != LoopMode.Off;
        LoopIcon.Glyph = _loopMode == LoopMode.One ? "\uE8ED" : "\uE8EE";
        ToolTipService.SetToolTip(LoopBtn, $"Loop: {_loopMode} (L)");
        ShowOsd($"Loop: {_loopMode}");
    }

    private void Shuffle_Click(object sender, RoutedEventArgs e)
    {
        _isShuffle = ShuffleBtn.IsChecked == true;
        ShowOsd(_isShuffle ? "Shuffle On" : "Shuffle Off");
    }

    // ==================== SINGLE-WINDOW FULLSCREEN (Instant, Zero-Flicker) ====================
    private void SetDwmTransitionsDisabled(bool disabled)
    {
        int value = disabled ? 1 : 0;
        DwmSetWindowAttribute(_hwnd, DWMWA_TRANSITIONS_FORCEDISABLED, ref value, sizeof(int));
    }

    private void SetDwmFullscreenBorder(bool fullscreen)
    {
        if (fullscreen && _savedFrameBorderThickness < 0)
        {
            if (DwmGetWindowAttribute(_hwnd, DWMWA_VISIBLE_FRAME_BORDER_THICKNESS, out int cur, sizeof(int)) == 0 && cur >= 0)
                _savedFrameBorderThickness = cur;
        }

        int border = unchecked((int)(fullscreen ? DWMWA_COLOR_BLACK : DWMWA_COLOR_DEFAULT));
        int corner = (int)(fullscreen ? DWMWCP_DONOTROUND : DWMWCP_DEFAULT);
        int dark = fullscreen ? 1 : (RootGrid.ActualTheme == ElementTheme.Dark ? 1 : 0);
        int thickness = fullscreen ? 0 : (_savedFrameBorderThickness >= 0 ? _savedFrameBorderThickness : 1);
        DwmSetWindowAttribute(_hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        DwmSetWindowAttribute(_hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));
        DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        DwmSetWindowAttribute(_hwnd, DWMWA_VISIBLE_FRAME_BORDER_THICKNESS, ref thickness, sizeof(int));
    }

    private Brush? GetThemeBrush(string key)
    {
        string themeKey = RootGrid.ActualTheme == ElementTheme.Light ? "Light" : "Dark";
        if (Application.Current.Resources.ThemeDictionaries.TryGetValue(themeKey, out object? dictObj)
            && dictObj is ResourceDictionary dict
            && dict.TryGetValue(key, out object? brushObj)
            && brushObj is Brush themedBrush)
        {
            return themedBrush;
        }
        return Application.Current.Resources.TryGetValue(key, out object? fallbackObj)
            ? fallbackObj as Brush
            : null;
    }

    private void SetCursorHidden(bool hidden)
    {
        if (_isCursorHidden == hidden || ProtectedCursorProp == null) return;
        try
        {
            if (hidden)
            {
                if (_blankCursor == null)
                {
                    string exeName = Path.GetFileName(Environment.ProcessPath ?? "VlcWinUI.exe");
                    _blankCursor = InputDesktopResourceCursor.CreateFromModule(exeName, 101);
                }
                ProtectedCursorProp.SetValue(RootGrid, _blankCursor);
                ProtectedCursorProp.SetValue(VideoHost, _blankCursor);
                ProtectedCursorProp.SetValue(VideoView, _blankCursor);
            }
            else
            {
                ProtectedCursorProp.SetValue(RootGrid, null);
                ProtectedCursorProp.SetValue(VideoHost, null);
                ProtectedCursorProp.SetValue(VideoView, null);
            }
            _isCursorHidden = hidden;
        }
        catch (Exception ex)
        {
            Log($"Cursor toggle failed: {ex.Message}");
        }
    }

    private void ToggleFullscreen_Click(object sender, RoutedEventArgs e) => SetFullscreen(!_isFullscreen);

    private void SetFullscreen(bool enable)
    {
        if (_isFullscreen == enable) return;
        _isFullscreen = enable;
        int seq = ++_fullscreenTransitionSeq;

        FullscreenBtn.IsChecked = enable;
        MenuFullscreen.IsChecked = enable;
        MenuViewFullscreen.IsChecked = enable;
        FullscreenIcon.Glyph = enable ? "\uE73F" : "\uE740";

        // Detach animations during layout/presenter switch so the bar never jumps or lags mid-transition
        ControlBar.OpacityTransition = null;
        ControlBar.TranslationTransition = null;

        // Suppress DWM window transition animation during the presenter switch (restored after 220ms)
        SetDwmTransitionsDisabled(true);
        _dwmTransitionRestoreTimer.Stop();
        _dwmTransitionRestoreTimer.Start();

        if (enable)
        {
            _fsHideTimer.Stop();
            _wasMaximized = _overlappedPresenter?.State == OverlappedPresenterState.Maximized;
            _wasPlaylistOpen = PlaylistSplitView.IsPaneOpen;

            // Hide chrome & expand Stage/SplitView over all rows so Light-mode Mica/titlebar can never leak 1px at top/bottom
            _windowBackdrop ??= SystemBackdrop;
            SystemBackdrop = null;
            ExtendsContentIntoTitleBar = false;
            TitleBarRow.Height = new GridLength(0);
            AppTitleBar.Visibility = Visibility.Collapsed;
            MenuBarHost.Visibility = Visibility.Collapsed;
            Grid.SetRow(PlaylistSplitView, 0);
            Grid.SetRowSpan(PlaylistSplitView, 3);
            PlaylistSplitView.Background = _blackBrush;
            if (_wasPlaylistOpen)
            {
                PlaylistSplitView.DisplayMode = SplitViewDisplayMode.Overlay;
                PlaylistSplitView.IsPaneOpen = false;
            }
            PlaylistBtn.IsChecked = false;
            MenuPlaylist.IsChecked = false;

            // Opaque black root during fullscreen; apply frosted Acrylic glass brush after presenter settles
            RootGrid.Background = _blackBrush;
            ControlBar.BorderBrush = GetThemeBrush("CardStrokeColorDefaultBrush") ?? ControlBar.BorderBrush;

            DockedBarRow.Height = new GridLength(0);
            Grid.SetRow(ControlBar, 0);
            ControlBar.VerticalAlignment = VerticalAlignment.Bottom;
            ControlBar.HorizontalAlignment = HorizontalAlignment.Stretch;
            ControlBar.MaxWidth = _isDense ? 780 : 960;
            ControlBar.Width = double.NaN;
            ControlBar.Margin = _isDense ? new Thickness(16, 0, 16, 14) : new Thickness(24, 0, 24, 24);
            ControlBar.CornerRadius = new CornerRadius(_isDense ? 10 : 14);
            ControlBar.BorderThickness = new Thickness(1);

            // Start hidden immediately (matching VLC) so the video expands in a single clean frame
            _fsEnteredAt = Environment.TickCount64;
            _controlsVisibleInFs = false;
            ControlBar.Opacity = 0;
            ControlBar.IsHitTestVisible = false;
            ControlBar.Translation = new Vector3(0, 16, 0);
            if (_mediaPlayer?.IsPlaying == true)
                SetCursorHidden(true);

            _appWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
            SetDwmFullscreenBorder(true);

            // Re-attach transitions & frosted Acrylic glass after presenter settles
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_isDisposed || seq != _fullscreenTransitionSeq || !_isFullscreen) return;
                SetDwmFullscreenBorder(true);
                ControlBar.Background = GetThemeBrush("FullscreenControlBarBrush");
                ControlBar.OpacityTransition = _barOpacityTransition;
                ControlBar.TranslationTransition = _barTranslationTransition;
                if (_mediaPlayer?.IsPlaying != true)
                    SetFullscreenControlsVisible(true);
            });
        }
        else
        {
            _fsHideTimer.Stop();
            SetCursorHidden(false);

            // Restore overlapped presenter + maximize state cleanly
            _appWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            SetDwmFullscreenBorder(false);
            _overlappedPresenter = _appWindow.Presenter as OverlappedPresenter;
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);
            UpdateTitleBarInsets();
            if (_wasMaximized)
                _overlappedPresenter?.Maximize();

            RootGrid.Background = _transparentBrush;
            PlaylistSplitView.Background = _transparentBrush;
            Grid.SetRow(PlaylistSplitView, 2);
            Grid.SetRowSpan(PlaylistSplitView, 1);
            if (_windowBackdrop != null)
                SystemBackdrop = _windowBackdrop;
            ControlBar.Background = GetThemeBrush("TransportBarAcrylicBrush");
            ControlBar.BorderBrush = GetThemeBrush("DividerStrokeColorDefaultBrush") ?? ControlBar.BorderBrush;

            TitleBarRow.Height = new GridLength(_isDense ? 30 : 36);
            AppTitleBar.Visibility = Visibility.Visible;
            MenuBarHost.Visibility = MenuMinimal.IsChecked ? Visibility.Collapsed : Visibility.Visible;

            Grid.SetRow(ControlBar, 1);
            DockedBarRow.Height = GridLength.Auto;
            ControlBar.VerticalAlignment = VerticalAlignment.Stretch;
            ControlBar.HorizontalAlignment = HorizontalAlignment.Stretch;
            ControlBar.MaxWidth = double.PositiveInfinity;
            ControlBar.Width = double.NaN;
            ControlBar.Margin = new Thickness(0);
            ControlBar.CornerRadius = new CornerRadius(0);
            ControlBar.BorderThickness = new Thickness(0);

            // Snap docked bar directly back to full visibility (zero 220ms fade-in delay on exit)
            _controlsVisibleInFs = true;
            ControlBar.Opacity = 1;
            ControlBar.IsHitTestVisible = true;
            ControlBar.Translation = Vector3.Zero;

            PlaylistSplitView.DisplayMode = SplitViewDisplayMode.Inline;
            if (_wasPlaylistOpen)
            {
                PlaylistSplitView.IsPaneOpen = true;
                PlaylistBtn.IsChecked = true;
                MenuPlaylist.IsChecked = true;
            }

            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_isDisposed || seq != _fullscreenTransitionSeq || _isFullscreen) return;
                ControlBar.OpacityTransition = _barOpacityTransition;
                ControlBar.TranslationTransition = _barTranslationTransition;
            });
        }
    }

    private void SetFullscreenControlsVisible(bool visible)
    {
        if (!visible)
        {
            if (_isDialogOpen || VisualTreeHelper.GetOpenPopupsForXamlRoot(RootGrid.XamlRoot).Count > 0)
                return;
            SetCursorHidden(_isFullscreen && _mediaPlayer?.IsPlaying == true);
        }
        else
        {
            SetCursorHidden(false);
        }

        if (_controlsVisibleInFs == visible) return;
        _controlsVisibleInFs = visible;
        ControlBar.Opacity = visible ? 1 : 0;
        ControlBar.IsHitTestVisible = visible;
        ControlBar.Translation = new Vector3(0, visible ? 0 : 16, 0);
    }

    private void RootGrid_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isFullscreen) return;
        var pos = e.GetCurrentPoint(RootGrid).Position;
        if (Environment.TickCount64 - _fsEnteredAt < 200)
        {
            _lastPointerPos = pos;
            return;
        }
        if (Math.Abs(pos.X - _lastPointerPos.X) < 3 && Math.Abs(pos.Y - _lastPointerPos.Y) < 3) return;
        _lastPointerPos = pos;
        SetFullscreenControlsVisible(true);
        _fsHideTimer.Stop();
        _fsHideTimer.Start();
    }

    private void VideoHost_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => SetFullscreen(!_isFullscreen);
    private void VideoHost_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_isFullscreen && !_controlsVisibleInFs)
        {
            SetFullscreenControlsVisible(true);
            _fsHideTimer.Start();
        }
    }
    private void VideoHost_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        int delta = e.GetCurrentPoint(VideoHost).Properties.MouseWheelDelta;
        AdjustVolume(delta > 0 ? 5 : -5);
        e.Handled = true;
    }

    private void SeekRow_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_mediaPlayer == null || _mediaPlayer.Length <= 0) return;
        int delta = e.GetCurrentPoint(SeekRowGrid).Properties.MouseWheelDelta;
        if (delta == 0) return;
        e.Handled = true;

        // Reset partial accumulator if direction reversed or >400ms since last wheel event
        long now = Environment.TickCount64;
        if (now - _wheelEventAt > 400 || (_seekWheelAccum != 0 && Math.Sign(delta) != Math.Sign(_seekWheelAccum)))
            _seekWheelAccum = 0;
        _wheelEventAt = now;

        _seekWheelAccum += delta;
        int notches = _seekWheelAccum / 120;
        if (notches == 0) return;
        _seekWheelAccum -= notches * 120;

        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        bool shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        long step = ctrl ? 30_000 : (shift ? 2_000 : 5_000);

        long baseMs = (now - _wheelSeekAt < 450 && _wheelSeekTargetMs >= 0)
            ? _wheelSeekTargetMs
            : _mediaPlayer.Time;
        long next = Math.Clamp(baseMs + notches * step, 0, _mediaPlayer.Length);
        _wheelSeekTargetMs = next;
        _wheelSeekAt = now;

        _mediaPlayer.Time = next;
        ElapsedText.Text = FormatTime(next);
        if (_showRemainingTime)
            UpdateDurationText(next, _mediaPlayer.Length);
        _updatingSeekFromVlc = true;
        SeekSlider.Value = Math.Clamp((double)next / _mediaPlayer.Length * 1000.0, 0, 1000);
        _updatingSeekFromVlc = false;
        ShowOsd($"{FormatTime(next)} / {FormatTime(_mediaPlayer.Length)}");

        if (_isFullscreen) { _fsHideTimer.Stop(); _fsHideTimer.Start(); }
    }

    private void Volume_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        int delta = e.GetCurrentPoint(sender as UIElement).Properties.MouseWheelDelta;
        if (delta == 0) return;
        AdjustVolume(delta > 0 ? 5 : -5);
        if (_isFullscreen) { _fsHideTimer.Stop(); _fsHideTimer.Start(); }
        e.Handled = true;
    }

    // ==================== PLAYLIST, EQ, VIEW ====================
    private void TogglePlaylist_Click(object sender, RoutedEventArgs e)
    {
        bool open = !PlaylistSplitView.IsPaneOpen;
        PlaylistSplitView.IsPaneOpen = open;
        PlaylistBtn.IsChecked = open;
        MenuPlaylist.IsChecked = open;
    }
    private void ClosePlaylist_Click(object sender, RoutedEventArgs e)
    {
        PlaylistSplitView.IsPaneOpen = false;
        PlaylistBtn.IsChecked = false;
        MenuPlaylist.IsChecked = false;
    }
    private void PlaylistSearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyPlaylistFilter();
    private void PlaylistView_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (PlaylistView.SelectedItem is PlaylistItem item) PlayItem(item);
    }
    private void PlaylistRemove_Click(object sender, RoutedEventArgs e)
    {
        if (PlaylistView.SelectedItem is not PlaylistItem item) return;
        _allItems.Remove(item);
        ApplyPlaylistFilter();
    }
    private void PlaylistSort_Click(object sender, RoutedEventArgs e)
    {
        var sorted = _allItems.OrderBy(i => i.Title, StringComparer.OrdinalIgnoreCase).ToList();
        _allItems.Clear();
        foreach (var it in sorted) _allItems.Add(it);
        ApplyPlaylistFilter();
    }
    private void PlaylistClear_Click(object sender, RoutedEventArgs e)
    {
        _allItems.Clear();
        _visibleItems.Clear();
        _currentItem = null;
        _currentIndex = -1;
    }

    private void ToggleEqualizer_Click(object sender, RoutedEventArgs e)
    {
        if (_isFullscreen) SetFullscreenControlsVisible(true);
        EqFlyout.ShowAt(EqBtn);
    }
    private void ToggleMinimal_Click(object sender, RoutedEventArgs e)
    {
        if (_isFullscreen) return;
        MenuBarHost.Visibility = MenuMinimal.IsChecked ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ToggleDense_Click(object sender, RoutedEventArgs e) => SetDense(MenuDense.IsChecked, showOsd: true);

    private void LoadSettings()
    {
        bool dense = false;
        bool remaining = false;
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                foreach (string line in File.ReadAllLines(SettingsFilePath))
                {
                    if (line.StartsWith("dense=", StringComparison.OrdinalIgnoreCase))
                        dense = line.Substring(6).Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
                    else if (line.StartsWith("remaining=", StringComparison.OrdinalIgnoreCase))
                        remaining = line.Substring(10).Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
                }
            }
        }
        catch { }
        _showRemainingTime = remaining;
        ToolTipService.SetToolTip(
            DurationBtn,
            _showRemainingTime
                ? "Remaining time (click for total)"
                : "Total time (click for remaining)");
        UpdateDurationText(0, 0);
        SetDense(dense, showOsd: false, save: false);
    }

    private void SaveSettings()
    {
        try
        {
            File.WriteAllText(
                SettingsFilePath,
                $"dense={(_isDense ? "true" : "false")}\r\nremaining={(_showRemainingTime ? "true" : "false")}\r\n");
        }
        catch { }
    }

    private void SetDense(bool dense, bool showOsd, bool save = true)
    {
        _isDense = dense;
        MenuDense.IsChecked = dense;

        if (!_isFullscreen)
            TitleBarRow.Height = new GridLength(dense ? 30 : 36);
        TitleBarCone.Width = dense ? 16 : 18;
        TitleBarCone.Height = dense ? 16 : 18;
        UpdateTitleDisplay();

        MainMenuBar.Padding = dense ? new Thickness(2, 0, 2, 0) : new Thickness(4, 0, 4, 0);
        foreach (var item in MainMenuBar.Items)
        {
            item.MinHeight = 0;
            item.Height = dense ? 26 : 36;
            item.Padding = dense ? new Thickness(8, 0, 8, 0) : new Thickness(12, 0, 12, 0);
        }

        // Transport bar
        ControlBar.Padding = dense ? new Thickness(10, 3, 10, 5) : new Thickness(16, 8, 16, 10);
        ControlBarContent.Spacing = dense ? 2 : 6;
        SeekRowGrid.ColumnSpacing = dense ? 6 : 10;
        SeekSlider.Margin = dense ? new Thickness(0, -4, 0, -4) : new Thickness(0);
        ElapsedText.FontSize = dense ? 11 : 12;
        DurationText.FontSize = dense ? 11 : 12;
        SeekRowGrid.ColumnDefinitions[0].MinWidth = dense ? 42 : 50;
        SeekRowGrid.ColumnDefinitions[2].MinWidth = dense ? 48 : 56;
        DurationBtn.MinWidth = dense ? 48 : 56;
        DurationBtn.Padding = dense ? new Thickness(3, 1, 3, 1) : new Thickness(4, 2, 4, 2);

        TransportLeftPanel.Spacing = dense ? 3 : 6;
        TransportRightPanel.Spacing = dense ? 4 : 8;

        PlayPauseBtn.Width = dense ? 32 : 42;
        PlayPauseBtn.Height = dense ? 28 : 36;
        PlayPauseIcon.FontSize = dense ? 13 : 16;

        double btnSize = dense ? 26 : 34;
        double iconSize = dense ? 12 : 14;
        foreach (var btn in new Control[] { PrevBtn, StopBtn, NextBtn, FullscreenBtn, EqBtn, PlaylistBtn, LoopBtn, ShuffleBtn, MuteBtn })
        {
            btn.Width = btnSize;
            btn.Height = btnSize;
        }
        PrevIcon.FontSize = iconSize;
        StopIcon.FontSize = dense ? 11 : 13;
        NextIcon.FontSize = iconSize;
        FullscreenIcon.FontSize = iconSize;
        EqIcon.FontSize = iconSize;
        PlaylistIcon.FontSize = iconSize;
        LoopIcon.FontSize = iconSize;
        ShuffleIcon.FontSize = iconSize;
        VolumeIcon.FontSize = dense ? 13 : 16;

        Divider1.Height = dense ? 16 : 20;
        Divider2.Height = dense ? 16 : 20;
        Divider1.Margin = dense ? new Thickness(2, 0, 2, 0) : new Thickness(4, 0, 4, 0);
        Divider2.Margin = dense ? new Thickness(2, 0, 2, 0) : new Thickness(4, 0, 4, 0);

        SpeedBtn.FontSize = dense ? 11 : 12;
        SpeedBtn.Padding = dense ? new Thickness(5, 2, 5, 2) : new Thickness(8, 5, 8, 5);
        SpeedBtn.MinWidth = dense ? 44 : 54;
        SpeedBtn.Height = dense ? 26 : double.NaN;
        VolumeSlider.Width = dense ? 88 : 112;
        VolumePercentText.Width = dense ? 34 : 38;
        VolumePercentText.FontSize = dense ? 11 : 12;

        // Playlist pane
        PlaylistSplitView.OpenPaneLength = dense ? 265 : 330;
        PlaylistPaneBorder.Padding = dense ? new Thickness(8, 6, 8, 8) : new Thickness(12, 10, 12, 12);
        PlaylistPaneGrid.RowSpacing = dense ? 4 : 8;
        PlaylistHeaderText.FontSize = dense ? 15 : 20;
        PlaylistCloseBtn.Width = dense ? 26 : double.NaN;
        PlaylistCloseBtn.Height = dense ? 26 : double.NaN;
        PlaylistCloseBtn.Padding = dense ? new Thickness(0) : new Thickness(8, 4, 8, 4);
        PlaylistFooterPanel.Spacing = dense ? 3 : 6;
        foreach (var child in PlaylistFooterPanel.Children.OfType<Button>())
        {
            child.Width = dense ? 28 : double.NaN;
            child.Height = dense ? 26 : double.NaN;
            child.Padding = dense ? new Thickness(0) : new Thickness(11, 5, 11, 6);
        }

        if (dense && _densePlaylistItemStyle == null)
        {
            _densePlaylistItemStyle = new Style(typeof(ListViewItem));
            _densePlaylistItemStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(4, 1, 4, 1)));
            _densePlaylistItemStyle.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 26.0));
            _densePlaylistItemStyle.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0)));
        }
        PlaylistView.ItemContainerStyle = dense ? _densePlaylistItemStyle : null;

        if (_isFullscreen)
        {
            ControlBar.MaxWidth = dense ? 780 : 960;
            ControlBar.Margin = dense ? new Thickness(16, 0, 16, 14) : new Thickness(24, 0, 24, 24);
            ControlBar.CornerRadius = new CornerRadius(dense ? 10 : 14);
        }

        if (save) SaveSettings();
        if (showOsd) ShowOsd(dense ? "Spacing: Dense" : "Spacing: Standard");
    }
    private void ToggleAlwaysOnTop_Click(object sender, RoutedEventArgs e)
    {
        if (_overlappedPresenter != null) _overlappedPresenter.IsAlwaysOnTop = MenuAlwaysOnTop.IsChecked;
    }

    // ==================== DYNAMIC MENUS ====================
    private void RefreshAllDynamicMenus()
    {
        if (_mediaPlayer == null) return;

        PopulateTrackSub(AudioTrackMenu, _mediaPlayer.AudioTrackDescription, _mediaPlayer.AudioTrack, "AudioTrack", "No audio tracks", id => _mediaPlayer.SetAudioTrack(id));
        PopulateTrackSub(VideoTrackMenu, _mediaPlayer.VideoTrackDescription, _mediaPlayer.VideoTrack, "VideoTrack", "No video tracks", id => _mediaPlayer.SetVideoTrack(id));
        PopulateTrackSub(SubTrackMenu, _mediaPlayer.SpuDescription, _mediaPlayer.Spu, "SubTrack", "No subtitles", id => _mediaPlayer.SetSpu(id));
        RefreshTitleChapterMenus();
    }

    private static void PopulateTrackSub(MenuFlyoutSubItem menu, TrackDescription[] tracks, int activeId, string group, string emptyLabel, Action<int> onSelect)
    {
        menu.Items.Clear();
        if (tracks.Length == 0)
        {
            menu.Items.Add(new MenuFlyoutItem { Text = emptyLabel, IsEnabled = false });
            return;
        }
        foreach (var tr in tracks)
        {
            var mi = new RadioMenuFlyoutItem { GroupName = group, Text = tr.Name, IsChecked = tr.Id == activeId };
            int id = tr.Id;
            mi.Click += (_, _) => onSelect(id);
            menu.Items.Add(mi);
        }
    }

    private void RefreshTitleChapterMenus()
    {
        if (_mediaPlayer == null) return;

        TitleMenu.Items.Clear();
        var titles = _mediaPlayer.TitleDescription;
        if (titles.Length == 0)
            TitleMenu.Items.Add(new MenuFlyoutItem { Text = "No titles", IsEnabled = false });
        else
        {
            for (int i = 0; i < titles.Length; i++)
            {
                int idx = i;
                string name = string.IsNullOrWhiteSpace(titles[i].Name) ? $"Title {i + 1}" : titles[i].Name;
                var mi = new RadioMenuFlyoutItem { GroupName = "Title", Text = name, IsChecked = _mediaPlayer.Title == i };
                mi.Click += (_, _) => { _mediaPlayer.Title = idx; ShowOsd(name); };
                TitleMenu.Items.Add(mi);
            }
        }

        ChapterMenu.Items.Clear();
        int titleIdx = _mediaPlayer.Title >= 0 ? _mediaPlayer.Title : 0;
        var chapters = _mediaPlayer.ChapterCount > 0 ? _mediaPlayer.ChapterDescription(titleIdx) : Array.Empty<TrackDescription>();
        if (chapters.Length == 0)
            ChapterMenu.Items.Add(new MenuFlyoutItem { Text = "No chapters", IsEnabled = false });
        else
        {
            for (int i = 0; i < chapters.Length; i++)
            {
                int idx = i;
                string name = string.IsNullOrWhiteSpace(chapters[i].Name) ? $"Chapter {i + 1}" : chapters[i].Name;
                var mi = new RadioMenuFlyoutItem { GroupName = "Chapter", Text = name, IsChecked = _mediaPlayer.Chapter == i };
                mi.Click += (_, _) => { _mediaPlayer.Chapter = idx; ShowOsd(name); };
                ChapterMenu.Items.Add(mi);
            }
        }
    }

    private void RefreshAudioDeviceMenu()
    {
        if (_mediaPlayer == null) return;
        AudioDeviceMenu.Items.Clear();
        try
        {
            var devices = _mediaPlayer.AudioOutputDeviceEnum;
            string? current = _mediaPlayer.OutputDevice;
            if (devices == null || devices.Length == 0)
            {
                AudioDeviceMenu.Items.Add(new MenuFlyoutItem { Text = "Default", IsEnabled = false });
                return;
            }
            foreach (var dev in devices)
            {
                string devId = dev.DeviceIdentifier;
                string desc = string.IsNullOrWhiteSpace(dev.Description) ? devId : dev.Description;
                var mi = new RadioMenuFlyoutItem { GroupName = "AudioDevice", Text = desc, IsChecked = devId == current };
                mi.Click += (_, _) => { _mediaPlayer.SetOutputDevice(devId); ShowOsd($"Audio: {desc}"); };
                AudioDeviceMenu.Items.Add(mi);
            }
        }
        catch
        {
            AudioDeviceMenu.Items.Add(new MenuFlyoutItem { Text = "Default", IsEnabled = false });
        }
    }

    // ==================== EQUALIZER ====================
    private void BuildEqualizerUi()
    {
        for (int i = 0; i < 11; i++)
        {
            EqSlidersGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var col = new Grid { RowSpacing = 4 };
            col.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            col.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            col.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var valTxt = new TextBlock
            {
                Text = "0", FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = (Brush)Application.Current.Resources[i == 0 ? "AccentTextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"]
            };
            var slider = new Slider
            {
                Orientation = Orientation.Vertical, Minimum = -20, Maximum = 20, StepFrequency = 0.5,
                Value = 0, HorizontalAlignment = HorizontalAlignment.Center, Height = 130, Tag = i - 1
            };
            slider.ValueChanged += EqSlider_ValueChanged;
            var lbl = new TextBlock
            {
                Text = EqFreqLabels[i], FontSize = 11,
                FontWeight = i == 0 ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = (Brush)Application.Current.Resources[i == 0 ? "AccentTextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"]
            };

            Grid.SetRow(valTxt, 0); Grid.SetRow(slider, 1); Grid.SetRow(lbl, 2);
            col.Children.Add(valTxt); col.Children.Add(slider); col.Children.Add(lbl);
            Grid.SetColumn(col, i);
            EqSlidersGrid.Children.Add(col);
            if (i == 0) { _eqPreampSlider = slider; _eqPreampLabel = valTxt; }
            else { _eqBandSliders[i - 1] = slider; _eqBandLabels[i - 1] = valTxt; }
        }
    }

    private void EqEnableSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_mediaPlayer == null || _equalizer == null) return;
        if (EqEnableSwitch.IsOn) _mediaPlayer.SetEqualizer(_equalizer);
        else _mediaPlayer.UnsetEqualizer();
    }

    private void EqPresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_equalizer == null || EqPresetCombo.SelectedIndex < 0) return;
        _equalizer = new Equalizer((uint)EqPresetCombo.SelectedIndex);
        _updatingEqFromPreset = true;
        if (_eqPreampSlider != null) _eqPreampSlider.Value = _equalizer.Preamp;
        if (_eqPreampLabel != null) _eqPreampLabel.Text = $"{_equalizer.Preamp:+0.#;-0.#;0}";
        for (uint i = 0; i < 10; i++)
        {
            float amp = _equalizer.Amp(i);
            _eqBandSliders[i].Value = amp;
            _eqBandLabels[i].Text = $"{amp:+0.#;-0.#;0}";
        }
        _updatingEqFromPreset = false;
        if (EqEnableSwitch.IsOn) _mediaPlayer?.SetEqualizer(_equalizer);
    }

    private void EqSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingEqFromPreset || _equalizer == null || sender is not Slider s || s.Tag is not int idx) return;
        if (idx == -1)
        {
            _equalizer.SetPreamp((float)e.NewValue);
            if (_eqPreampLabel != null) _eqPreampLabel.Text = $"{e.NewValue:+0.#;-0.#;0}";
        }
        else
        {
            _equalizer.SetAmp((float)e.NewValue, (uint)idx);
            _eqBandLabels[idx].Text = $"{e.NewValue:+0.#;-0.#;0}";
        }
        if (EqEnableSwitch.IsOn) _mediaPlayer?.SetEqualizer(_equalizer);
    }

    private void EqReset_Click(object sender, RoutedEventArgs e)
    {
        if (_equalizer == null) return;
        _updatingEqFromPreset = true;
        _equalizer.SetPreamp(0);
        if (_eqPreampSlider != null) _eqPreampSlider.Value = 0;
        if (_eqPreampLabel != null) _eqPreampLabel.Text = "0";
        for (uint i = 0; i < 10; i++) { _equalizer.SetAmp(0, i); _eqBandSliders[i].Value = 0; _eqBandLabels[i].Text = "0"; }
        _updatingEqFromPreset = false;
        if (EqEnableSwitch.IsOn) _mediaPlayer?.SetEqualizer(_equalizer);
    }

    // ==================== DIALOGS: GO TO TIME, TRACK SYNC, MEDIA INFO, SHORTCUTS, ABOUT ====================
    private async Task<ContentDialogResult> ShowDialogAsync(string title, object content, string? primary, string close)
    {
        _isDialogOpen = true;
        SetCursorHidden(false);
        _fsHideTimer.Stop();
        try
        {
            var dlg = new ContentDialog { Title = title, Content = content, CloseButtonText = close, XamlRoot = RootGrid.XamlRoot };
            if (primary != null) { dlg.PrimaryButtonText = primary; dlg.DefaultButton = ContentDialogButton.Primary; }
            return await dlg.ShowAsync();
        }
        finally { _isDialogOpen = false; }
    }

    private async void GoToTime_Click(object sender, RoutedEventArgs e)
    {
        if (_mediaPlayer == null || _mediaPlayer.Length <= 0) { ShowOsd("No media playing"); return; }
        var input = new TextBox { PlaceholderText = "hh:mm:ss or mm:ss or seconds", Text = FormatTime(_mediaPlayer.Time), Width = 280 };
        if (await ShowDialogAsync("Go to Specific Time", input, "Jump", "Cancel") != ContentDialogResult.Primary) return;
        if (TryParseTime(input.Text.Trim(), out long ms))
        {
            _mediaPlayer.Time = Math.Clamp(ms, 0, _mediaPlayer.Length);
            ShowOsd($"Jumped to {FormatTime(_mediaPlayer.Time)}");
        }
    }

    private static bool TryParseTime(string s, out long ms)
    {
        ms = 0;
        var parts = s.Split(':');
        if (parts.Length == 1 && double.TryParse(parts[0], out double sec)) { ms = (long)(sec * 1000); return true; }
        if (parts.Length == 2 && int.TryParse(parts[0], out int m) && int.TryParse(parts[1], out int s2)) { ms = (m * 60L + s2) * 1000; return true; }
        if (parts.Length == 3 && int.TryParse(parts[0], out int h) && int.TryParse(parts[1], out int m2) && int.TryParse(parts[2], out int s3)) { ms = (h * 3600L + m2 * 60L + s3) * 1000; return true; }
        return false;
    }

    private async void TrackSync_Click(object sender, RoutedEventArgs e)
    {
        var panel = new StackPanel { Spacing = 12, Width = 360 };
        var aLbl = new TextBlock { Text = $"Audio delay: {_audioDelayUs / 1000} ms" };
        var aSlider = new Slider { Minimum = -5000, Maximum = 5000, StepFrequency = 50, Value = _audioDelayUs / 1000.0 };
        aSlider.ValueChanged += (_, args) => { _audioDelayUs = (long)args.NewValue * 1000; _mediaPlayer?.SetAudioDelay(_audioDelayUs); aLbl.Text = $"Audio delay: {_audioDelayUs / 1000} ms"; };

        var sLbl = new TextBlock { Text = $"Subtitle delay: {_subDelayUs / 1000} ms" };
        var sSlider = new Slider { Minimum = -5000, Maximum = 5000, StepFrequency = 50, Value = _subDelayUs / 1000.0 };
        sSlider.ValueChanged += (_, args) => { _subDelayUs = (long)args.NewValue * 1000; _mediaPlayer?.SetSpuDelay(_subDelayUs); sLbl.Text = $"Subtitle delay: {_subDelayUs / 1000} ms"; };

        panel.Children.Add(aLbl); panel.Children.Add(aSlider);
        panel.Children.Add(sLbl); panel.Children.Add(sSlider);
        await ShowDialogAsync("Track Synchronization", panel, null, "Close");
    }

    private async void MediaInfo_Click(object sender, RoutedEventArgs e)
    {
        string info;
        if (_currentItem == null) info = "No media loaded.";
        else
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"Title: {_currentItem.Title}");
            sb.AppendLine($"Source: {_currentItem.Source}");
            sb.AppendLine($"Duration: {FormatTime(_mediaPlayer?.Length ?? 0)}");
            sb.AppendLine($"Tracks: {_mediaPlayer?.VideoTrackCount ?? 0} video · {_mediaPlayer?.AudioTrackCount ?? 0} audio · {_mediaPlayer?.SpuCount ?? 0} subtitles");
            if (_mediaPlayer?.Media?.Tracks != null)
            {
                sb.AppendLine();
                foreach (var tr in _mediaPlayer.Media.Tracks)
                {
                    string codec = DecodeFourCc(tr.Codec);
                    if (tr.TrackType == TrackType.Video)
                        sb.AppendLine($"[Video] {tr.Data.Video.Width}×{tr.Data.Video.Height} · {codec}");
                    else if (tr.TrackType == TrackType.Audio)
                        sb.AppendLine($"[Audio] {tr.Data.Audio.Channels}ch · {tr.Data.Audio.Rate} Hz · {codec}");
                    else if (tr.TrackType == TrackType.Text)
                        sb.AppendLine($"[Sub]   {tr.Language ?? "und"} · {codec}");
                }
            }
            info = sb.ToString();
        }
        await ShowDialogAsync("Media Information", new TextBlock { Text = info, TextWrapping = TextWrapping.Wrap, MaxWidth = 440 }, null, "Close");
    }

    private static string DecodeFourCc(uint codec)
    {
        if (codec == 0) return "unknown";
        char[] chars =
        {
            (char)(codec & 0xFF),
            (char)((codec >> 8) & 0xFF),
            (char)((codec >> 16) & 0xFF),
            (char)((codec >> 24) & 0xFF)
        };
        string s = new string(chars).Trim('\0', ' ');
        return s.All(c => c >= 32 && c < 127) && s.Length > 0 ? s : $"0x{codec:X8}";
    }

    private async void Shortcuts_Click(object sender, RoutedEventArgs e)
    {
        string text =
            "Space               Play / Pause\n" +
            "S                   Stop\n" +
            "P / N               Previous / Next\n" +
            "E                   Next Frame\n" +
            "T                   Show Time OSD\n" +
            "Shift+Left / Right  Seek −3s / +3s\n" +
            "Left / Right        Seek −10s / +10s\n" +
            "Ctrl+Left / Right   Seek −1m / +1m\n" +
            "Ctrl+T              Go to Specific Time\n" +
            "Up / Down           Volume +5% / −5%\n" +
            "M                   Mute / Unmute\n" +
            "F / Double-Click    Toggle Fullscreen\n" +
            "Esc                 Exit Fullscreen\n" +
            "A                   Cycle Aspect Ratio\n" +
            "C                   Cycle Crop\n" +
            "Z                   Cycle Zoom\n" +
            "V                   Cycle Subtitle Track\n" +
            "B                   Cycle Audio Track\n" +
            "G / H               Subtitle Delay −50 / +50 ms\n" +
            "J / K               Audio Delay −50 / +50 ms\n" +
            "[ / ]               Speed −0.25× / +0.25×\n" +
            "− / + / =           Speed −0.10× / +0.10× / Reset\n" +
            "L / R               Cycle Loop / Toggle Shuffle\n" +
            "Shift+S             Take Snapshot\n" +
            "Ctrl+O / Ctrl+F     Open File / Folder\n" +
            "Ctrl+N / Ctrl+D     Open Stream / Disc\n" +
            "Ctrl+L / Ctrl+E     Playlist / Equalizer\n" +
            "Ctrl+Shift+S        Track Synchronization\n" +
            "Ctrl+I / Ctrl+H     Media Info / Minimal UI";
        await ShowDialogAsync("Keyboard Shortcuts", new TextBlock { Text = text, FontFamily = new FontFamily("Consolas"), FontSize = 12.2 }, null, "Close");
    }

    private async void About_Click(object sender, RoutedEventArgs e)
    {
        await ShowDialogAsync("About VLC WinUI", new TextBlock
        {
            Text = "Classic VLC Media Player rebuilt with native Windows 11 WinUI 3 Fluent components (Mica, Acrylic, live System Accent Color & Light/Dark theme, full right-click & MenuBar, single-window fullscreen overlays) powered by LibVLC 3.0.24.\n\nRuns completely portably — delete the vlc-winui folder to remove everything.",
            TextWrapping = TextWrapping.Wrap, MaxWidth = 400
        }, null, "Close");
    }

    // ==================== ALL VLC KEYBOARD SHORTCUTS (PreviewKeyDown!) ====================
    private void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_isDialogOpen) return;
        if (FocusManager.GetFocusedElement(RootGrid.XamlRoot) is TextBox) return;
        if (VisualTreeHelper.GetOpenPopupsForXamlRoot(RootGrid.XamlRoot).Count > 0) return;

        bool ctrl  = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        bool shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        bool alt   = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        // Let Ctrl+... MenuBar accelerators handle themselves cleanly
        if (ctrl && e.Key is not (VirtualKey.Left or VirtualKey.Right)) return;

        switch (e.Key)
        {
            case VirtualKey.Space when !shift && !alt: PlayPause_Click(sender, e); e.Handled = true; break;
            case VirtualKey.A when !shift && !alt: CycleAspectRatio(); e.Handled = true; break;
            case VirtualKey.C when !shift && !alt: CycleCrop(); e.Handled = true; break;
            case VirtualKey.Z when !shift && !alt: CycleZoom(); e.Handled = true; break;
            case VirtualKey.V when !shift && !alt: CycleSubtitleTrack(); e.Handled = true; break;
            case VirtualKey.B when !shift && !alt: CycleAudioTrack(); e.Handled = true; break;
            case VirtualKey.G when !shift && !alt: AdjustSubDelay(-50_000); e.Handled = true; break;
            case VirtualKey.H when !shift && !alt: AdjustSubDelay(50_000); e.Handled = true; break;
            case VirtualKey.J when !shift && !alt: AdjustAudioDelay(-50_000); e.Handled = true; break;
            case VirtualKey.K when !shift && !alt: AdjustAudioDelay(50_000); e.Handled = true; break;
            case VirtualKey.E when !shift && !alt: NextFrame_Click(sender, e); e.Handled = true; break;
            case VirtualKey.T when !shift && !alt:
                if (_mediaPlayer != null && _mediaPlayer.Length > 0)
                    ShowOsd($"{FormatTime(_mediaPlayer.Time)} / {FormatTime(_mediaPlayer.Length)}");
                e.Handled = true; break;
            case VirtualKey.L when !shift && !alt: Loop_Click(sender, e); e.Handled = true; break;
            case VirtualKey.R when !shift && !alt:
                ShuffleBtn.IsChecked = !(ShuffleBtn.IsChecked == true);
                Shuffle_Click(sender, e);
                e.Handled = true; break;
            case VirtualKey.S when shift: Snapshot_Click(sender, e); e.Handled = true; break;
            case VirtualKey.S when !alt: Stop_Click(sender, e); e.Handled = true; break;
            case VirtualKey.P when !shift && !alt: Prev_Click(sender, e); e.Handled = true; break;
            case VirtualKey.N when !shift && !alt: Next_Click(sender, e); e.Handled = true; break;
            case VirtualKey.M when !shift && !alt: Mute_Click(sender, e); e.Handled = true; break;
            case VirtualKey.F when !shift && !alt: SetFullscreen(!_isFullscreen); e.Handled = true; break;
            case VirtualKey.Escape when _isFullscreen && !ctrl && !alt: SetFullscreen(false); e.Handled = true; break;
            case VirtualKey.Right:
                SeekRelative(ctrl && alt ? 300_000 : (ctrl ? 60_000 : (shift ? 3_000 : 10_000)));
                e.Handled = true; break;
            case VirtualKey.Left:
                SeekRelative(ctrl && alt ? -300_000 : (ctrl ? -60_000 : (shift ? -3_000 : -10_000)));
                e.Handled = true; break;
            case VirtualKey.Up: AdjustVolume(5); e.Handled = true; break;
            case VirtualKey.Down: AdjustVolume(-5); e.Handled = true; break;
            case (VirtualKey)221: SpeedFaster_Click(sender, e); e.Handled = true; break;       // ]
            case (VirtualKey)219: SpeedSlower_Click(sender, e); e.Handled = true; break;       // [
            case VirtualKey.Add: SpeedFasterFine_Click(sender, e); e.Handled = true; break;
            case VirtualKey.Subtract:
            case (VirtualKey)189: SpeedSlowerFine_Click(sender, e); e.Handled = true; break;   // -
            case (VirtualKey)187 when shift: SpeedFasterFine_Click(sender, e); e.Handled = true; break; // +
            case (VirtualKey)187 when !shift: SpeedReset_Click(sender, e); e.Handled = true; break;     // =
        }
    }

    private void Quit_Click(object sender, RoutedEventArgs e) => Close();

    private void ShowOsd(string message)
    {
        OsdText.Text = message;
        OsdBadge.Opacity = 1;
        _osdHideTimer.Stop();
        _osdHideTimer.Start();
    }

    private static string FormatTime(long ms)
    {
        if (ms < 0) ms = 0;
        var ts = TimeSpan.FromMilliseconds(ms);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes:00}:{ts.Seconds:00}";
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        _isDisposed = true;
        SetCursorHidden(false);
        _blankCursor?.Dispose();
        _fsHideTimer.Stop();
        _osdHideTimer.Stop();
        _dwmTransitionRestoreTimer.Stop();
        _mediaPlayer?.Stop();
        VideoView.MediaPlayer = null;
        _equalizer?.Dispose();
        _mediaPlayer?.Dispose();
        _libVLC?.Dispose();
    }
}
