using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using System.Threading;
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
using Windows.Storage.Streams;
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
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    private const int GWL_STYLE = -16;
    private const long WS_CAPTION = 0x00C00000L;
    private const long WS_THICKFRAME = 0x00040000L;
    private const long WS_BORDER = 0x00800000L;
    private const long WS_DLGFRAME = 0x00400000L;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint DWMWA_COLOR_NONE = 0xFFFFFFFE;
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
    private readonly ScalarTransition _plOpacityTransition = new() { Duration = TimeSpan.FromMilliseconds(200) };
    private readonly Vector3Transition _plTranslationTransition = new() { Duration = TimeSpan.FromMilliseconds(240) };
    private readonly DispatcherTimer _dwmTransitionRestoreTimer;
    private int _fullscreenTransitionSeq;
    private long _fsEnteredAt;
    private int _seekWheelAccum;
    private long _wheelEventAt;
    private long _wheelSeekTargetMs = -1;
    private long _wheelSeekAt;
    private bool _wasMaximized;
    private bool _wasPlaylistOpen;
    private bool _isPlaylistOpen;
    private static readonly PropertyInfo? ProtectedCursorProp =
        typeof(UIElement).GetProperty("ProtectedCursor", BindingFlags.Instance | BindingFlags.NonPublic);
    private InputCursor? _blankCursor;
    private bool _isCursorHidden;

    private readonly ObservableCollection<PlaylistItem> _allItems = new();
    private readonly ObservableCollection<PlaylistItem> _visibleItems = new();
    private readonly List<string> _recentMedia = new();
    private readonly Dictionary<string, (long TimeMs, long LengthMs)> _resumePositions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (int AudioId, int SubId)> _rememberedTracks = new(StringComparer.OrdinalIgnoreCase);
    private string? _tracksRestoredForSource;
    private string? _pendingResumeSource;
    private long _pendingResumeMs;
    private long _lastResumeSaveAt;
    private readonly DispatcherTimer _resumeHideTimer;
    private string ResumeFilePath => Path.Combine(AppContext.BaseDirectory, "resume.txt");
    private string TracksFilePath => Path.Combine(AppContext.BaseDirectory, "tracks.txt");
    private bool _resumeEnabled = true;
    private bool _rememberTracks = true;
    private int _wheelSeekSec = 5;
    private int _volumeCap = 200;
    private bool _alwaysFitDefault = true;
    private bool _autoCheckUpdates = true;
    private long _lastUpdateCheckUtc;

    // Taskbar preview controls bridge
    private SystemMediaBridge? _mediaBridge;

    // Seek-bar hover preview & chapter ticks (powered by bundled LibVLC — zero ffmpeg dependency)
    private ChapterDescription[]? _chapters;
    private SeekThumbnailProvider? _thumbProvider;
    private WriteableBitmap? _seekPreviewBitmap;
    private int _seekPreviewBmpW;
    private int _seekPreviewBmpH;
    private long _shownThumbBucket = -1;
    private double _lastSeekHoverXInHost;
    private bool _isHoveringSeek;

    // Mini Player / Picture-in-Picture
    private bool _isPipMode;
    private PointInt32 _prePipPos;
    private SizeInt32 _prePipSize;
    private bool _prePipWasMaximized;
    private bool _prePipWasResizable = true;
    private IntPtr _savedPipStyle;
    private bool _prePipWasPlaylistOpen;
    private bool _prePipWasMinimal;
    private readonly DispatcherTimer _pipHideTimer;
    private bool _pipDragging;
    private POINT _pipDragStartCursor;
    private PointInt32 _pipDragStartPos;
    private string? _pipResizeEdge;
    private POINT _pipResizeStartCursor;
    private PointInt32 _pipResizeStartPos;
    private SizeInt32 _pipResizeStartSize;
    private bool _pipResizeCursorsSet;
    private bool _isMiniSeeking;

    // Audio-only Cover Art + Blurred Backdrop
    private bool _videoTrackDisabled;
    private bool _currentIsAudioOnly;
    private string? _lastArtworkSource;
    private SoftwareBitmapSource? _artworkBackdropSource;
    private readonly List<string> _loadedExternalSubUris = new();
    private readonly SubtitleSettings _subSettings = new();
    private readonly OpenSubtitlesSettings _osSettings = new();
    private readonly OpenSubtitlesClient _osClient = new();
    private bool _osRememberPassword;
    private string[]? _swapChainOptions;
    private bool _eqInitialized;
    private bool _reloadingEngine;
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
    private bool _alwaysFitWindow = true;
    private int _zoomIdx = 2; // 1:1 Original
    private int _deinterlaceState = -1; // -1=Automatic, 0=Off, 1=On
    private string _deinterlaceMode = "auto";
    private string _currentDeinterlace = "";
    private string _d3d11HdrMode = "auto";       // auto | generate
    private string _d3d11UpscaleMode = "linear"; // linear | point | processor | super
    private bool _isAlwaysOnTop;
    private bool _isMinimal;
    private bool _showAdvancedControls;
    private bool _showStatusBar;
    private bool _quitAtEnd;
    private AudioOutputChannel _currentStereo = AudioOutputChannel.Error;
    private string _selectedAudioDeviceId = "";
    private string _activeVisualization = "";
    private long _audioDelayUs;
    private long _subDelayUs;

    // A-B Loop
    private long _abStartMs = -1;
    private long _abEndMs = -1;
    private string _abLoopLabel = "A→B Loop: Set Point A";

    // Custom Bookmarks & Renderer Discovery
    private readonly Dictionary<string, List<long>> _bookmarks = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RendererDiscoverer> _rendererDiscoverers = new();
    private readonly List<RendererItem> _renderers = new();
    private RendererItem? _activeRenderer;

    private static readonly (string Label, string Value)[] AspectOptions =
    {
        ("Default", ""), ("16:9", "16:9"), ("4:3", "4:3"), ("1:1", "1:1"),
        ("16:10", "16:10"), ("2.21:1", "221:100"), ("2.35:1", "235:100"), ("2.39:1", "239:100"), ("5:4", "5:4")
    };

    private static readonly (string Label, string Value)[] CropOptions =
    {
        ("Default", ""), ("16:10", "16:10"), ("16:9", "16:9"), ("4:3", "4:3"), ("1.85:1", "185:100"),
        ("2.21:1", "221:100"), ("2.35:1", "235:100"), ("2.39:1", "239:100"), ("5:3", "5:3"),
        ("5:4", "5:4"), ("1:1", "1:1")
    };

    private static readonly (string Label, float Scale, string Tag)[] ZoomOptions =
    {
        ("1:4 Quarter", 0.25f, "0.25"), ("1:2 Half", 0.5f, "0.5"),
        ("1:1 Original", 1.0f, "1.0"), ("2:1 Double", 2.0f, "2.0")
    };

    private static readonly (string Label, string Mode)[] DeinterlaceOptions =
    {
        ("Off", ""), ("Discard", "discard"), ("Blend", "blend"), ("Mean", "mean"),
        ("Bob", "bob"), ("Linear", "linear"), ("X", "x"), ("Yadif", "yadif"),
        ("Yadif (2x)", "yadif2x"), ("Phosphor", "phosphor"), ("Film NTSC (IVTC)", "ivtc")
    };

    private readonly Slider[] _eqBandSliders = new Slider[10];
    private readonly TextBlock[] _eqBandLabels = new TextBlock[10];
    private Slider? _eqPreampSlider;
    private TextBlock? _eqPreampLabel;

    private readonly DispatcherTimer _fsHideTimer;
    private readonly DispatcherTimer _osdHideTimer;
    private readonly DispatcherTimer _formatHudTimer;
    private ContainerFormatInfo? _currentFormatInfo;
    private string? _formatInspectedSource;
    private string? _formatHudShownForSource;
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
        var playlistShadow = new ThemeShadow();
        playlistShadow.Receivers.Add(VideoHost);
        PlaylistPaneBorder.Shadow = playlistShadow;
        LoadRecentMedia();
        LoadResumePositions();
        LoadRememberedTracks();
        LoadSettings();
        BuildEqualizerUi();

        _mediaBridge = new SystemMediaBridge(
            _hwnd,
            onPlayPause: () => DispatcherQueue.TryEnqueue(() => { if (!_isDisposed) PlayPause_Click(this, new RoutedEventArgs()); }),
            onPrev: () => DispatcherQueue.TryEnqueue(() => { if (!_isDisposed) Prev_Click(this, new RoutedEventArgs()); }),
            onNext: () => DispatcherQueue.TryEnqueue(() => { if (!_isDisposed) Next_Click(this, new RoutedEventArgs()); }));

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
            if (_isPipMode)
                ApplyResumeBannerMode(pip: true);
        };

        _osdHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.3) };
        _osdHideTimer.Tick += (_, _) =>
        {
            OsdBadge.Opacity = 0;
            _osdHideTimer.Stop();
        };

        _formatHudTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.5) };
        _formatHudTimer.Tick += (_, _) =>
        {
            FormatHudPanel.Opacity = 0;
            OsdBadge.Translation = Vector3.Zero;
            _formatHudTimer.Stop();
        };

        _resumeHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _resumeHideTimer.Tick += (_, _) => HideResumeBanner();

        _thumbProvider = new SeekThumbnailProvider(frame =>
            DispatcherQueue.TryEnqueue(() => RenderSeekThumbnail(frame)));

        _pipHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _pipHideTimer.Tick += (_, _) =>
        {
            if (_isPipMode && !_pipDragging) SetMiniPlayerOverlayVisible(false);
            _pipHideTimer.Stop();
        };

        // Use PreviewKeyDown so A/C/V/B/Z/G/H/J/K/Space/Arrows intercept before Buttons/Sliders double-handle them;
        // attach RightTapped with handledEventsToo=true so SwapChainPanel never swallows right-clicks.
        RootGrid.Loaded += (_, _) =>
        {
            UpdateTitleBarInsets();
            _mediaBridge?.EnsureThumbButtons();
            _ = AutoCheckUpdatesOnStartupAsync();
        };
        RootGrid.SizeChanged += (_, _) => UpdateTitleBarInsets();
        RootGrid.PreviewKeyDown += RootGrid_PreviewKeyDown;
        RootGrid.PointerExited += (_, _) =>
        {
            if (_isPipMode && !_pipDragging)
            {
                _pipHideTimer.Stop();
                SetMiniPlayerOverlayVisible(false);
            }
        };
        VideoHost.AddHandler(UIElement.RightTappedEvent, new RightTappedEventHandler(VideoHost_RightTapped), true);
        SeekSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(SeekSlider_PointerPressed), true);
        SeekSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(SeekSlider_PointerReleased), true);
        MiniPlayerSeekSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(MiniSeekSlider_PointerPressed), true);
        MiniPlayerSeekSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(MiniSeekSlider_PointerReleased), true);
        MiniPlayerSeekSlider.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(SeekRow_PointerWheelChanged), true);
        SeekSlider.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(SeekSlider_PointerMoved), true);
        SeekSlider.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler(SeekSlider_PointerExited), true);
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

    private static readonly List<string> _sessionLogs = new();
    private static void Log(string msg)
    {
        string line = $"[{DateTime.Now:HH:mm:ss.fff}] {msg}";
        lock (_sessionLogs)
        {
            _sessionLogs.Add(line);
            if (_sessionLogs.Count > 500) _sessionLogs.RemoveAt(0);
        }
        try
        {
            File.AppendAllText(
                Path.Combine(AppContext.BaseDirectory, "vlc_debug.log"),
                line + "\r\n");
        }
        catch { }
    }

    // ==================== LIBVLC INITIALIZATION & HOT RELOAD ====================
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

            _swapChainOptions = e.SwapChainOptions != null ? e.SwapChainOptions.ToArray() : Array.Empty<string>();
            CreateLibVlcEngine();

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

    private void CreateLibVlcEngine()
    {
        var opts = new List<string>();
        if (_swapChainOptions != null) opts.AddRange(_swapChainOptions);
        opts.Add("--no-osd");
        opts.Add($"--deinterlace={_deinterlaceState}");
        if (_deinterlaceMode != "auto")
            opts.Add($"--deinterlace-mode={_deinterlaceMode}");
        if (_d3d11HdrMode != "auto")
        {
            if (_d3d11HdrMode != "generate" || DisplayHdrInfo.DetectNvidiaTrueHdrSupport().Supported)
                opts.Add($"--d3d11-hdr-mode={_d3d11HdrMode}");
        }
        if (_d3d11UpscaleMode != "linear")
        {
            if (_d3d11UpscaleMode != "super" || DisplayHdrInfo.DetectSuperResolutionSupport().AnySupported)
                opts.Add($"--d3d11-upscale-mode={_d3d11UpscaleMode}");
        }
        opts.AddRange(_subSettings.ToLibVlcOptions());
        if (!string.IsNullOrEmpty(_activeVisualization))
        {
            opts.Add("--no-video");
            if (_activeVisualization == "goom")
            {
                opts.Add("--audio-visual=goom");
            }
            else
            {
                opts.Add("--audio-visual=visual");
                opts.Add($"--effect-list={_activeVisualization}");
            }
        }
        _libVLC = new LibVLC(opts.ToArray());
        _libVLC.Log += (_, logArgs) =>
        {
            string m = logArgs.Message ?? "";
            string mod = logArgs.Module ?? "";
            if (mod.Contains("direct3d11", StringComparison.OrdinalIgnoreCase)
                || m.Contains("VSR", StringComparison.OrdinalIgnoreCase)
                || m.Contains("VPE", StringComparison.OrdinalIgnoreCase)
                || m.Contains("AMF", StringComparison.OrdinalIgnoreCase)
                || m.Contains("Super Resolution", StringComparison.OrdinalIgnoreCase)
                || m.Contains("upscal", StringComparison.OrdinalIgnoreCase)
                || m.Contains("True HDR", StringComparison.OrdinalIgnoreCase)
                || m.Contains("colorspace", StringComparison.OrdinalIgnoreCase)
                || m.Contains("tonemap", StringComparison.OrdinalIgnoreCase))
            {
                string line = $"[{DateTime.Now:HH:mm:ss.fff}] [libvlc:{mod}] {m}";
                lock (_sessionLogs)
                {
                    _sessionLogs.Add(line);
                    if (_sessionLogs.Count > 500) _sessionLogs.RemoveAt(0);
                }
            }
        };

        _mediaPlayer = new MediaPlayer(_libVLC) { Volume = (int)Math.Round(VolumeSlider.Value) };
        if (!string.IsNullOrEmpty(_selectedAudioDeviceId))
            _mediaPlayer.SetOutputDevice(_selectedAudioDeviceId);
        VideoView.MediaPlayer = _mediaPlayer;

        if (!_eqInitialized)
        {
            _equalizer = new Equalizer();
            for (uint i = 0; i < _equalizer.PresetCount; i++)
                EqPresetCombo.Items.Add(_equalizer.PresetName(i));
            if (EqPresetCombo.Items.Count > 0)
                EqPresetCombo.SelectedIndex = 0;
            _eqInitialized = true;
        }
        else if (EqEnableSwitch.IsOn && _equalizer != null)
        {
            _mediaPlayer.SetEqualizer(_equalizer);
        }

        var mp = _mediaPlayer;
        mp.Playing += (_, _) => DispatcherQueue.TryEnqueue(() => { if (mp == _mediaPlayer) OnPlaying(); });
        mp.Paused += (_, _) => DispatcherQueue.TryEnqueue(() => { if (mp == _mediaPlayer) OnPaused(); });
        mp.Stopped += (_, _) => DispatcherQueue.TryEnqueue(() => { if (mp == _mediaPlayer) OnStopped(); });
        mp.EndReached += (_, _) => DispatcherQueue.TryEnqueue(() => { if (mp == _mediaPlayer) OnEndReached(); });
        mp.LengthChanged += (_, args) => DispatcherQueue.TryEnqueue(() => { if (mp == _mediaPlayer) OnLengthChanged(args.Length); });
        mp.TimeChanged += (_, args) => DispatcherQueue.TryEnqueue(() => { if (mp == _mediaPlayer) OnTimeChanged(args.Time); });
        mp.ESAdded += (_, _) => DispatcherQueue.TryEnqueue(() => { if (mp == _mediaPlayer) RefreshAllDynamicMenus(); });
        mp.ESDeleted += (_, _) => DispatcherQueue.TryEnqueue(() => { if (mp == _mediaPlayer) RefreshAllDynamicMenus(); });
        mp.ChapterChanged += (_, _) => DispatcherQueue.TryEnqueue(() => { if (mp == _mediaPlayer) RefreshTitleChapterMenus(); });
        mp.TitleChanged += (_, _) => DispatcherQueue.TryEnqueue(() => { if (mp == _mediaPlayer) { RefreshTitleChapterMenus(); RebuildChapterTicks(); } });
        mp.AudioDevice += (_, args) => DispatcherQueue.TryEnqueue(() =>
        {
            if (mp != _mediaPlayer || args.AudioDevice == null) return;
            _selectedAudioDeviceId = args.AudioDevice;
            RefreshAudioDeviceMenu();
        });
        mp.EncounteredError += (_, _) => DispatcherQueue.TryEnqueue(() => { if (mp == _mediaPlayer) ShowOsd("Playback error"); });

        StartRendererDiscovery();
        UpdatePlaybackMenuStates();
    }

    private void StartRendererDiscovery()
    {
        StopRendererDiscovery();
        if (_libVLC == null) return;
        try
        {
            foreach (var desc in _libVLC.RendererList)
            {
                var discoverer = new RendererDiscoverer(_libVLC, desc.Name);
                discoverer.ItemAdded += (_, e) => DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_renderers.Any(r => r.Name == e.RendererItem.Name))
                    {
                        _renderers.Add(e.RendererItem);
                        RefreshRendererMenu();
                    }
                });
                discoverer.ItemDeleted += (_, e) => DispatcherQueue.TryEnqueue(() =>
                {
                    _renderers.RemoveAll(r => r.Name == e.RendererItem.Name);
                    if (_activeRenderer?.Name == e.RendererItem.Name) _activeRenderer = null;
                    RefreshRendererMenu();
                });
                if (discoverer.Start())
                    _rendererDiscoverers.Add(discoverer);
                else
                    discoverer.Dispose();
            }
        }
        catch { }
        RefreshRendererMenu();
    }

    private void StopRendererDiscovery()
    {
        foreach (var d in _rendererDiscoverers)
        {
            try { d.Stop(); d.Dispose(); } catch { }
        }
        _rendererDiscoverers.Clear();
        _renderers.Clear();
        _activeRenderer = null;
    }

    private void RefreshRendererMenu()
    {
        RendererMenu.Items.Clear();
        var local = new ToggleMenuFlyoutItem { Text = "<Local>", IsChecked = _activeRenderer == null };
        local.Click += RendererLocal_Click;
        RendererMenu.Items.Add(local);
        RendererMenu.Items.Add(new MenuFlyoutSeparator());

        if (_renderers.Count == 0)
        {
            RendererMenu.Items.Add(new MenuFlyoutItem { Text = "Scanning...", IsEnabled = false });
            return;
        }

        foreach (var r in _renderers)
        {
            var item = r;
            var mi = new ToggleMenuFlyoutItem { Text = r.Name, IsChecked = _activeRenderer?.Name == r.Name };
            mi.Click += (_, _) =>
            {
                _activeRenderer = item;
                _mediaPlayer?.SetRenderer(item);
                ShowOsd($"Renderer: {item.Name}");
                RefreshRendererMenu();
            };
            RendererMenu.Items.Add(mi);
        }
    }

    private void RendererLocal_Click(object sender, RoutedEventArgs e)
    {
        _activeRenderer = null;
        _mediaPlayer?.SetRenderer(null);
        ShowOsd("Renderer: <Local>");
        RefreshRendererMenu();
    }

    private void UpdatePlaybackMenuStates()
    {
        bool hasMedia = _mediaPlayer?.Media != null && _currentItem != null;
        bool hasSeek = hasMedia && (_mediaPlayer?.Length ?? 0) > 0;
        bool hasPlaylist = _allItems.Count > 0;

        MenuJumpForward.IsEnabled = hasSeek;
        MenuJumpBackward.IsEnabled = hasSeek;
        MenuStop.IsEnabled = hasMedia;
        MenuPrev.IsEnabled = hasPlaylist;
        MenuNext.IsEnabled = hasPlaylist;
        bool hasVideo = hasMedia && (_mediaPlayer?.VideoTrackCount ?? 0) > 0 && string.IsNullOrEmpty(_activeVisualization);
        VideoTrackMenu.IsEnabled = hasVideo;
        MenuAlwaysFit.IsEnabled = hasVideo;
        AlwaysFitTickIcon.Opacity = _alwaysFitWindow ? 1 : 0;
        ZoomMenu.IsEnabled = hasVideo;
        AspectMenu.IsEnabled = hasVideo;
        CropMenu.IsEnabled = hasVideo;
        DeinterlaceMenu.IsEnabled = hasVideo;
        DeinterlaceModeMenu.IsEnabled = hasVideo;
        MenuTakeSnapshot.IsEnabled = hasVideo;

        BookmarksMenu.IsEnabled = hasMedia;
        AudioTrackMenu.IsEnabled = hasMedia && (_mediaPlayer?.AudioTrackDescription?.Length ?? 0) > 0;
        SubTrackMenu.IsEnabled = hasMedia && (_mediaPlayer?.SpuDescription?.Length ?? 0) > 0;
        RefreshStereoModeMenu();
        RefreshBookmarksMenu();
    }

    private void AddBookmark_Click(object sender, RoutedEventArgs e)
    {
        if (_currentItem == null || _mediaPlayer == null || _mediaPlayer.Length <= 0) return;
        if (!_bookmarks.TryGetValue(_currentItem.Source, out var list))
        {
            list = new List<long>();
            _bookmarks[_currentItem.Source] = list;
        }
        long ms = _mediaPlayer.Time;
        if (!list.Any(t => Math.Abs(t - ms) < 500))
        {
            list.Add(ms);
            list.Sort();
        }
        RefreshBookmarksMenu();
        ShowOsd($"Bookmark added: {FormatTime(ms)}");
    }

    private async void ManageBookmarks_Click(object sender, RoutedEventArgs e)
    {
        if (_currentItem == null) return;
        string source = _currentItem.Source;
        if (!_bookmarks.TryGetValue(source, out var list))
        {
            list = new List<long>();
            _bookmarks[source] = list;
        }

        var items = new ObservableCollection<string>(list.Select(FormatTime));
        var lv = new ListView
        {
            ItemsSource = items,
            Height = 200,
            SelectionMode = ListViewSelectionMode.Single
        };

        void SyncList()
        {
            items.Clear();
            foreach (long t in list) items.Add(FormatTime(t));
            RefreshBookmarksMenu();
        }

        var createBtn = new Button { Content = "Create", IsEnabled = _mediaPlayer != null && _mediaPlayer.Length > 0 };
        createBtn.Click += (_, _) =>
        {
            if (_mediaPlayer == null || _mediaPlayer.Length <= 0) return;
            long ms = _mediaPlayer.Time;
            if (!list.Any(t => Math.Abs(t - ms) < 500))
            {
                list.Add(ms);
                list.Sort();
                SyncList();
            }
        };

        var jumpBtn = new Button { Content = "Jump" };
        jumpBtn.Click += (_, _) =>
        {
            int idx = lv.SelectedIndex;
            if (idx >= 0 && idx < list.Count && _mediaPlayer != null && _mediaPlayer.Length > 0)
            {
                _mediaPlayer.Time = Math.Clamp(list[idx], 0, _mediaPlayer.Length);
                ShowOsd($"Bookmark: {FormatTime(list[idx])}");
            }
        };

        var delBtn = new Button { Content = "Delete" };
        delBtn.Click += (_, _) =>
        {
            int idx = lv.SelectedIndex;
            if (idx >= 0 && idx < list.Count)
            {
                list.RemoveAt(idx);
                SyncList();
            }
        };

        var clearBtn = new Button { Content = "Clear" };
        clearBtn.Click += (_, _) =>
        {
            list.Clear();
            SyncList();
        };

        lv.DoubleTapped += (_, _) =>
        {
            int idx = lv.SelectedIndex;
            if (idx >= 0 && idx < list.Count && _mediaPlayer != null && _mediaPlayer.Length > 0)
            {
                _mediaPlayer.Time = Math.Clamp(list[idx], 0, _mediaPlayer.Length);
                ShowOsd($"Bookmark: {FormatTime(list[idx])}");
            }
        };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(createBtn);
        buttons.Children.Add(jumpBtn);
        buttons.Children.Add(delBtn);
        buttons.Children.Add(clearBtn);

        var panel = new StackPanel { Spacing = 10, MinWidth = 340 };
        panel.Children.Add(lv);
        panel.Children.Add(buttons);

        await ShowDialogAsync("Edit Bookmarks", panel, null, "Close");
        if (list.Count == 0) _bookmarks.Remove(source);
    }

    private void RefreshBookmarksMenu()
    {
        BookmarksMenu.Items.Clear();
        if (_currentItem != null && _bookmarks.TryGetValue(_currentItem.Source, out var list) && list.Count > 0)
        {
            foreach (long ms in list)
            {
                long target = ms;
                var mi = new MenuFlyoutItem { Text = FormatTime(ms) };
                mi.Click += (_, _) =>
                {
                    if (_mediaPlayer != null && _mediaPlayer.Length > 0)
                    {
                        _mediaPlayer.Time = Math.Clamp(target, 0, _mediaPlayer.Length);
                        ShowOsd($"Bookmark: {FormatTime(target)}");
                    }
                };
                BookmarksMenu.Items.Add(mi);
            }
            BookmarksMenu.Items.Add(new MenuFlyoutSeparator());
        }

        var manageItem = new MenuFlyoutItem { Text = "Manage" };
        manageItem.KeyboardAccelerators.Add(new KeyboardAccelerator { Key = VirtualKey.B, Modifiers = VirtualKeyModifiers.Control });
        manageItem.Click += ManageBookmarks_Click;
        BookmarksMenu.Items.Add(manageItem);
    }

    private void ReloadLibVlcWithSubtitleSettings(string? osdMessage = null)
    {
        if (_swapChainOptions == null || _reloadingEngine) return;
        _reloadingEngine = true;
        try
        {
            PlaylistItem? savedItem = _currentItem;
            long savedTime = _mediaPlayer?.Time ?? 0;
            bool wasPlaying = _mediaPlayer?.IsPlaying == true;
            bool hadMedia = _mediaPlayer?.Media != null && savedItem != null;
            bool wasMuted = _mediaPlayer?.Mute == true;
            int savedVol = _mediaPlayer?.Volume ?? (int)Math.Round(VolumeSlider.Value);
            long savedAudioDelay = _audioDelayUs;
            long savedSubDelay = _subDelayUs;
            int savedAudioTrack = _mediaPlayer?.AudioTrack ?? -1;
            int savedSubTrack = _mediaPlayer?.Spu ?? -1;
            var savedExtSubs = _loadedExternalSubUris.ToList();

            var oldMp = _mediaPlayer;
            var oldLib = _libVLC;
            _mediaPlayer = null;
            _libVLC = null;
            StopRendererDiscovery();
            oldMp?.Stop();
            VideoView.MediaPlayer = null;
            oldMp?.Dispose();
            oldLib?.Dispose();

            CreateLibVlcEngine();
            if (_mediaPlayer == null || _libVLC == null) return;

            _mediaPlayer.Volume = savedVol;
            _mediaPlayer.Mute = wasMuted;
            _mediaPlayer.SetRate(_currentRate);
            if (_currentStereo != AudioOutputChannel.Error)
                _mediaPlayer.SetChannel(_currentStereo);
            string aspectVal = AspectOptions[_aspectIdx].Value;
            if (!string.IsNullOrEmpty(aspectVal)) _mediaPlayer.AspectRatio = aspectVal;
            string cropVal = CropOptions[_cropIdx].Value;
            if (!string.IsNullOrEmpty(cropVal)) _mediaPlayer.CropGeometry = cropVal;
            _mediaPlayer.Scale = _alwaysFitWindow ? 0f : ZoomOptions[_zoomIdx].Scale;
            if (!string.IsNullOrEmpty(_currentDeinterlace)) _mediaPlayer.SetDeinterlace(_currentDeinterlace);
            RefreshAudioDeviceMenu();

            if (hadMedia && savedItem != null)
            {
                _loadedExternalSubUris.Clear();
                _loadedExternalSubUris.AddRange(savedExtSubs);

                using var media = savedItem.IsNetworkUri
                    ? new Media(_libVLC, new Uri(savedItem.Source))
                    : new Media(_libVLC, savedItem.Source, FromType.FromPath);
                _mediaPlayer.Play(media);
                _mediaPlayer.SetRate(_currentRate);
                _audioDelayUs = savedAudioDelay;
                _subDelayUs = savedSubDelay;

                var mp = _mediaPlayer;
                _ = Task.Run(async () =>
                {
                    // Wait briefly for demuxer startup before restoring position, tracks, delays & external subs
                    for (int i = 0; i < 40 && !_isDisposed && mp == _mediaPlayer; i++)
                    {
                        if (mp.Length > 0) break;
                        await Task.Delay(50);
                    }
                    if (_isDisposed || mp != _mediaPlayer) return;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_isDisposed || mp != _mediaPlayer) return;
                        foreach (string uri in savedExtSubs)
                            mp.AddSlave(MediaSlaveType.Subtitle, uri, true);
                        if (savedTime > 0) mp.Time = savedTime;
                        if (savedAudioDelay != 0) mp.SetAudioDelay(savedAudioDelay);
                        if (savedSubDelay != 0) mp.SetSpuDelay(savedSubDelay);
                        if (savedAudioTrack >= 0) mp.SetAudioTrack(savedAudioTrack);
                        if (_subSettings.Enabled && savedSubTrack >= 0) mp.SetSpu(savedSubTrack);
                        if (!wasPlaying) mp.Pause();
                        ShowIdleScreen((_videoTrackDisabled || mp.VideoTrackCount <= 0) && string.IsNullOrEmpty(_activeVisualization));
                        RefreshAllDynamicMenus();
                    });
                });
            }

            ShowOsd(osdMessage ?? "Subtitle settings applied");
        }
        catch (Exception ex)
        {
            Log($"RELOAD FAILED: {ex}");
            ShowOsd($"Subtitle reload failed: {ex.Message}");
        }
        finally { _reloadingEngine = false; }
    }

    // ==================== PLAYBACK EVENTS ====================
    private void ShowIdleScreen(bool show)
    {
        VideoMask.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        bool showingArt = show && _currentIsAudioOnly && AudioArtCard.Visibility == Visibility.Visible;
        IdleEmblem.Visibility = (show && !showingArt) ? Visibility.Visible : Visibility.Collapsed;
        if (IdleHintText != null)
            IdleHintText.Visibility = (_mediaPlayer?.Media == null) ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
        {
            AudioArtCard.Visibility = Visibility.Collapsed;
            AudioArtBackdrop.Opacity = 0;
            AudioArtScrim.Opacity = 0;
        }
    }

    private void OnPlaying()
    {
        PlayPauseIcon.Glyph = "\uE769";
        MenuPlayPause.Text = "Pause";
        bool noVideoTrack = (_mediaPlayer?.VideoTrackCount ?? 0) <= 0 && string.IsNullOrEmpty(_activeVisualization);
        _currentIsAudioOnly = noVideoTrack;
        ShowIdleScreen(noVideoTrack || (_videoTrackDisabled && string.IsNullOrEmpty(_activeVisualization)));
        if (_isFullscreen && _controlsVisibleInFs)
        {
            _fsHideTimer.Stop();
            _fsHideTimer.Start();
        }
        UpdateBridgeState(playing: true);
        RefreshAllDynamicMenus();
        RefreshAudioDeviceMenu();
        UpdatePlaybackMenuStates();
        RebuildChapterTicks();
        TryRestoreRememberedTracks();
        UpdateTitle();
        if (_currentItem != null)
        {
            _ = UpdateAudioArtworkAndMetadataAsync(_currentItem);
            if (_formatHudShownForSource != _currentItem.Source)
                _ = InspectAndShowFormatHudAsync(_currentItem, forceShow: false);
        }
    }

    private void OnPaused()
    {
        PlayPauseIcon.Glyph = "\uE768";
        MenuPlayPause.Text = "Play";
        _fsHideTimer.Stop();
        UpdateBridgeState(playing: false);
        UpdatePlaybackMenuStates();
        if (_isFullscreen) SetFullscreenControlsVisible(true);
    }

    private void OnStopped()
    {
        PlayPauseIcon.Glyph = "\uE768";
        MenuPlayPause.Text = "Play";
        _videoTrackDisabled = false;
        _currentIsAudioOnly = false;
        ClearAudioArtwork();
        ShowIdleScreen(true);
        if (IdleHintText != null) IdleHintText.Visibility = Visibility.Visible;
        ElapsedText.Text = "00:00";
        UpdateDurationText(0, 0);
        _updatingSeekFromVlc = true;
        SeekSlider.Value = 0;
        if (MiniPlayerSeekSlider != null) MiniPlayerSeekSlider.Value = 0;
        if (MiniElapsedText != null) MiniElapsedText.Text = "00:00";
        if (MiniDurationText != null) MiniDurationText.Text = "00:00";
        _updatingSeekFromVlc = false;
        SetWindowTitle(null);
        _abStartMs = -1;
        _abEndMs = -1;
        _abLoopLabel = "A→B Loop: Set Point A";
        _formatHudShownForSource = null;
        FormatHudPanel.Opacity = 0;
        OsdBadge.Translation = Vector3.Zero;
        _formatHudTimer.Stop();
        _chapters = null;
        ChapterTicksCanvas.Children.Clear();
        _thumbProvider?.ClearMedia();
        HideSeekPreview(resetImage: true);
        UpdateBridgeState(playing: false);
        SyncAdvABLoopButton();
        RefreshTitleChapterMenus();
        UpdatePlaybackMenuStates();
    }

    private void OnEndReached()
    {
        if (_isDisposed) return;
        if (_currentItem != null)
        {
            _resumePositions.Remove(_currentItem.Source);
            SaveResumePositions();
        }
        HideResumeBanner();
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
        if (((!_videoTrackDisabled && _mediaPlayer?.VideoTrackCount > 0) || !string.IsNullOrEmpty(_activeVisualization)) && _mediaPlayer?.IsPlaying == true)
        {
            _currentIsAudioOnly = false;
            ClearAudioArtwork();
            ShowIdleScreen(false);
        }
        RebuildChapterTicks();
        TryRestoreRememberedTracks();
        RefreshTitleChapterMenus();
        UpdatePlaybackMenuStates();
        if (_currentItem != null && !_currentItem.IsNetworkUri && (_mediaPlayer?.VideoTrackCount ?? 0) > 0 && File.Exists(_currentItem.Source))
            _thumbProvider?.Warm(_currentItem.Source, GetActiveVideoDisplayAspect());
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
        if (_currentItem != null && !_reloadingEngine && Environment.TickCount64 - _lastResumeSaveAt > 5000)
        {
            _lastResumeSaveAt = Environment.TickCount64;
            SaveCurrentResumePosition(writeDisk: true);
        }
        ElapsedText.Text = FormatTime(timeMs);
        if (MiniElapsedText != null && !_isMiniSeeking) MiniElapsedText.Text = FormatTime(timeMs);
        long len = _mediaPlayer.Length;
        if (len > 0)
        {
            MaybeShowPendingResume(len);
            UpdateDurationText(timeMs, len);
            _updatingSeekFromVlc = true;
            double pct = Math.Clamp((double)timeMs / len * 1000.0, 0, 1000);
            SeekSlider.Value = pct;
            if (MiniPlayerSeekSlider != null && !_isMiniSeeking) MiniPlayerSeekSlider.Value = pct;
            _updatingSeekFromVlc = false;
        }
        if (!_videoTrackDisabled && _mediaPlayer.VideoTrackCount > 0 && _mediaPlayer.IsPlaying && (IdleEmblem.Visibility == Visibility.Visible || AudioArtCard.Visibility == Visibility.Visible))
        {
            _currentIsAudioOnly = false;
            ClearAudioArtwork();
            ShowIdleScreen(false);
        }
    }

    private void UpdateDurationText(long timeMs, long lengthMs)
    {
        if (lengthMs <= 0)
        {
            string zeroTxt = _showRemainingTime ? "−00:00" : "00:00";
            DurationText.Text = zeroTxt;
            if (MiniDurationText != null) MiniDurationText.Text = zeroTxt;
            if (StatusBarTime != null) StatusBarTime.Text = "00:00 / 00:00";
            return;
        }
        if (StatusBarTime != null)
            StatusBarTime.Text = $"{FormatTime(Math.Max(0, timeMs))} / {FormatTime(lengthMs)}";
        if (_showRemainingTime)
        {
            long rem = Math.Max(0, lengthMs - Math.Max(0, timeMs));
            string remTxt = $"−{FormatTime(rem)}";
            DurationText.Text = remTxt;
            if (MiniDurationText != null) MiniDurationText.Text = remTxt;
        }
        else
        {
            string totalTxt = FormatTime(lengthMs);
            DurationText.Text = totalTxt;
            if (MiniDurationText != null) MiniDurationText.Text = totalTxt;
        }
    }

    private void DurationBtn_Click(object sender, RoutedEventArgs e)
    {
        _showRemainingTime = !_showRemainingTime;
        string tip = _showRemainingTime
            ? "Remaining time (click for total)"
            : "Total time (click for remaining)";
        ToolTipService.SetToolTip(DurationBtn, tip);
        if (MiniDurationBtn != null) ToolTipService.SetToolTip(MiniDurationBtn, tip);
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
        if (StatusBarTitle != null)
            StatusBarTitle.Text = _activeWindowVideoTitle ?? "Ready";
        if (MiniPlayerTitle != null)
            MiniPlayerTitle.Text = _activeWindowVideoTitle ?? "VLC media player";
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

        if (_currentItem != null)
            SaveCurrentResumePosition(writeDisk: true);
        HideResumeBanner();

        foreach (var it in _allItems) it.IsPlaying = false;
        _currentItem = item;
        _currentIndex = _allItems.IndexOf(item);
        item.IsPlaying = true;
        PlaylistView.SelectedItem = item;
        _audioDelayUs = 0;
        _subDelayUs = 0;
        _loadedExternalSubUris.Clear();
        _abStartMs = -1;
        _abEndMs = -1;
        _abLoopLabel = "A→B Loop: Set Point A";
        _currentFormatInfo = null;
        _formatInspectedSource = null;
        _formatHudShownForSource = null;
        _tracksRestoredForSource = null;
        _chapters = null;
        ChapterTicksCanvas.Children.Clear();
        _thumbProvider?.ClearMedia();
        HideSeekPreview(resetImage: true);
        ClearAudioArtwork();
        _videoTrackDisabled = false;
        _currentIsAudioOnly = false;
        FormatHudPanel.Opacity = 0;
        OsdBadge.Translation = Vector3.Zero;
        _formatHudTimer.Stop();
        SyncAdvABLoopButton();

        if (_resumeEnabled && _resumePositions.TryGetValue(item.Source, out var saved) && saved.TimeMs > 0)
        {
            _pendingResumeSource = item.Source;
            _pendingResumeMs = saved.TimeMs;
        }
        else
        {
            _pendingResumeSource = null;
            _pendingResumeMs = 0;
        }
        _lastResumeSaveAt = Environment.TickCount64;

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
            else
            {
                if (_quitAtEnd) { Close(); return; }
                ShowIdleScreen(true);
                _mediaPlayer?.Stop();
                return;
            }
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
            string uri = new Uri(file.Path).AbsoluteUri;
            _mediaPlayer.AddSlave(MediaSlaveType.Subtitle, uri, true);
            if (!_loadedExternalSubUris.Contains(uri)) _loadedExternalSubUris.Add(uri);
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
                    string uri = new Uri(f.Path).AbsoluteUri;
                    _mediaPlayer?.AddSlave(MediaSlaveType.Subtitle, uri, true);
                    if (!_loadedExternalSubUris.Contains(uri)) _loadedExternalSubUris.Add(uri);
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
        bool hasMedia = _mediaPlayer?.Media != null && _currentItem != null;
        bool hasSeek = hasMedia && (_mediaPlayer?.Length ?? 0) > 0;
        bool hasPlaylist = _allItems.Count > 0;
        bool hasVideo = hasMedia && (_mediaPlayer?.VideoTrackCount ?? 0) > 0 && string.IsNullOrEmpty(_activeVisualization);

        // 1. Transport (matches classic VLC right-click root order)
        bool playing = _mediaPlayer?.IsPlaying == true;
        menu.Items.Add(MakeItem(playing ? "Pause" : "Play", playing ? "\uE769" : "\uE768", PlayPause_Click));
        menu.Items.Add(MakeItem("Stop", "\uE71A", Stop_Click, hasMedia));
        menu.Items.Add(MakeItem("Previous", "\uE892", Prev_Click, hasPlaylist));
        menu.Items.Add(MakeItem("Next", "\uE893", Next_Click, hasPlaylist));
        menu.Items.Add(MakeItem("Record", "\uEA3B", null, false));

        menu.Items.Add(new MenuFlyoutSeparator());

        // 2. Audio, Video, Subtitle, Playback
        menu.Items.Add(BuildAudioContextSubmenu(hasMedia));
        menu.Items.Add(BuildVideoContextSubmenu(hasVideo));
        menu.Items.Add(BuildSubtitleContextSubmenu(hasMedia));
        menu.Items.Add(BuildPlaybackContextSubmenu(playing, hasMedia, hasSeek, hasPlaylist));

        menu.Items.Add(new MenuFlyoutSeparator());

        // 3. View, Tools, Playlist, Open Media
        menu.Items.Add(BuildViewContextSubmenu());
        menu.Items.Add(BuildToolsContextSubmenu());
        menu.Items.Add(BuildPlaylistContextSubmenu());
        menu.Items.Add(BuildOpenMediaContextSubmenu());

        menu.Items.Add(new MenuFlyoutSeparator());

        // 4. Quit (shortcut hints intentionally omitted in right-click menu)
        menu.Items.Add(MakeItem("Quit", "\uE7E8", Quit_Click));
        return menu;
    }

    private MenuFlyoutSubItem BuildAudioContextSubmenu(bool hasMedia)
    {
        var sub = new MenuFlyoutSubItem { Text = "Audio" };
        var audioTrack = CloneTrackSubmenu("Audio Track", _mediaPlayer?.AudioTrackDescription, _mediaPlayer?.AudioTrack ?? -1, id => { _mediaPlayer?.SetAudioTrack(id); RecordCurrentTracks(audioIdOverride: id); RefreshAllDynamicMenus(); if (_currentItem != null) _ = InspectAndShowFormatHudAsync(_currentItem, forceShow: true, audioTrackIdOverride: id); });
        audioTrack.IsEnabled = hasMedia && (_mediaPlayer?.AudioTrackDescription?.Length ?? 0) > 0;
        sub.Items.Add(audioTrack);
        sub.Items.Add(BuildAudioDeviceSubmenu());
        sub.Items.Add(BuildStereoSubmenu());
        sub.Items.Add(new MenuFlyoutSeparator());
        sub.Items.Add(BuildVisualizationsSubmenu());
        sub.Items.Add(new MenuFlyoutSeparator());
        sub.Items.Add(MakeItem("Increase Volume", "\uE995", VolUp_Click));
        sub.Items.Add(MakeItem("Decrease Volume", "\uE993", VolDown_Click));
        sub.Items.Add(MakeItem(_mediaPlayer?.Mute == true ? "Unmute" : "Mute", "\uE74F", Mute_Click));
        return sub;
    }

    private MenuFlyoutSubItem BuildVideoContextSubmenu(bool hasVideo)
    {
        var sub = new MenuFlyoutSubItem { Text = "Video" };
        var videoTrack = CloneTrackSubmenu("Video Track", _mediaPlayer?.VideoTrackDescription, _videoTrackDisabled ? -1 : (_mediaPlayer?.VideoTrack ?? -1), ApplyVideoTrack);
        videoTrack.IsEnabled = hasVideo;
        sub.Items.Add(videoTrack);
        sub.Items.Add(new MenuFlyoutSeparator());
        sub.Items.Add(MakeCheckItem("Fullscreen", _isFullscreen, ToggleFullscreen_Click));
        sub.Items.Add(MakeCheckItem("Always Fit Window", _alwaysFitWindow, AlwaysFit_Click, hasVideo));
        sub.Items.Add(MakeItem("Set as Wallpaper", null, null, false));
        sub.Items.Add(new MenuFlyoutSeparator());
        var zoom = BuildZoomSubmenu();
        zoom.IsEnabled = hasVideo;
        sub.Items.Add(zoom);
        var aspect = BuildAspectSubmenu();
        aspect.IsEnabled = hasVideo;
        sub.Items.Add(aspect);
        var crop = BuildCropSubmenu();
        crop.IsEnabled = hasVideo;
        sub.Items.Add(crop);
        sub.Items.Add(new MenuFlyoutSeparator());
        var deint = BuildDeinterlaceStateSubmenu();
        deint.IsEnabled = hasVideo;
        sub.Items.Add(deint);
        var deintMode = BuildDeinterlaceModeSubmenu();
        deintMode.IsEnabled = hasVideo;
        sub.Items.Add(deintMode);
        sub.Items.Add(new MenuFlyoutSeparator());
        sub.Items.Add(MakeItem("Take Snapshot", null, Snapshot_Click, hasVideo));
        return sub;
    }

    private MenuFlyoutSubItem BuildSubtitleContextSubmenu(bool hasMedia)
    {
        var sub = new MenuFlyoutSubItem { Text = "Subtitle" };
        sub.Items.Add(MakeItem("Add Subtitle File...", null, AddSubtitle_Click));
        var subTrack = CloneTrackSubmenu("Sub Track", _mediaPlayer?.SpuDescription, _mediaPlayer?.Spu ?? -1, id => { _mediaPlayer?.SetSpu(id); RecordCurrentTracks(subIdOverride: id); RefreshAllDynamicMenus(); });
        subTrack.IsEnabled = hasMedia && (_mediaPlayer?.SpuDescription?.Length ?? 0) > 0;
        sub.Items.Add(subTrack);
        return sub;
    }

    private MenuFlyoutSubItem BuildPlaybackContextSubmenu(bool playing, bool hasMedia, bool hasSeek, bool hasPlaylist)
    {
        var sub = new MenuFlyoutSubItem { Text = "Playback" };
        var titles = BuildTitleSubmenu();
        titles.IsEnabled = hasMedia && (_mediaPlayer?.TitleDescription?.Length ?? 0) > 0;
        sub.Items.Add(titles);
        var chapters = BuildChapterSubmenu();
        chapters.IsEnabled = hasMedia && (_mediaPlayer?.ChapterCount ?? 0) > 0;
        sub.Items.Add(chapters);
        var programs = new MenuFlyoutSubItem { Text = "Program", IsEnabled = false };
        programs.Items.Add(new MenuFlyoutItem { Text = "No programs", IsEnabled = false });
        sub.Items.Add(programs);
        var bookmarks = BuildBookmarksSubmenu();
        bookmarks.IsEnabled = hasMedia;
        sub.Items.Add(bookmarks);
        sub.Items.Add(new MenuFlyoutSeparator());
        sub.Items.Add(BuildRendererSubmenu());
        sub.Items.Add(new MenuFlyoutSeparator());
        sub.Items.Add(BuildSpeedSubmenu());
        sub.Items.Add(new MenuFlyoutSeparator());
        sub.Items.Add(MakeItem("Jump Forward", "\uE72A", JumpForward_Click, hasSeek));
        sub.Items.Add(MakeItem("Jump Backward", "\uE72B", JumpBackward_Click, hasSeek));
        sub.Items.Add(MakeItem("Jump to Specific Time", null, GoToTime_Click));
        sub.Items.Add(new MenuFlyoutSeparator());
        sub.Items.Add(MakeItem(playing ? "Pause" : "Play", playing ? "\uE769" : "\uE768", PlayPause_Click));
        sub.Items.Add(MakeItem("Stop", "\uE71A", Stop_Click, hasMedia));
        sub.Items.Add(MakeItem("Previous", "\uE892", Prev_Click, hasPlaylist));
        sub.Items.Add(MakeItem("Next", "\uE893", Next_Click, hasPlaylist));
        sub.Items.Add(MakeItem("Record", "\uEA3B", null, false));
        return sub;
    }

    private MenuFlyoutSubItem BuildViewContextSubmenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "View" };
        sub.Items.Add(MakeItem("Playlist", "\uE8FD", TogglePlaylist_Click));
        sub.Items.Add(MakeCheckItem("Docked Playlist", true, null, false));
        sub.Items.Add(new MenuFlyoutSeparator());
        sub.Items.Add(MakeCheckItem("Always on top", _isAlwaysOnTop, ToggleAlwaysOnTop_Click));
        sub.Items.Add(new MenuFlyoutSeparator());
        sub.Items.Add(MakeCheckItem("Minimal Interface", _isMinimal, ToggleMinimal_Click));
        sub.Items.Add(MakeCheckItem("Dense Interface", _isDense, ToggleDense_Click));
        sub.Items.Add(MakeCheckItem("Fullscreen Interface", _isFullscreen, ToggleFullscreen_Click));
        sub.Items.Add(MakeCheckItem("Advanced Controls", _showAdvancedControls, ToggleAdvancedControls_Click));
        sub.Items.Add(MakeCheckItem("Status Bar", _showStatusBar, ToggleStatusBar_Click));
        sub.Items.Add(new MenuFlyoutSeparator());
        var addIf = new MenuFlyoutSubItem { Text = "Add Interface", IsEnabled = false };
        addIf.Items.Add(new MenuFlyoutItem { Text = "Console", IsEnabled = false });
        addIf.Items.Add(new MenuFlyoutItem { Text = "Telnet", IsEnabled = false });
        addIf.Items.Add(new MenuFlyoutItem { Text = "Web", IsEnabled = false });
        addIf.Items.Add(new MenuFlyoutItem { Text = "Mouse Gestures", IsEnabled = false });
        sub.Items.Add(addIf);
        sub.Items.Add(new MenuFlyoutSeparator());
        sub.Items.Add(MakeItem("VLsub", null, VLsub_Click));
        return sub;
    }

    private MenuFlyoutSubItem BuildToolsContextSubmenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "Tools" };
        sub.Items.Add(MakeItem("Effects and Filters", "\uE9E9", ToggleEqualizer_Click));
        sub.Items.Add(MakeItem("Track Synchronization", null, TrackSync_Click));
        sub.Items.Add(MakeItem("Media Information", "\uE946", MediaInfo_Click));
        sub.Items.Add(MakeItem("Codec Information", "\uE946", CodecInfo_Click));
        sub.Items.Add(MakeItem("VLM Configuration", null, null, false));
        sub.Items.Add(MakeItem("Program Guide", null, null, false));
        sub.Items.Add(MakeItem("Messages", "\uE756", Messages_Click));
        sub.Items.Add(MakeItem("Plugins and extensions", null, null, false));
        sub.Items.Add(new MenuFlyoutSeparator());
        sub.Items.Add(MakeItem("Customize Interface...", "\uE90F", null, false));
        sub.Items.Add(MakeItem("Preferences", "\uE713", SubtitleSettings_Click));
        return sub;
    }

    private MenuFlyoutSubItem BuildPlaylistContextSubmenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "Playlist" };
        if (_allItems.Count == 0)
        {
            sub.Items.Add(MakeItem("Empty", null, null, false));
            return sub;
        }
        foreach (var item in _allItems)
        {
            var target = item;
            string glyph = item.IsPlaying ? "\uE768" : "\uE8A5";
            sub.Items.Add(MakeItem(item.Title, glyph, (_, _) => PlayItem(target)));
        }
        return sub;
    }

    private MenuFlyoutSubItem BuildOpenMediaContextSubmenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "Open Media" };
        sub.Items.Add(MakeItem("Open File...", "\uE8E5", OpenFile_Click));
        sub.Items.Add(MakeItem("Open Folder...", "\uE8B7", OpenFolder_Click));
        sub.Items.Add(MakeItem("Open Disc...", "\uE958", OpenDisc_Click));
        sub.Items.Add(MakeItem("Open Network...", "\uE774", OpenNetwork_Click));
        sub.Items.Add(MakeItem("Open Capture Device...", "\uE714", null, false));
        return sub;
    }

    private MenuFlyoutSubItem BuildBookmarksSubmenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "Custom Bookmarks" };
        if (_currentItem != null && _bookmarks.TryGetValue(_currentItem.Source, out var list) && list.Count > 0)
        {
            foreach (long ms in list)
            {
                long target = ms;
                var mi = new MenuFlyoutItem { Text = FormatTime(ms) };
                mi.Click += (_, _) =>
                {
                    if (_mediaPlayer != null && _mediaPlayer.Length > 0)
                    {
                        _mediaPlayer.Time = Math.Clamp(target, 0, _mediaPlayer.Length);
                        ShowOsd($"Bookmark: {FormatTime(target)}");
                    }
                };
                sub.Items.Add(mi);
            }
            sub.Items.Add(new MenuFlyoutSeparator());
        }
        sub.Items.Add(MakeItem("Manage", null, ManageBookmarks_Click));
        return sub;
    }

    private MenuFlyoutSubItem BuildRendererSubmenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "Renderer" };
        var local = new ToggleMenuFlyoutItem { Text = "<Local>", IsChecked = _activeRenderer == null };
        local.Click += RendererLocal_Click;
        sub.Items.Add(local);
        sub.Items.Add(new MenuFlyoutSeparator());
        if (_renderers.Count == 0)
        {
            sub.Items.Add(new MenuFlyoutItem { Text = "Scanning...", IsEnabled = false });
            return sub;
        }
        foreach (var r in _renderers)
        {
            var item = r;
            var mi = new ToggleMenuFlyoutItem { Text = r.Name, IsChecked = _activeRenderer?.Name == r.Name };
            mi.Click += (_, _) =>
            {
                _activeRenderer = item;
                _mediaPlayer?.SetRenderer(item);
                ShowOsd($"Renderer: {item.Name}");
                RefreshRendererMenu();
            };
            sub.Items.Add(mi);
        }
        return sub;
    }

    private MenuFlyoutSubItem BuildSpeedSubmenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "Speed" };
        sub.Items.Add(MakeItem("Faster", null, SpeedFaster_Click));
        sub.Items.Add(MakeItem("Faster (fine)", null, SpeedFasterFine_Click));
        sub.Items.Add(new MenuFlyoutSeparator());
        sub.Items.Add(MakeItem("Normal Speed", null, SpeedReset_Click));
        sub.Items.Add(new MenuFlyoutSeparator());
        sub.Items.Add(MakeItem("Slower (fine)", null, SpeedSlowerFine_Click));
        sub.Items.Add(MakeItem("Slower", null, SpeedSlower_Click));
        return sub;
    }

    private MenuFlyoutSubItem BuildVisualizationsSubmenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "Visualizations" };
        (string Label, string Tag)[] items =
        {
            ("Disable", ""),
            ("Spectrometer", "spectrometer"),
            ("Scope", "scope"),
            ("Spectrum", "spectrum"),
            ("VU meter", "vuMeter"),
            ("Goom", "goom")
        };
        foreach (var (label, tag) in items)
        {
            var mi = new ToggleMenuFlyoutItem
            {
                Text = label,
                Tag = tag,
                IsChecked = string.Equals(_activeVisualization, tag, StringComparison.Ordinal)
            };
            mi.Click += Visualization_Click;
            sub.Items.Add(mi);
        }
        return sub;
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
            string current = _selectedAudioDeviceId;
            if (devices == null || devices.Length == 0)
            {
                sub.Items.Add(new MenuFlyoutItem { Text = "Default", IsEnabled = false });
                return sub;
            }
            if (!devices.Any(d => (d.DeviceIdentifier ?? "") == current))
                current = "";
            foreach (var dev in devices)
            {
                string devId = dev.DeviceIdentifier ?? "";
                string desc = string.IsNullOrWhiteSpace(dev.Description) ? (devId == "" ? "Default" : devId) : dev.Description;
                var mi = new ToggleMenuFlyoutItem { Text = desc, IsChecked = devId == current };
                mi.Click += (_, _) =>
                {
                    _selectedAudioDeviceId = devId;
                    _mediaPlayer?.SetOutputDevice(devId);
                    ShowOsd($"Audio: {desc}");
                    RefreshAudioDeviceMenu();
                };
                sub.Items.Add(mi);
            }
        }
        catch
        {
            sub.Items.Add(new MenuFlyoutItem { Text = "Default", IsEnabled = false });
        }
        return sub;
    }

    private static MenuFlyoutItem MakeItem(string text, string? glyph, RoutedEventHandler? handler, bool isEnabled = true)
    {
        var item = new MenuFlyoutItem { Text = text, IsEnabled = isEnabled };
        if (glyph != null) item.Icon = new FontIcon { Glyph = glyph };
        if (handler != null) item.Click += handler;
        return item;
    }

    private static MenuFlyoutItem MakeCheckItem(string text, bool isChecked, RoutedEventHandler? handler, bool isEnabled = true)
    {
        var item = new MenuFlyoutItem
        {
            Text = text,
            IsEnabled = isEnabled,
            Icon = new FontIcon { Glyph = "\uE73E", Opacity = isChecked ? 1 : 0 }
        };
        if (handler != null) item.Click += handler;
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

    private MenuFlyoutSubItem BuildDeinterlaceStateSubmenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "Deinterlace" };
        (string Label, string Tag, int State)[] states =
        {
            ("Off", "0", 0),
            ("Automatic", "-1", -1),
            ("On", "1", 1)
        };
        foreach (var (label, tag, state) in states)
        {
            var mi = new ToggleMenuFlyoutItem { Text = label, Tag = tag, IsChecked = _deinterlaceState == state };
            mi.Click += DeinterlaceState_Click;
            sub.Items.Add(mi);
        }
        return sub;
    }

    private MenuFlyoutSubItem BuildDeinterlaceModeSubmenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "Deinterlace mode" };
        (string Label, string Mode)[] modes =
        {
            ("Auto", "auto"), ("Discard", "discard"), ("Blend", "blend"), ("Mean", "mean"),
            ("Bob", "bob"), ("Linear", "linear"), ("X", "x"), ("Yadif", "yadif"),
            ("Yadif (2x)", "yadif2x"), ("Phosphor", "phosphor"), ("Film NTSC (IVTC)", "ivtc")
        };
        foreach (var (label, mode) in modes)
        {
            var mi = new ToggleMenuFlyoutItem { Text = label, Tag = mode, IsChecked = string.Equals(_deinterlaceMode, mode, StringComparison.Ordinal) };
            mi.Click += DeinterlaceMode_Click;
            sub.Items.Add(mi);
        }
        return sub;
    }

    private MenuFlyoutSubItem BuildStereoSubmenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "Stereo Mode" };
        var opts = GetStereoModeOptions();
        if (opts.Length == 0)
        {
            sub.IsEnabled = false;
            sub.Items.Add(new MenuFlyoutItem { Text = "Unavailable", IsEnabled = false });
            return sub;
        }
        int current = GetCurrentStereoChannel(opts);
        foreach (var (label, chVal) in opts)
        {
            var mi = new ToggleMenuFlyoutItem { Text = label, IsChecked = chVal == current };
            int val = chVal;
            string lbl = label;
            mi.Click += (_, _) =>
            {
                _currentStereo = (AudioOutputChannel)val;
                _mediaPlayer?.SetChannel((AudioOutputChannel)val);
                SyncRadioGroup(StereoModeMenu, val.ToString());
                ShowOsd($"Stereo: {lbl}");
            };
            sub.Items.Add(mi);
        }
        return sub;
    }

    private (string Label, int Value)[] GetStereoModeOptions()
    {
        uint channels = 0;
        if (_mediaPlayer?.Media?.Tracks != null)
        {
            int activeAudioId = _mediaPlayer.AudioTrack;
            foreach (var tr in _mediaPlayer.Media.Tracks)
            {
                if (tr.TrackType != TrackType.Audio) continue;
                if (activeAudioId <= 0 || tr.Id == activeAudioId)
                {
                    channels = tr.Data.Audio.Channels;
                    if (tr.Id == activeAudioId) break;
                }
            }
        }

        if (channels == 1)
            return Array.Empty<(string, int)>();
        if (channels == 2)
            return new[]
            {
                ("Mono", 7), ("Stereo", 1), ("Left", 3), ("Right", 4), ("Reverse stereo", 2)
            };
        // Multichannel (e.g. 5.1/7.1) or unknown — matches VLC's output.c order
        return new[]
        {
            ("Mono", 7), ("Original", 0), ("Stereo", 1), ("Headphones", 6)
        };
    }

    private int GetCurrentStereoChannel((string Label, int Value)[] opts)
    {
        int ch = _mediaPlayer != null ? (int)_mediaPlayer.Channel : (int)_currentStereo;
        if (ch == (int)AudioOutputChannel.Error || !opts.Any(o => o.Value == ch))
        {
            if (_currentStereo != AudioOutputChannel.Error && opts.Any(o => o.Value == (int)_currentStereo))
                ch = (int)_currentStereo;
            else if (opts.Any(o => o.Value == 0))
                ch = 0; // Original (multichannel default in VLC output.c)
            else if (opts.Any(o => o.Value == 1))
                ch = 1; // Stereo (2ch default in VLC output.c)
            else if (opts.Length > 0)
                ch = opts[0].Value;
        }
        return ch;
    }

    private void RefreshStereoModeMenu()
    {
        StereoModeMenu.Items.Clear();
        bool hasMedia = _mediaPlayer?.Media != null && _currentItem != null;
        var opts = GetStereoModeOptions();
        StereoModeMenu.IsEnabled = hasMedia && (_mediaPlayer?.AudioTrackDescription?.Length ?? 0) > 0 && opts.Length > 0;
        if (opts.Length == 0)
        {
            StereoModeMenu.Items.Add(new MenuFlyoutItem { Text = "Unavailable", IsEnabled = false });
            return;
        }
        int current = GetCurrentStereoChannel(opts);
        foreach (var (label, chVal) in opts)
        {
            var mi = new ToggleMenuFlyoutItem
            {
                Text = label,
                Tag = chVal.ToString(),
                IsChecked = chVal == current
            };
            int val = chVal;
            string lbl = label;
            mi.Click += (_, _) =>
            {
                _currentStereo = (AudioOutputChannel)val;
                _mediaPlayer?.SetChannel((AudioOutputChannel)val);
                SyncRadioGroup(StereoModeMenu, val.ToString());
                ShowOsd($"Stereo: {lbl}");
            };
            StereoModeMenu.Items.Add(mi);
        }
    }

    private static void SyncRadioGroup(MenuFlyoutSubItem menu, string activeTag)
    {
        foreach (var item in menu.Items)
        {
            if (item is ToggleMenuFlyoutItem radio)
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
        SaveCurrentResumePosition(writeDisk: true);
        HideResumeBanner();
        ShowIdleScreen(true);
        if (IdleHintText != null) IdleHintText.Visibility = Visibility.Visible;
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
            _abLoopLabel = $"A→B Loop: Set Point B (A={FormatTime(_abStartMs)})";
            ShowOsd($"Loop A: {FormatTime(_abStartMs)}");
        }
        else if (_abEndMs < 0)
        {
            if (_mediaPlayer.Time > _abStartMs + 200)
            {
                _abEndMs = _mediaPlayer.Time;
                _abLoopLabel = $"A→B Loop: Clear ({FormatTime(_abStartMs)}–{FormatTime(_abEndMs)})";
                ShowOsd($"Loop A–B: {FormatTime(_abStartMs)} – {FormatTime(_abEndMs)}");
            }
            else ShowOsd("Point B must be after Point A");
        }
        else
        {
            _abStartMs = -1;
            _abEndMs = -1;
            _abLoopLabel = "A→B Loop: Set Point A";
            ShowOsd("A–B Loop cleared");
        }
        SyncAdvABLoopButton();
    }

    private void SyncAdvABLoopButton()
    {
        if (AdvABLoopBtn == null) return;
        AdvABLoopBtn.IsChecked = _abStartMs >= 0;
        ToolTipService.SetToolTip(AdvABLoopBtn, _abLoopLabel);
    }

    private void ToggleAdvancedControls_Click(object sender, RoutedEventArgs e)
    {
        _showAdvancedControls = !_showAdvancedControls;
        AdvancedControlsTickIcon.Opacity = _showAdvancedControls ? 1 : 0;
        AdvancedControlsRow.Visibility = _showAdvancedControls ? Visibility.Visible : Visibility.Collapsed;
        ShowOsd(_showAdvancedControls ? "Advanced Controls: On" : "Advanced Controls: Off");
    }

    private void ToggleStatusBar_Click(object sender, RoutedEventArgs e)
    {
        _showStatusBar = !_showStatusBar;
        StatusBarTickIcon.Opacity = _showStatusBar ? 1 : 0;
        StatusBarRow.Visibility = _showStatusBar ? Visibility.Visible : Visibility.Collapsed;
        ShowOsd(_showStatusBar ? "Status Bar: On" : "Status Bar: Off");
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

    private void AlwaysFit_Click(object sender, RoutedEventArgs e)
    {
        _alwaysFitWindow = !_alwaysFitWindow;
        AlwaysFitTickIcon.Opacity = _alwaysFitWindow ? 1 : 0;
        if (_mediaPlayer != null)
            _mediaPlayer.Scale = _alwaysFitWindow ? 0f : ZoomOptions[_zoomIdx].Scale;
        ShowOsd(_alwaysFitWindow ? "Always Fit Window: On" : $"Zoom: {ZoomOptions[_zoomIdx].Label}");
    }

    private void ApplyZoom(int idx)
    {
        _zoomIdx = ((idx % ZoomOptions.Length) + ZoomOptions.Length) % ZoomOptions.Length;
        _alwaysFitWindow = false;
        if (_mediaPlayer != null) _mediaPlayer.Scale = ZoomOptions[_zoomIdx].Scale;
        SyncRadioGroup(ZoomMenu, ZoomOptions[_zoomIdx].Tag);
        AlwaysFitTickIcon.Opacity = 0;
        ShowOsd($"Zoom: {ZoomOptions[_zoomIdx].Label}");
    }

    private void CycleZoom() => ApplyZoom(_zoomIdx + 1);

    private void DeinterlaceState_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem mi || !int.TryParse(mi.Tag as string, out int state)) return;
        _deinterlaceState = state;
        if (state == 1)
        {
            string eff = _deinterlaceMode == "auto" ? "blend" : _deinterlaceMode;
            _currentDeinterlace = eff;
            _mediaPlayer?.SetDeinterlace(eff);
        }
        else
        {
            _currentDeinterlace = "";
            _mediaPlayer?.SetDeinterlace(null);
        }
        SyncRadioGroup(DeinterlaceMenu, state.ToString());
        ShowOsd($"Deinterlace: {mi.Text}");
    }

    private void DeinterlaceMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem mi) return;
        _deinterlaceMode = mi.Tag as string ?? "auto";
        SyncRadioGroup(DeinterlaceModeMenu, _deinterlaceMode);
        if (_deinterlaceState == 1)
        {
            string eff = _deinterlaceMode == "auto" ? "blend" : _deinterlaceMode;
            _currentDeinterlace = eff;
            _mediaPlayer?.SetDeinterlace(eff);
        }
        ShowOsd($"Deinterlace mode: {mi.Text}");
    }

    private void ApplyDeinterlace(string mode, string label)
    {
        if (string.IsNullOrEmpty(mode))
        {
            _deinterlaceState = 0;
            _currentDeinterlace = "";
            _mediaPlayer?.SetDeinterlace(null);
        }
        else
        {
            _deinterlaceState = 1;
            _deinterlaceMode = mode;
            _currentDeinterlace = mode;
            _mediaPlayer?.SetDeinterlace(mode);
        }
        SyncRadioGroup(DeinterlaceMenu, _deinterlaceState.ToString());
        SyncRadioGroup(DeinterlaceModeMenu, _deinterlaceMode);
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
        if (sender is MenuFlyoutItem mi && int.TryParse(mi.Tag as string, out int chVal))
        {
            _currentStereo = (AudioOutputChannel)chVal;
            _mediaPlayer?.SetChannel((AudioOutputChannel)chVal);
            SyncRadioGroup(StereoModeMenu, chVal.ToString());
            ShowOsd($"Stereo: {mi.Text}");
        }
    }

    private void Visualization_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem mi) return;
        string vis = mi.Tag as string ?? "";
        if (vis == _activeVisualization) return;
        _activeVisualization = vis;
        SyncRadioGroup(VisualizationsMenu, vis);
        ReloadLibVlcWithSubtitleSettings(string.IsNullOrEmpty(vis) ? "Visualization: Off" : $"Visualization: {mi.Text}");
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
        RecordCurrentTracks(audioIdOverride: next.Id);
        ShowOsd($"Audio track: {next.Name}");
        RefreshAllDynamicMenus();
        if (_currentItem != null)
            _ = InspectAndShowFormatHudAsync(_currentItem, forceShow: true, audioTrackIdOverride: next.Id);
    }

    private void CycleSubtitleTrack()
    {
        if (_mediaPlayer == null) return;
        var tracks = _mediaPlayer.SpuDescription;
        if (tracks.Length == 0) { ShowOsd("No subtitle tracks"); return; }
        int idx = Array.FindIndex(tracks, t => t.Id == _mediaPlayer.Spu);
        var next = tracks[(idx + 1) % tracks.Length];
        _mediaPlayer.SetSpu(next.Id);
        RecordCurrentTracks(subIdOverride: next.Id);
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
        double next = Math.Clamp(VolumeSlider.Value + delta, 0, _volumeCap);
        VolumeSlider.Value = next;
        ShowOsd($"Volume {(int)next}%");
    }

    private void UpdateVolumeGlyph(int vol, bool muted)
    {
        string glyph = (muted || vol == 0) ? "\uE74F"
            : (vol < 35 ? "\uE993" : (vol < 70 ? "\uE994" : "\uE995"));
        if (VolumeIcon != null) VolumeIcon.Glyph = glyph;
    }

    private void ApplyVolumeCap()
    {
        if (VolumeSlider == null) return;
        VolumeSlider.Maximum = _volumeCap;
        if (VolumeSlider.Value > _volumeCap)
            VolumeSlider.Value = _volumeCap;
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
        if (SpeedFlyoutResetBtn != null) SpeedFlyoutResetBtn.Content = $"{_currentRate:0.00}×";
        if (StatusBarSpeed != null) StatusBarSpeed.Text = $"{_currentRate:0.00}×";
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
        FullscreenTickIcon.Opacity = enable ? 1 : 0;
        ViewFullscreenTickIcon.Opacity = enable ? 1 : 0;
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
            _wasPlaylistOpen = _isPlaylistOpen;

            // Hide chrome & expand Stage over all rows so Light-mode Mica/titlebar can never leak 1px at top/bottom
            _windowBackdrop ??= SystemBackdrop;
            SystemBackdrop = null;
            ExtendsContentIntoTitleBar = false;
            TitleBarRow.Height = new GridLength(0);
            AppTitleBar.Visibility = Visibility.Collapsed;
            MenuBarHost.Visibility = Visibility.Collapsed;
            Grid.SetRow(StageContainer, 0);
            Grid.SetRowSpan(StageContainer, 3);
            if (_wasPlaylistOpen)
                SetPlaylistOpen(false, animate: false);
            PlaylistBtn.IsChecked = false;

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
                ApplyPlaylistCardMargin();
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
            Grid.SetRow(StageContainer, 2);
            Grid.SetRowSpan(StageContainer, 1);
            ApplyPlaylistCardMargin();
            if (_windowBackdrop != null)
                SystemBackdrop = _windowBackdrop;
            ControlBar.Background = GetThemeBrush("TransportBarAcrylicBrush");
            ControlBar.BorderBrush = GetThemeBrush("DividerStrokeColorDefaultBrush") ?? ControlBar.BorderBrush;

            TitleBarRow.Height = new GridLength(_isDense ? 30 : 36);
            AppTitleBar.Visibility = Visibility.Visible;
            MenuBarHost.Visibility = _isMinimal ? Visibility.Collapsed : Visibility.Visible;

            Grid.SetRow(ControlBar, 1);
            DockedBarRow.Height = GridLength.Auto;
            ControlBar.VerticalAlignment = VerticalAlignment.Stretch;
            ControlBar.HorizontalAlignment = HorizontalAlignment.Stretch;
            ControlBar.MaxWidth = double.PositiveInfinity;
            ControlBar.Width = double.NaN;
            ControlBar.Margin = new Thickness(0);
            ControlBar.CornerRadius = new CornerRadius(0);
            ControlBar.BorderThickness = new Thickness(0);

            _controlsVisibleInFs = true;
            ControlBar.Opacity = 1;
            ControlBar.IsHitTestVisible = true;
            ControlBar.Translation = Vector3.Zero;

            if (_wasPlaylistOpen)
                SetPlaylistOpen(true, animate: false);

            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_isDisposed || seq != _fullscreenTransitionSeq || _isFullscreen) return;
                ControlBar.OpacityTransition = _barOpacityTransition;
                ControlBar.TranslationTransition = _barTranslationTransition;
            });
        }

        if (_currentItem != null && _d3d11UpscaleMode is "super" or "processor")
        {
            var item = _currentItem;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_isDisposed || seq != _fullscreenTransitionSeq || _currentItem?.Source != item.Source) return;
                _ = InspectAndShowFormatHudAsync(item, forceShow: true);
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
        ControlBar.Translation = new Vector3(GetFullscreenBarOffsetX(), visible ? 0 : 16, 0);
    }

    private void RootGrid_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_isPipMode)
        {
            SetMiniPlayerOverlayVisible(true);
            if (!_pipDragging)
            {
                _pipHideTimer.Stop();
                _pipHideTimer.Start();
            }
            return;
        }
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

    private void VideoHost_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_isPipMode) { SetPipMode(false); return; }
        SetFullscreen(!_isFullscreen);
    }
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
        long step = ctrl ? 30_000 : (shift ? 2_000 : _wheelSeekSec * 1000L);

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
    private void TogglePlaylist_Click(object sender, RoutedEventArgs e) => SetPlaylistOpen(!_isPlaylistOpen);
    private void ClosePlaylist_Click(object sender, RoutedEventArgs e) => SetPlaylistOpen(false);

    private float GetFullscreenBarOffsetX()
    {
        if (!_isFullscreen || !_isPlaylistOpen) return 0f;
        double reserved = _isDense ? 284 : 350;
        return -(float)(reserved / 2.0);
    }

    private void UpdateFullscreenBarLayout()
    {
        if (!_isFullscreen) return;
        double stdMaxW = _isDense ? 780 : 960;
        double sidePad = _isDense ? 16 : 24;
        if (_isPlaylistOpen && StageContainer.ActualWidth > 0)
        {
            double reserved = _isDense ? 284 : 350;
            ControlBar.MaxWidth = Math.Min(stdMaxW, Math.Max(420, StageContainer.ActualWidth - reserved - sidePad * 2));
        }
        else
        {
            ControlBar.MaxWidth = stdMaxW;
        }
        ControlBar.Translation = new Vector3(GetFullscreenBarOffsetX(), _controlsVisibleInFs ? 0 : 16, 0);
    }

    private void ApplyPlaylistCardMargin()
    {
        // Keep Playlist full height in both windowed and fullscreen; the fullscreen controller slides left beside it
        PlaylistPaneBorder.Margin = _isDense
            ? new Thickness(0, 8, 8, 8)
            : new Thickness(0, 12, 12, 12);
    }

    private void SetPlaylistOpen(bool open, bool animate = true)
    {
        _isPlaylistOpen = open;
        PlaylistBtn.IsChecked = open;

        ApplyPlaylistCardMargin();
        if (_isFullscreen)
            UpdateFullscreenBarLayout();
        float targetZ = _isDense ? 12f : 16f;
        float offscreenX = (float)(PlaylistPaneBorder.Width + 24);
        UpdateTopRightHudTranslation();

        if (!animate)
        {
            PlaylistPaneBorder.OpacityTransition = null;
            PlaylistPaneBorder.TranslationTransition = null;
            PlaylistPaneBorder.IsHitTestVisible = open;
            PlaylistPaneBorder.Opacity = open ? 1 : 0;
            PlaylistPaneBorder.Translation = new Vector3(open ? 0f : offscreenX, 0f, targetZ);
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_isDisposed) return;
                PlaylistPaneBorder.OpacityTransition = _plOpacityTransition;
                PlaylistPaneBorder.TranslationTransition = _plTranslationTransition;
            });
            return;
        }

        PlaylistPaneBorder.IsHitTestVisible = open;
        PlaylistPaneBorder.Opacity = open ? 1 : 0;
        PlaylistPaneBorder.Translation = new Vector3(open ? 0f : offscreenX, 0f, targetZ);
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
    private void ToggleMinimal_Click(object sender, RoutedEventArgs e) => SetMinimal(!_isMinimal);

    private void SetMinimal(bool minimal)
    {
        _isMinimal = minimal;
        MinimalTickIcon.Opacity = minimal ? 1 : 0;
        if (_isFullscreen) return;
        MenuBarHost.Visibility = minimal ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ToggleDense_Click(object sender, RoutedEventArgs e) => SetDense(!_isDense, showOsd: true);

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
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();
                    if (key.Equals("dense", StringComparison.OrdinalIgnoreCase))
                        dense = val.Equals("true", StringComparison.OrdinalIgnoreCase);
                    else if (key.Equals("remaining", StringComparison.OrdinalIgnoreCase))
                        remaining = val.Equals("true", StringComparison.OrdinalIgnoreCase);
                    else if (key.StartsWith("sub.", StringComparison.OrdinalIgnoreCase))
                        _subSettings.ApplySettingLine(key, val);
                    else if (key.Equals("os.apikey", StringComparison.OrdinalIgnoreCase))
                        _osSettings.ApiKey = val;
                    else if (key.Equals("os.username", StringComparison.OrdinalIgnoreCase))
                        _osSettings.Username = val;
                    else if (key.Equals("os.password", StringComparison.OrdinalIgnoreCase))
                    {
                        _osSettings.Password = val;
                        _osRememberPassword = !string.IsNullOrEmpty(val);
                    }
                    else if (key.Equals("video.hdrmode", StringComparison.OrdinalIgnoreCase)
                             && val is "auto" or "generate")
                        _d3d11HdrMode = val;
                    else if (key.Equals("video.upscalemode", StringComparison.OrdinalIgnoreCase)
                             && val is "linear" or "point" or "processor" or "super")
                        _d3d11UpscaleMode = val;
                    else if (key.Equals("video.alwaysfit", StringComparison.OrdinalIgnoreCase))
                        _alwaysFitDefault = !val.Equals("false", StringComparison.OrdinalIgnoreCase);
                    else if (key.Equals("playback.resume", StringComparison.OrdinalIgnoreCase))
                        _resumeEnabled = !val.Equals("false", StringComparison.OrdinalIgnoreCase);
                    else if (key.Equals("playback.remembertracks", StringComparison.OrdinalIgnoreCase))
                        _rememberTracks = !val.Equals("false", StringComparison.OrdinalIgnoreCase);
                    else if (key.Equals("playback.wheelseek", StringComparison.OrdinalIgnoreCase)
                             && int.TryParse(val, out int ws) && ws is 2 or 5 or 10 or 15)
                        _wheelSeekSec = ws;
                    else if (key.Equals("audio.volumecap", StringComparison.OrdinalIgnoreCase)
                             && int.TryParse(val, out int vc) && vc is 100 or 125 or 200)
                        _volumeCap = vc;
                    else if (key.Equals("updates.autocheck", StringComparison.OrdinalIgnoreCase))
                        _autoCheckUpdates = !val.Equals("false", StringComparison.OrdinalIgnoreCase);
                    else if (key.Equals("updates.lastcheck", StringComparison.OrdinalIgnoreCase)
                             && long.TryParse(val, out long lc) && lc > 0)
                        _lastUpdateCheckUtc = lc;
                }
            }
        }
        catch { }
        _alwaysFitWindow = _alwaysFitDefault;
        _showRemainingTime = remaining;
        string tip = _showRemainingTime
            ? "Remaining time (click for total)"
            : "Total time (click for remaining)";
        ToolTipService.SetToolTip(DurationBtn, tip);
        if (MiniDurationBtn != null) ToolTipService.SetToolTip(MiniDurationBtn, tip);
        ApplyVolumeCap();
        UpdateDurationText(0, 0);
        SetDense(dense, showOsd: false, save: false);
    }

    private void SaveSettings()
    {
        try
        {
            var lines = new List<string>
            {
                $"dense={(_isDense ? "true" : "false")}",
                $"remaining={(_showRemainingTime ? "true" : "false")}"
            };
            lines.AddRange(_subSettings.ToSettingsLines());
            if (!string.IsNullOrWhiteSpace(_osSettings.ApiKey))
                lines.Add($"os.apikey={_osSettings.ApiKey}");
            if (!string.IsNullOrWhiteSpace(_osSettings.Username))
                lines.Add($"os.username={_osSettings.Username}");
            if (_osRememberPassword && !string.IsNullOrEmpty(_osSettings.Password))
                lines.Add($"os.password={_osSettings.Password}");
            lines.Add($"video.hdrmode={_d3d11HdrMode}");
            lines.Add($"video.upscalemode={_d3d11UpscaleMode}");
            lines.Add($"video.alwaysfit={(_alwaysFitDefault ? "true" : "false")}");
            lines.Add($"playback.resume={(_resumeEnabled ? "true" : "false")}");
            lines.Add($"playback.remembertracks={(_rememberTracks ? "true" : "false")}");
            lines.Add($"playback.wheelseek={_wheelSeekSec}");
            lines.Add($"audio.volumecap={_volumeCap}");
            lines.Add($"updates.autocheck={(_autoCheckUpdates ? "true" : "false")}");
            if (_lastUpdateCheckUtc > 0)
                lines.Add($"updates.lastcheck={_lastUpdateCheckUtc}");
            File.WriteAllLines(SettingsFilePath, lines);
        }
        catch { }
    }

    // ==================== VLSUB (OpenSubtitles.com REST API v1) ====================
    private async void VLsub_Click(object sender, RoutedEventArgs e)
    {
        var root = new StackPanel { Spacing = 8, Width = 540 };

        // Row helper matching classic VLSub 0.11.1 layout
        var formGrid = new Grid { RowSpacing = 6, ColumnSpacing = 8 };
        formGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(122) });
        formGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        formGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (int i = 0; i < 4; i++)
            formGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var langLabel = new TextBlock { Text = "Subtitles language:", VerticalAlignment = VerticalAlignment.Center };
        var langCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var (name, _) in OpenSubtitlesClient.Languages) langCombo.Items.Add(name);
        langCombo.SelectedIndex = 0;
        var hashBtn = new Button { Content = "Search by hash", MinWidth = 128 };
        Grid.SetRow(langLabel, 0); Grid.SetColumn(langLabel, 0);
        Grid.SetRow(langCombo, 0); Grid.SetColumn(langCombo, 1);
        Grid.SetRow(hashBtn, 0); Grid.SetColumn(hashBtn, 2);
        formGrid.Children.Add(langLabel); formGrid.Children.Add(langCombo); formGrid.Children.Add(hashBtn);

        string defaultTitle = _currentItem != null
            ? Path.GetFileNameWithoutExtension(_currentItem.Title)
            : "";
        var titleLabel = new TextBlock { Text = "Title:", VerticalAlignment = VerticalAlignment.Center };
        var titleBox = new TextBox { Text = defaultTitle, PlaceholderText = "Movie or show name" };
        var nameBtn = new Button { Content = "Search by name", MinWidth = 128 };
        Grid.SetRow(titleLabel, 1); Grid.SetColumn(titleLabel, 0);
        Grid.SetRow(titleBox, 1); Grid.SetColumn(titleBox, 1);
        Grid.SetRow(nameBtn, 1); Grid.SetColumn(nameBtn, 2);
        formGrid.Children.Add(titleLabel); formGrid.Children.Add(titleBox); formGrid.Children.Add(nameBtn);

        var seasonLabel = new TextBlock { Text = "Season (series):", VerticalAlignment = VerticalAlignment.Center };
        var seasonBox = new TextBox { PlaceholderText = "Optional" };
        Grid.SetRow(seasonLabel, 2); Grid.SetColumn(seasonLabel, 0);
        Grid.SetRow(seasonBox, 2); Grid.SetColumn(seasonBox, 1); Grid.SetColumnSpan(seasonBox, 2);
        formGrid.Children.Add(seasonLabel); formGrid.Children.Add(seasonBox);

        var epLabel = new TextBlock { Text = "Episode (series):", VerticalAlignment = VerticalAlignment.Center };
        var epBox = new TextBox { PlaceholderText = "Optional" };
        Grid.SetRow(epLabel, 3); Grid.SetColumn(epLabel, 0);
        Grid.SetRow(epBox, 3); Grid.SetColumn(epBox, 1); Grid.SetColumnSpan(epBox, 2);
        formGrid.Children.Add(epLabel); formGrid.Children.Add(epBox);

        root.Children.Add(formGrid);

        // Results box
        var results = new ObservableCollection<SubtitleSearchResult>();
        var list = new ListView
        {
            ItemsSource = results,
            Height = 200,
            SelectionMode = ListViewSelectionMode.Single
        };
        var listFrame = new Border
        {
            BorderBrush = GetThemeBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Child = list
        };
        root.Children.Add(listFrame);

        var statusText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(_osSettings.ApiKey)
                ? "Click 'Show config' to enter your free OpenSubtitles.com API key."
                : "Ready.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = GetThemeBrush("TextFillColorSecondaryBrush")
        };
        root.Children.Add(statusText);

        // Collapsible Help panel
        var helpPanel = new Border
        {
            Visibility = Visibility.Collapsed,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            Background = GetThemeBrush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = GetThemeBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = "Classic OpenSubtitles.org XML-RPC was shut down, so VLsub now uses the OpenSubtitles.com REST API v1.\n" +
                       "1. Create a free account at opensubtitles.com → API Consumers → generate an API Key.\n" +
                       "2. Paste your API Key (+ account login for downloads) inside 'Show config'.\n" +
                       "3. 'Search by hash' matches the exact local file release; 'Search by name' searches by title/season/episode.",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12
            }
        };
        root.Children.Add(helpPanel);

        // Collapsible Config panel
        var apiKeyBox = new TextBox { Header = "OpenSubtitles.com API Key", Text = _osSettings.ApiKey, PlaceholderText = "Required" };
        var userBox = new TextBox { Header = "Username (optional for search, required for download)", Text = _osSettings.Username };
        var passBox = new PasswordBox { Header = "Password", Password = _osSettings.Password };
        var rememberBox = new CheckBox { Content = "Remember password in local settings.txt (plaintext, gitignored)", IsChecked = _osRememberPassword };
        var saveCfgBtn = new Button { Content = "Save config", Style = Application.Current.Resources["AccentButtonStyle"] as Style };
        saveCfgBtn.Click += (_, _) =>
        {
            _osSettings.ApiKey = apiKeyBox.Text.Trim();
            _osSettings.Username = userBox.Text.Trim();
            _osSettings.Password = passBox.Password;
            _osRememberPassword = rememberBox.IsChecked == true;
            _osClient.ClearSession();
            SaveSettings();
            statusText.Text = string.IsNullOrWhiteSpace(_osSettings.ApiKey)
                ? "Config saved (API key is empty)."
                : "Config saved.";
        };
        var cfgPanel = new Border
        {
            Visibility = Visibility.Collapsed,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            Background = GetThemeBrush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = GetThemeBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            Child = new StackPanel
            {
                Spacing = 6,
                Children = { apiKeyBox, userBox, passBox, rememberBox, saveCfgBtn }
            }
        };
        root.Children.Add(cfgPanel);

        // Bottom classic VLSub button strip: Show help | Show config | Download selection
        var bottomRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
        var helpBtn = new Button { Content = "Show help" };
        var cfgBtn = new Button { Content = "Show config" };
        var dlBtn = new Button { Content = "Download selection", IsEnabled = false };
        bottomRow.Children.Add(helpBtn);
        bottomRow.Children.Add(cfgBtn);
        bottomRow.Children.Add(dlBtn);
        root.Children.Add(bottomRow);

        helpBtn.Click += (_, _) =>
        {
            bool show = helpPanel.Visibility == Visibility.Collapsed;
            helpPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            helpBtn.Content = show ? "Hide help" : "Show help";
        };
        cfgBtn.Click += (_, _) =>
        {
            bool show = cfgPanel.Visibility == Visibility.Collapsed;
            cfgPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            cfgBtn.Content = show ? "Hide config" : "Show config";
        };
        list.SelectionChanged += (_, _) => dlBtn.IsEnabled = list.SelectedItem is SubtitleSearchResult;

        string SelectedLangCode()
        {
            int idx = langCombo.SelectedIndex;
            return idx >= 0 && idx < OpenSubtitlesClient.Languages.Length
                ? OpenSubtitlesClient.Languages[idx].Code
                : "en";
        }

        void ApplyInlineConfig()
        {
            _osSettings.ApiKey = apiKeyBox.Text.Trim();
            _osSettings.Username = userBox.Text.Trim();
            _osSettings.Password = passBox.Password;
        }

        hashBtn.Click += async (_, _) =>
        {
            ApplyInlineConfig();
            if (_currentItem == null || _currentItem.IsNetworkUri || !File.Exists(_currentItem.Source))
            {
                statusText.Text = "Hash search requires a local video file to be open.";
                return;
            }
            hashBtn.IsEnabled = false; nameBtn.IsEnabled = false; dlBtn.IsEnabled = false;
            try
            {
                statusText.Text = "Computing movie hash...";
                string hash = await Task.Run(() => OpenSubtitlesClient.ComputeMovieHash(_currentItem.Source));
                statusText.Text = $"Searching hash {hash}...";
                var found = await _osClient.SearchAsync(_osSettings, null, hash, seasonBox.Text, epBox.Text, SelectedLangCode());
                results.Clear();
                foreach (var r in found) results.Add(r);
                statusText.Text = found.Count > 0
                    ? $"Found {found.Count} subtitle(s) for hash {hash}."
                    : $"No subtitles found for hash {hash}. Try 'Search by name'.";
            }
            catch (Exception ex) { statusText.Text = ex.Message; }
            finally { hashBtn.IsEnabled = true; nameBtn.IsEnabled = true; dlBtn.IsEnabled = list.SelectedItem is SubtitleSearchResult; }
        };

        nameBtn.Click += async (_, _) =>
        {
            ApplyInlineConfig();
            if (string.IsNullOrWhiteSpace(titleBox.Text))
            {
                statusText.Text = "Enter a title to search.";
                return;
            }
            hashBtn.IsEnabled = false; nameBtn.IsEnabled = false; dlBtn.IsEnabled = false;
            try
            {
                statusText.Text = $"Searching \"{titleBox.Text.Trim()}\"...";
                var found = await _osClient.SearchAsync(_osSettings, titleBox.Text, null, seasonBox.Text, epBox.Text, SelectedLangCode());
                results.Clear();
                foreach (var r in found) results.Add(r);
                statusText.Text = found.Count > 0
                    ? $"Found {found.Count} subtitle(s)."
                    : "No subtitles found.";
            }
            catch (Exception ex) { statusText.Text = ex.Message; }
            finally { hashBtn.IsEnabled = true; nameBtn.IsEnabled = true; dlBtn.IsEnabled = list.SelectedItem is SubtitleSearchResult; }
        };

        dlBtn.Click += async (_, _) =>
        {
            ApplyInlineConfig();
            if (list.SelectedItem is not SubtitleSearchResult sel) return;
            hashBtn.IsEnabled = false; nameBtn.IsEnabled = false; dlBtn.IsEnabled = false;
            try
            {
                statusText.Text = $"Downloading {sel.Release}...";
                string videoPath = (_currentItem != null && !_currentItem.IsNetworkUri) ? _currentItem.Source : "";
                string saved = await _osClient.DownloadAsync(_osSettings, sel.FileId, videoPath);
                if (_mediaPlayer != null)
                {
                    string uri = new Uri(saved).AbsoluteUri;
                    _mediaPlayer.AddSlave(MediaSlaveType.Subtitle, uri, true);
                    if (!_loadedExternalSubUris.Contains(uri)) _loadedExternalSubUris.Add(uri);
                    RefreshAllDynamicMenus();
                }
                statusText.Text = $"Loaded subtitle: {Path.GetFileName(saved)}";
                ShowOsd($"Subtitle loaded: {Path.GetFileName(saved)}");
            }
            catch (Exception ex) { statusText.Text = ex.Message; }
            finally { hashBtn.IsEnabled = true; nameBtn.IsEnabled = true; dlBtn.IsEnabled = list.SelectedItem is SubtitleSearchResult; }
        };

        var scroll = new ScrollViewer { Content = root, MaxHeight = 620, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        await ShowDialogAsync("VLsub — OpenSubtitles.com", scroll, null, "Close");
    }

    // ==================== SUBTITLES / OSD PREFERENCES (Full Classic VLC) ====================
    private async void SubtitleSettings_Click(object sender, RoutedEventArgs e)
    {
        var draft = _subSettings.Clone();
        var root = new StackPanel { Spacing = 12, Width = 460 };

        // Live style preview
        var previewBg = new Border
        {
            Padding = new Thickness(12, 6, 12, 6),
            CornerRadius = new CornerRadius(4),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var previewText = new TextBlock
        {
            Text = "Subtitle Preview — AaBbCc 123",
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center
        };
        previewBg.Child = previewText;
        var previewStage = new Border
        {
            Background = new SolidColorBrush(ColorHelper.FromArgb(255, 22, 22, 22)),
            CornerRadius = new CornerRadius(6),
            Height = 64,
            Child = previewBg
        };
        previewBg.VerticalAlignment = VerticalAlignment.Center;
        root.Children.Add(previewStage);

        void RefreshPreview()
        {
            previewText.FontFamily = new FontFamily(string.IsNullOrWhiteSpace(draft.FontFamily) ? "Arial" : draft.FontFamily);
            previewText.FontWeight = draft.Bold ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal;
            double relPx = draft.RelFontSize switch { 20 => 13, 18 => 15, 16 => 18, 12 => 21, 6 => 25, _ => 17 };
            previewText.FontSize = Math.Clamp(relPx * draft.TextScale / 100.0, 10, 34);
            previewText.Foreground = new SolidColorBrush(SubtitleSettings.ToColor(draft.FontColor, (byte)Math.Clamp(draft.FontOpacity, 0, 255)));
            previewText.Opacity = draft.Enabled ? 1.0 : 0.3;
            previewBg.Background = draft.BackgroundEnabled
                ? new SolidColorBrush(SubtitleSettings.ToColor(draft.BackgroundColor, (byte)Math.Clamp(draft.BackgroundOpacity, 0, 255)))
                : new SolidColorBrush(Colors.Transparent);
        }

        // Helper for swatch + ColorPicker flyout button
        Button MakeColorSwatch(string label, Func<uint> getter, Action<uint> setter)
        {
            var rect = new Border
            {
                Width = 22, Height = 16, CornerRadius = new CornerRadius(3),
                BorderBrush = new SolidColorBrush(ColorHelper.FromArgb(120, 160, 160, 160)),
                BorderThickness = new Thickness(1),
                Background = new SolidColorBrush(SubtitleSettings.ToColor(getter()))
            };
            var inner = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            inner.Children.Add(rect);
            inner.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            var btn = new Button { Content = inner, Padding = new Thickness(8, 4, 10, 4) };
            var picker = new ColorPicker
            {
                IsAlphaEnabled = false,
                IsMoreButtonVisible = true,
                Color = SubtitleSettings.ToColor(getter())
            };
            picker.ColorChanged += (_, args) =>
            {
                setter(SubtitleSettings.FromColor(args.NewColor));
                rect.Background = new SolidColorBrush(args.NewColor);
                RefreshPreview();
            };
            btn.Flyout = new Flyout { Content = picker };
            return btn;
        }

        // --- Section: General & Language ---
        root.Children.Add(new TextBlock { Text = "On Screen Display & Language", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        var enableSwitch = new ToggleSwitch { Header = "Enable subtitles", IsOn = draft.Enabled };
        var autoSwitch = new ToggleSwitch { Header = "Auto-detect subtitle files", IsOn = draft.AutoDetectFiles };
        var togglesRow = new Grid { ColumnSpacing = 12 };
        togglesRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        togglesRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(enableSwitch, 0); Grid.SetColumn(autoSwitch, 1);
        togglesRow.Children.Add(enableSwitch); togglesRow.Children.Add(autoSwitch);
        root.Children.Add(togglesRow);

        var langBox = new TextBox { Header = "Preferred subtitle language", PlaceholderText = "e.g. en,eng,te,hi", Text = draft.PreferredLanguage };
        var encOptions = new[]
        {
            ("Default (Auto)", ""), ("UTF-8", "UTF-8"), ("System default", "system"),
            ("Western European (Windows-1252)", "Windows-1252"), ("Western European (ISO-8859-1)", "ISO-8859-1"),
            ("Eastern European (ISO-8859-2)", "ISO-8859-2"), ("Central European (Windows-1250)", "Windows-1250"),
            ("Cyrillic (Windows-1251)", "Windows-1251"), ("Arabic (Windows-1256)", "Windows-1256"),
            ("Japanese (Shift_JIS)", "Shift_JIS"), ("Korean (EUC-KR)", "EUC-KR"),
            ("Chinese Simplified (GB18030)", "GB18030"), ("Chinese Traditional (BIG5)", "BIG5")
        };
        var encCombo = new ComboBox { Header = "Default encoding", HorizontalAlignment = HorizontalAlignment.Stretch };
        int encIdx = 0;
        for (int i = 0; i < encOptions.Length; i++)
        {
            encCombo.Items.Add(encOptions[i].Item1);
            if (string.Equals(encOptions[i].Item2, draft.Encoding, StringComparison.OrdinalIgnoreCase)) encIdx = i;
        }
        encCombo.SelectedIndex = encIdx;
        var langGrid = new Grid { ColumnSpacing = 12 };
        langGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        langGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
        Grid.SetColumn(langBox, 0); Grid.SetColumn(encCombo, 1);
        langGrid.Children.Add(langBox); langGrid.Children.Add(encCombo);
        root.Children.Add(langGrid);

        // --- Section: Font & Size ---
        root.Children.Add(new TextBlock { Text = "Font & Size", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0) });
        var fontCombo = new ComboBox { Header = "Font family", HorizontalAlignment = HorizontalAlignment.Stretch };
        var fonts = SubtitleSettings.GetInstalledFontFamilies();
        foreach (string f in fonts) fontCombo.Items.Add(f);
        int fontSel = fonts.FindIndex(f => f.Equals(draft.FontFamily, StringComparison.OrdinalIgnoreCase));
        fontCombo.SelectedIndex = fontSel >= 0 ? fontSel : 0;

        var sizeOptions = new[] { ("Auto", 0), ("Smaller", 20), ("Small", 18), ("Normal", 16), ("Large", 12), ("Larger", 6) };
        var sizeCombo = new ComboBox { Header = "Font size", HorizontalAlignment = HorizontalAlignment.Stretch };
        int sizeIdx = 0;
        for (int i = 0; i < sizeOptions.Length; i++)
        {
            sizeCombo.Items.Add(sizeOptions[i].Item1);
            if (sizeOptions[i].Item2 == draft.RelFontSize) sizeIdx = i;
        }
        sizeCombo.SelectedIndex = sizeIdx;

        var fontGrid = new Grid { ColumnSpacing = 12 };
        fontGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
        fontGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(fontCombo, 0); Grid.SetColumn(sizeCombo, 1);
        fontGrid.Children.Add(fontCombo); fontGrid.Children.Add(sizeCombo);
        root.Children.Add(fontGrid);

        var scaleSlider = new Slider { Header = $"Text scale: {draft.TextScale}%", Minimum = 50, Maximum = 300, StepFrequency = 5, Value = draft.TextScale };
        var boldCheck = new CheckBox { Content = "Bold", IsChecked = draft.Bold, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 4) };
        var scaleGrid = new Grid { ColumnSpacing = 12 };
        scaleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        scaleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(scaleSlider, 0); Grid.SetColumn(boldCheck, 1);
        scaleGrid.Children.Add(scaleSlider); scaleGrid.Children.Add(boldCheck);
        root.Children.Add(scaleGrid);

        // --- Section: Effects (Color, Outline, Shadow, Background) ---
        root.Children.Add(new TextBlock { Text = "Subtitle Effects", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0) });

        var fontColorBtn = MakeColorSwatch("Font color", () => draft.FontColor, c => draft.FontColor = c);
        var fontOpSlider = new Slider { Header = $"Font opacity: {draft.FontOpacity}", Minimum = 0, Maximum = 255, Value = draft.FontOpacity };
        var fColorRow = new Grid { ColumnSpacing = 12 };
        fColorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        fColorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        fontColorBtn.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetColumn(fontColorBtn, 0); Grid.SetColumn(fontOpSlider, 1);
        fColorRow.Children.Add(fontColorBtn); fColorRow.Children.Add(fontOpSlider);
        root.Children.Add(fColorRow);

        var outlineOptions = new[] { ("None", 0), ("Thin", 2), ("Normal", 4), ("Thick", 6) };
        var outlineCombo = new ComboBox { Header = "Outline thickness", Width = 140 };
        int outIdx = 2;
        for (int i = 0; i < outlineOptions.Length; i++)
        {
            outlineCombo.Items.Add(outlineOptions[i].Item1);
            if (outlineOptions[i].Item2 == draft.OutlineThickness) outIdx = i;
        }
        outlineCombo.SelectedIndex = outIdx;
        var outColorBtn = MakeColorSwatch("Outline color", () => draft.OutlineColor, c => draft.OutlineColor = c);
        outColorBtn.VerticalAlignment = VerticalAlignment.Bottom;
        var outOpSlider = new Slider { Header = $"Outline opacity: {draft.OutlineOpacity}", Minimum = 0, Maximum = 255, Value = draft.OutlineOpacity };
        var outlineRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        outlineRow.Children.Add(outlineCombo);
        outlineRow.Children.Add(outColorBtn);
        root.Children.Add(outlineRow);
        root.Children.Add(outOpSlider);

        var shadowCheck = new CheckBox { Content = "Add a shadow", IsChecked = draft.ShadowEnabled, VerticalAlignment = VerticalAlignment.Bottom };
        var shadowColorBtn = MakeColorSwatch("Shadow color", () => draft.ShadowColor, c => draft.ShadowColor = c);
        var shadowOpSlider = new Slider { Header = $"Shadow opacity: {draft.ShadowOpacity}", Minimum = 0, Maximum = 255, Value = draft.ShadowOpacity };
        var shadowRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        shadowRow.Children.Add(shadowCheck);
        shadowRow.Children.Add(shadowColorBtn);
        root.Children.Add(shadowRow);
        root.Children.Add(shadowOpSlider);

        var bgCheck = new CheckBox { Content = "Add a background", IsChecked = draft.BackgroundEnabled, VerticalAlignment = VerticalAlignment.Bottom };
        var bgColorBtn = MakeColorSwatch("Background color", () => draft.BackgroundColor, c => draft.BackgroundColor = c);
        var bgOpSlider = new Slider { Header = $"Background opacity: {draft.BackgroundOpacity}", Minimum = 0, Maximum = 255, Value = draft.BackgroundOpacity };
        var bgRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        bgRow.Children.Add(bgCheck);
        bgRow.Children.Add(bgColorBtn);
        root.Children.Add(bgRow);
        root.Children.Add(bgOpSlider);

        // --- Section: Position ---
        var marginBox = new NumberBox
        {
            Header = "Force subtitle position (px, positive = higher)",
            Minimum = -200, Maximum = 400, Value = draft.MarginPx,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            Width = 220, HorizontalAlignment = HorizontalAlignment.Left
        };
        root.Children.Add(marginBox);

        // --- Tab 2: Video & HDR ---
        var videoRoot = new StackPanel { Spacing = 12, Padding = new Thickness(4, 10, 12, 8) };
        videoRoot.Children.Add(new TextBlock { Text = "Direct3D11 — HDR & Upscaling", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });

        var (nvTrueHdrOk, nvReason) = DisplayHdrInfo.DetectNvidiaTrueHdrSupport();
        var hdrOptions = new[]
        {
            ("Auto (match display / Hable HDR→SDR tone map)", "auto", true),
            (nvTrueHdrOk
                ? "NVIDIA RTX HDR"
                : $"NVIDIA RTX HDR ({nvReason})", "generate", nvTrueHdrOk)
        };
        var hdrCombo = new ComboBox { Header = "HDR output mode", HorizontalAlignment = HorizontalAlignment.Stretch };
        int hdrIdx = 0;
        for (int i = 0; i < hdrOptions.Length; i++)
        {
            hdrCombo.Items.Add(new ComboBoxItem { Content = hdrOptions[i].Item1, IsEnabled = hdrOptions[i].Item3 });
            if (hdrOptions[i].Item3 && string.Equals(hdrOptions[i].Item2, _d3d11HdrMode, StringComparison.OrdinalIgnoreCase))
                hdrIdx = i;
        }
        hdrCombo.SelectedIndex = hdrIdx;
        videoRoot.Children.Add(hdrCombo);

        var sr = DisplayHdrInfo.DetectSuperResolutionSupport();
        var upscaleOptions = new[]
        {
            ("Linear Sampler (default)", "linear", true),
            ("Point Sampler", "point", true),
            ("Video Processor", "processor", true),
            ($"Super Resolution — NVIDIA RTX VSR ({sr.Nvidia.Detail})", "super", sr.Nvidia.Supported),
            ($"Super Resolution — Intel VSR ({sr.Intel.Detail})", "super", sr.Intel.Supported),
            ($"Super Resolution — AMD AMF HQ Scaler ({sr.Amd.Detail})", "super", sr.Amd.Supported)
        };
        var upscaleCombo = new ComboBox { Header = "Video upscaling mode", HorizontalAlignment = HorizontalAlignment.Stretch };
        int upIdx = 0;
        bool matchedSuper = false;
        for (int i = 0; i < upscaleOptions.Length; i++)
        {
            upscaleCombo.Items.Add(new ComboBoxItem { Content = upscaleOptions[i].Item1, IsEnabled = upscaleOptions[i].Item3 });
            if (upscaleOptions[i].Item3 && string.Equals(upscaleOptions[i].Item2, _d3d11UpscaleMode, StringComparison.OrdinalIgnoreCase))
            {
                if (upscaleOptions[i].Item2 != "super" || !matchedSuper)
                {
                    upIdx = i;
                    if (upscaleOptions[i].Item2 == "super") matchedSuper = true;
                }
            }
        }
        upscaleCombo.SelectedIndex = upIdx;
        videoRoot.Children.Add(upscaleCombo);

        var alwaysFitSwitch = new ToggleSwitch { Header = "Always fit video to window by default", IsOn = _alwaysFitDefault };
        videoRoot.Children.Add(alwaysFitSwitch);

        videoRoot.Children.Add(new TextBlock
        {
            Text = "HDR & upscaler changes reload playback at the current time. HDR passthrough and NVIDIA RTX HDR depend on SwapChainPanel format and GPU driver support. Dolby Vision Profile 5 requires LibVLC 4.0.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11.5,
            Opacity = 0.72
        });

        // --- Tab 3: Audio ---
        var audioRoot = new StackPanel { Spacing = 12, Padding = new Thickness(4, 10, 12, 8) };
        audioRoot.Children.Add(new TextBlock { Text = "Audio Output", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });

        int[] volCapValues = { 100, 125, 200 };
        var volCapCombo = new ComboBox { Header = "Maximum volume cap", HorizontalAlignment = HorizontalAlignment.Stretch };
        int volCapIdx = 2;
        for (int i = 0; i < volCapValues.Length; i++)
        {
            string label = volCapValues[i] == 200 ? "200% (classic VLC boost)" : $"{volCapValues[i]}%";
            volCapCombo.Items.Add(label);
            if (volCapValues[i] == _volumeCap) volCapIdx = i;
        }
        volCapCombo.SelectedIndex = volCapIdx;
        audioRoot.Children.Add(volCapCombo);

        string activeDevLabel = string.IsNullOrWhiteSpace(_selectedAudioDeviceId) ? "System Default" : _selectedAudioDeviceId;
        audioRoot.Children.Add(new TextBlock
        {
            Text = $"Current output device: {activeDevLabel}\nSwitch devices or stereo downmix mode anytime from the Audio menu or right-click menu.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.78
        });
        audioRoot.Children.Add(new TextBlock
        {
            Text = "Planned for a future update: full Effects and Filters (Ctrl+E) and HDMI/SPDIF bitstream passthrough.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11.5,
            Opacity = 0.65
        });

        // --- Tab 4: Playback & Resume ---
        var playRoot = new StackPanel { Spacing = 12, Padding = new Thickness(4, 10, 12, 8) };
        playRoot.Children.Add(new TextBlock { Text = "Playback & Interface", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });

        var resumeSwitch = new ToggleSwitch { Header = "Remember playback position (Resume banner)", IsOn = _resumeEnabled };
        var rememberTracksSwitch = new ToggleSwitch { Header = "Remember audio & subtitle tracks per video", IsOn = _rememberTracks };
        var autoUpdateSwitch = new ToggleSwitch { Header = "Automatically check for updates (once a day)", IsOn = _autoCheckUpdates };
        var denseSwitch = new ToggleSwitch { Header = "Dense Interface (compact bars & playlist)", IsOn = _isDense };
        playRoot.Children.Add(resumeSwitch);
        playRoot.Children.Add(rememberTracksSwitch);
        playRoot.Children.Add(autoUpdateSwitch);

        int[] wheelValues = { 2, 5, 10, 15 };
        var wheelCombo = new ComboBox { Header = "Mouse wheel seek step (on seek bar)", HorizontalAlignment = HorizontalAlignment.Stretch };
        int wheelIdx = 1;
        for (int i = 0; i < wheelValues.Length; i++)
        {
            wheelCombo.Items.Add($"{wheelValues[i]} seconds");
            if (wheelValues[i] == _wheelSeekSec) wheelIdx = i;
        }
        wheelCombo.SelectedIndex = wheelIdx;
        playRoot.Children.Add(wheelCombo);
        playRoot.Children.Add(denseSwitch);

        var clearHistoryBtn = new Button { Content = "Clear saved resume & track history" };
        var historyStatus = new TextBlock { FontSize = 11.5, Opacity = 0.75 };
        clearHistoryBtn.Click += (_, _) =>
        {
            _resumePositions.Clear();
            _rememberedTracks.Clear();
            _tracksRestoredForSource = null;
            try { if (File.Exists(ResumeFilePath)) File.Delete(ResumeFilePath); } catch { }
            try { if (File.Exists(TracksFilePath)) File.Delete(TracksFilePath); } catch { }
            HideResumeBanner();
            historyStatus.Text = "Saved resume positions and track choices cleared.";
        };
        playRoot.Children.Add(clearHistoryBtn);
        playRoot.Children.Add(historyStatus);

        // Wire live preview updates
        enableSwitch.Toggled += (_, _) => { draft.Enabled = enableSwitch.IsOn; RefreshPreview(); };
        fontCombo.SelectionChanged += (_, _) => { if (fontCombo.SelectedItem is string f) { draft.FontFamily = f; RefreshPreview(); } };
        sizeCombo.SelectionChanged += (_, _) => { if (sizeCombo.SelectedIndex >= 0) { draft.RelFontSize = sizeOptions[sizeCombo.SelectedIndex].Item2; RefreshPreview(); } };
        scaleSlider.ValueChanged += (_, a) => { draft.TextScale = (int)Math.Round(a.NewValue); scaleSlider.Header = $"Text scale: {draft.TextScale}%"; RefreshPreview(); };
        boldCheck.Checked += (_, _) => { draft.Bold = true; RefreshPreview(); };
        boldCheck.Unchecked += (_, _) => { draft.Bold = false; RefreshPreview(); };
        fontOpSlider.ValueChanged += (_, a) => { draft.FontOpacity = (int)Math.Round(a.NewValue); fontOpSlider.Header = $"Font opacity: {draft.FontOpacity}"; RefreshPreview(); };
        outlineCombo.SelectionChanged += (_, _) => { if (outlineCombo.SelectedIndex >= 0) draft.OutlineThickness = outlineOptions[outlineCombo.SelectedIndex].Item2; };
        outOpSlider.ValueChanged += (_, a) => { draft.OutlineOpacity = (int)Math.Round(a.NewValue); outOpSlider.Header = $"Outline opacity: {draft.OutlineOpacity}"; };
        shadowCheck.Checked += (_, _) => draft.ShadowEnabled = true;
        shadowCheck.Unchecked += (_, _) => draft.ShadowEnabled = false;
        shadowOpSlider.ValueChanged += (_, a) => { draft.ShadowOpacity = (int)Math.Round(a.NewValue); shadowOpSlider.Header = $"Shadow opacity: {draft.ShadowOpacity}"; };
        bgCheck.Checked += (_, _) => { draft.BackgroundEnabled = true; RefreshPreview(); };
        bgCheck.Unchecked += (_, _) => { draft.BackgroundEnabled = false; RefreshPreview(); };
        bgOpSlider.ValueChanged += (_, a) => { draft.BackgroundOpacity = (int)Math.Round(a.NewValue); bgOpSlider.Header = $"Background opacity: {draft.BackgroundOpacity}"; RefreshPreview(); };
        RefreshPreview();

        var subPage = new ScrollViewer { Content = root, Padding = new Thickness(16, 4, 16, 12) };
        var videoPage = new ScrollViewer { Content = videoRoot, Padding = new Thickness(16, 4, 16, 12), Visibility = Visibility.Collapsed };
        var audioPage = new ScrollViewer { Content = audioRoot, Padding = new Thickness(16, 4, 16, 12), Visibility = Visibility.Collapsed };
        var playPage = new ScrollViewer { Content = playRoot, Padding = new Thickness(16, 4, 16, 12), Visibility = Visibility.Collapsed };

        var pageTitle = new TextBlock
        {
            Text = "Subtitles / OSD",
            FontSize = 18,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Margin = new Thickness(16, 2, 16, 10)
        };
        var contentHost = new Grid();
        contentHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        contentHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(pageTitle, 0);
        Grid.SetRow(subPage, 1);
        Grid.SetRow(videoPage, 1);
        Grid.SetRow(audioPage, 1);
        Grid.SetRow(playPage, 1);
        contentHost.Children.Add(pageTitle);
        contentHost.Children.Add(subPage);
        contentHost.Children.Add(videoPage);
        contentHost.Children.Add(audioPage);
        contentHost.Children.Add(playPage);

        var navSub = new NavigationViewItem { Content = "Subtitles / OSD", Tag = "sub", Icon = new FontIcon { Glyph = "\uED1E" } };
        var navVideo = new NavigationViewItem { Content = "Video & HDR", Tag = "video", Icon = new FontIcon { Glyph = "\uE714" } };
        var navAudio = new NavigationViewItem { Content = "Audio", Tag = "audio", Icon = new FontIcon { Glyph = "\uE767" } };
        var navPlay = new NavigationViewItem { Content = "Playback & Resume", Tag = "play", Icon = new FontIcon { Glyph = "\uE768" } };

        var nav = new NavigationView
        {
            PaneDisplayMode = NavigationViewPaneDisplayMode.Left,
            OpenPaneLength = 192,
            IsPaneToggleButtonVisible = false,
            IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed,
            IsSettingsVisible = false,
            Width = 680,
            Height = 450,
            Content = contentHost
        };
        nav.MenuItems.Add(navSub);
        nav.MenuItems.Add(navVideo);
        nav.MenuItems.Add(navAudio);
        nav.MenuItems.Add(navPlay);
        nav.SelectedItem = navSub;

        nav.SelectionChanged += (_, args) =>
        {
            if (args.SelectedItem is not NavigationViewItem item) return;
            string tag = item.Tag as string ?? "sub";
            pageTitle.Text = item.Content?.ToString() ?? "";
            subPage.Visibility = tag == "sub" ? Visibility.Visible : Visibility.Collapsed;
            videoPage.Visibility = tag == "video" ? Visibility.Visible : Visibility.Collapsed;
            audioPage.Visibility = tag == "audio" ? Visibility.Visible : Visibility.Collapsed;
            playPage.Visibility = tag == "play" ? Visibility.Visible : Visibility.Collapsed;
        };

        _isDialogOpen = true;
        SetCursorHidden(false);
        _fsHideTimer.Stop();
        ContentDialogResult res;
        try
        {
            var dlg = new ContentDialog
            {
                Title = "Preferences",
                Content = nav,
                PrimaryButtonText = "Apply",
                SecondaryButtonText = "Reset Defaults",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootGrid.XamlRoot
            };
            dlg.Resources["ContentDialogMaxWidth"] = 780.0;
            dlg.Resources["ContentDialogMinWidth"] = 720.0;
            res = await dlg.ShowAsync();
        }
        finally { _isDialogOpen = false; }

        if (res == ContentDialogResult.Secondary)
        {
            var defaults = new SubtitleSettings();
            bool subChanged = !AreSubtitleSettingsEqual(defaults, _subSettings);
            bool videoChanged = _d3d11HdrMode != "auto" || _d3d11UpscaleMode != "linear";
            CopySubtitleSettings(defaults, _subSettings);
            _d3d11HdrMode = "auto";
            _d3d11UpscaleMode = "linear";
            _alwaysFitDefault = true;
            _alwaysFitWindow = true;
            if (_mediaPlayer != null) _mediaPlayer.Scale = 0f;
            AlwaysFitTickIcon.Opacity = 1;
            _volumeCap = 200;
            _resumeEnabled = true;
            _rememberTracks = true;
            _autoCheckUpdates = true;
            _wheelSeekSec = 5;
            ApplyVolumeCap();
            SetDense(false, showOsd: false, save: false);
            SaveSettings();
            if (subChanged || videoChanged)
                ReloadLibVlcWithSubtitleSettings("Preferences reset to defaults");
            else
                ShowOsd("Preferences reset to defaults");
        }
        else if (res == ContentDialogResult.Primary)
        {
            draft.AutoDetectFiles = autoSwitch.IsOn;
            draft.PreferredLanguage = langBox.Text?.Trim() ?? "";
            draft.Encoding = encCombo.SelectedIndex >= 0 ? encOptions[encCombo.SelectedIndex].Item2 : "";
            draft.MarginPx = double.IsNaN(marginBox.Value) ? 0 : (int)Math.Round(marginBox.Value);
            string newHdr = hdrCombo.SelectedIndex >= 0 && hdrOptions[hdrCombo.SelectedIndex].Item3
                ? hdrOptions[hdrCombo.SelectedIndex].Item2
                : "auto";
            string newUp = upscaleCombo.SelectedIndex >= 0 && upscaleOptions[upscaleCombo.SelectedIndex].Item3
                ? upscaleOptions[upscaleCombo.SelectedIndex].Item2
                : "linear";
            bool subChanged = !AreSubtitleSettingsEqual(draft, _subSettings);
            bool videoChanged = newHdr != _d3d11HdrMode || newUp != _d3d11UpscaleMode;
            _d3d11HdrMode = newHdr;
            _d3d11UpscaleMode = newUp;
            _alwaysFitDefault = alwaysFitSwitch.IsOn;
            if (_alwaysFitWindow != _alwaysFitDefault)
            {
                _alwaysFitWindow = _alwaysFitDefault;
                AlwaysFitTickIcon.Opacity = _alwaysFitWindow ? 1 : 0;
                if (_mediaPlayer != null) _mediaPlayer.Scale = _alwaysFitWindow ? 0f : ZoomOptions[_zoomIdx].Scale;
            }
            _volumeCap = volCapCombo.SelectedIndex >= 0 ? volCapValues[volCapCombo.SelectedIndex] : 200;
            ApplyVolumeCap();
            _resumeEnabled = resumeSwitch.IsOn;
            if (!_resumeEnabled) HideResumeBanner();
            _rememberTracks = rememberTracksSwitch.IsOn;
            _autoCheckUpdates = autoUpdateSwitch.IsOn;
            _wheelSeekSec = wheelCombo.SelectedIndex >= 0 ? wheelValues[wheelCombo.SelectedIndex] : 5;
            if (denseSwitch.IsOn != _isDense) SetDense(denseSwitch.IsOn, showOsd: false, save: false);
            CopySubtitleSettings(draft, _subSettings);
            SaveSettings();
            if (subChanged || videoChanged)
                ReloadLibVlcWithSubtitleSettings(videoChanged ? $"Video: HDR={newHdr}, Upscale={newUp}" : null);
            else
                ShowOsd("Preferences saved");
        }
    }

    private static bool AreSubtitleSettingsEqual(SubtitleSettings a, SubtitleSettings b) =>
        a.Enabled == b.Enabled &&
        a.AutoDetectFiles == b.AutoDetectFiles &&
        a.PreferredLanguage == b.PreferredLanguage &&
        a.Encoding == b.Encoding &&
        a.FontFamily == b.FontFamily &&
        a.RelFontSize == b.RelFontSize &&
        a.TextScale == b.TextScale &&
        a.Bold == b.Bold &&
        a.FontColor == b.FontColor &&
        a.FontOpacity == b.FontOpacity &&
        a.OutlineThickness == b.OutlineThickness &&
        a.OutlineColor == b.OutlineColor &&
        a.OutlineOpacity == b.OutlineOpacity &&
        a.ShadowEnabled == b.ShadowEnabled &&
        a.ShadowColor == b.ShadowColor &&
        a.ShadowOpacity == b.ShadowOpacity &&
        a.BackgroundEnabled == b.BackgroundEnabled &&
        a.BackgroundColor == b.BackgroundColor &&
        a.BackgroundOpacity == b.BackgroundOpacity &&
        a.MarginPx == b.MarginPx;

    private static void CopySubtitleSettings(SubtitleSettings src, SubtitleSettings dst)
    {
        dst.Enabled = src.Enabled;
        dst.AutoDetectFiles = src.AutoDetectFiles;
        dst.PreferredLanguage = src.PreferredLanguage;
        dst.Encoding = src.Encoding;
        dst.FontFamily = src.FontFamily;
        dst.RelFontSize = src.RelFontSize;
        dst.TextScale = src.TextScale;
        dst.Bold = src.Bold;
        dst.FontColor = src.FontColor;
        dst.FontOpacity = src.FontOpacity;
        dst.OutlineThickness = src.OutlineThickness;
        dst.OutlineColor = src.OutlineColor;
        dst.OutlineOpacity = src.OutlineOpacity;
        dst.ShadowEnabled = src.ShadowEnabled;
        dst.ShadowColor = src.ShadowColor;
        dst.ShadowOpacity = src.ShadowOpacity;
        dst.BackgroundEnabled = src.BackgroundEnabled;
        dst.BackgroundColor = src.BackgroundColor;
        dst.BackgroundOpacity = src.BackgroundOpacity;
        dst.MarginPx = src.MarginPx;
    }

    private void SetDense(bool dense, bool showOsd, bool save = true)
    {
        _isDense = dense;
        DenseTickIcon.Opacity = dense ? 1 : 0;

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
        AdvancedControlsRow.Spacing = dense ? 4 : 6;
        foreach (var ctrl in new Control[] { AdvRecordBtn, AdvSnapshotBtn, AdvABLoopBtn, AdvFrameStepBtn })
        {
            ctrl.Height = dense ? 24 : 28;
            ctrl.Padding = dense ? new Thickness(6, 0, 6, 0) : new Thickness(8, 0, 8, 0);
        }
        StatusBarRow.Padding = dense ? new Thickness(2, 3, 2, 0) : new Thickness(2, 5, 2, 0);
        double statusFont = dense ? 10.5 : 11.5;
        StatusBarTitle.FontSize = statusFont;
        StatusBarSpeed.FontSize = statusFont;
        StatusBarTime.FontSize = statusFont;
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
        foreach (var btn in new Control[] { PrevBtn, StopBtn, NextBtn, FullscreenBtn, PipBtn, EqBtn, PlaylistBtn, LoopBtn, ShuffleBtn, MuteBtn })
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

        // Playlist pane (floating GPU-composited card)
        PlaylistPaneBorder.Width = dense ? 268 : 326;
        ApplyPlaylistCardMargin();
        PlaylistPaneBorder.CornerRadius = new CornerRadius(dense ? 10 : 12);
        PlaylistPaneBorder.Translation = new Vector3(_isPlaylistOpen ? 0f : (float)(PlaylistPaneBorder.Width + 24), 0f, dense ? 12f : 16f);
        UpdateTopRightHudTranslation();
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
            ControlBar.Margin = dense ? new Thickness(16, 0, 16, 14) : new Thickness(24, 0, 24, 24);
            ControlBar.CornerRadius = new CornerRadius(dense ? 10 : 14);
            UpdateFullscreenBarLayout();
        }

        if (save) SaveSettings();
        if (showOsd) ShowOsd(dense ? "Spacing: Dense" : "Spacing: Standard");
    }
    private void ToggleAlwaysOnTop_Click(object sender, RoutedEventArgs e) => SetAlwaysOnTop(!_isAlwaysOnTop);

    private void SetAlwaysOnTop(bool enable)
    {
        _isAlwaysOnTop = enable;
        AlwaysOnTopTickIcon.Opacity = enable ? 1 : 0;
        if (_overlappedPresenter != null) _overlappedPresenter.IsAlwaysOnTop = enable;
        ShowOsd(enable ? "Always on Top: On" : "Always on Top: Off");
    }

    // ==================== DYNAMIC MENUS ====================
    private void RefreshAllDynamicMenus()
    {
        if (_mediaPlayer == null) return;

        PopulateTrackSub(AudioTrackMenu, _mediaPlayer.AudioTrackDescription, _mediaPlayer.AudioTrack, "AudioTrack", "No audio tracks", id => { _mediaPlayer.SetAudioTrack(id); RecordCurrentTracks(audioIdOverride: id); RefreshStereoModeMenu(); if (_currentItem != null) _ = InspectAndShowFormatHudAsync(_currentItem, forceShow: true, audioTrackIdOverride: id); });
        AudioTrackMenu.IsEnabled = _mediaPlayer.Media != null && _currentItem != null && _mediaPlayer.AudioTrackDescription.Length > 0;
        RefreshStereoModeMenu();
        PopulateTrackSub(VideoTrackMenu, _mediaPlayer.VideoTrackDescription, _videoTrackDisabled ? -1 : _mediaPlayer.VideoTrack, "VideoTrack", "No video tracks", ApplyVideoTrack);
        PopulateTrackSub(SubTrackMenu, _mediaPlayer.SpuDescription, _mediaPlayer.Spu, "SubTrack", "No subtitles", id => { _mediaPlayer.SetSpu(id); RecordCurrentTracks(subIdOverride: id); });
        RefreshTitleChapterMenus();
        UpdatePlaybackMenuStates();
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
            var mi = new ToggleMenuFlyoutItem { Text = tr.Name, IsChecked = tr.Id == activeId };
            int id = tr.Id;
            mi.Click += (_, _) =>
            {
                foreach (var item in menu.Items)
                    if (item is ToggleMenuFlyoutItem t) t.IsChecked = ReferenceEquals(t, mi);
                onSelect(id);
            };
            menu.Items.Add(mi);
        }
    }

    private void RefreshTitleChapterMenus()
    {
        if (_mediaPlayer == null) return;

        TitleMenu.Items.Clear();
        var titles = _mediaPlayer.TitleDescription;
        TitleMenu.IsEnabled = titles.Length > 0;
        if (titles.Length == 0)
            TitleMenu.Items.Add(new MenuFlyoutItem { Text = "No titles", IsEnabled = false });
        else
        {
            for (int i = 0; i < titles.Length; i++)
            {
                int idx = i;
                string name = string.IsNullOrWhiteSpace(titles[i].Name) ? $"Title {i + 1}" : titles[i].Name;
                var mi = new ToggleMenuFlyoutItem { Text = name, IsChecked = _mediaPlayer.Title == i };
                mi.Click += (_, _) =>
                {
                    foreach (var item in TitleMenu.Items)
                        if (item is ToggleMenuFlyoutItem t) t.IsChecked = ReferenceEquals(t, mi);
                    _mediaPlayer.Title = idx;
                    ShowOsd(name);
                };
                TitleMenu.Items.Add(mi);
            }
        }

        ChapterMenu.Items.Clear();
        int titleIdx = _mediaPlayer.Title >= 0 ? _mediaPlayer.Title : 0;
        var chapters = _mediaPlayer.ChapterCount > 0 ? _mediaPlayer.ChapterDescription(titleIdx) : Array.Empty<TrackDescription>();
        ChapterMenu.IsEnabled = chapters.Length > 0;
        if (chapters.Length == 0)
            ChapterMenu.Items.Add(new MenuFlyoutItem { Text = "No chapters", IsEnabled = false });
        else
        {
            for (int i = 0; i < chapters.Length; i++)
            {
                int idx = i;
                string name = string.IsNullOrWhiteSpace(chapters[i].Name) ? $"Chapter {i + 1}" : chapters[i].Name;
                var mi = new ToggleMenuFlyoutItem { Text = name, IsChecked = _mediaPlayer.Chapter == i };
                mi.Click += (_, _) =>
                {
                    foreach (var item in ChapterMenu.Items)
                        if (item is ToggleMenuFlyoutItem t) t.IsChecked = ReferenceEquals(t, mi);
                    _mediaPlayer.Chapter = idx;
                    ShowOsd(name);
                };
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
            string current = _selectedAudioDeviceId;
            if (devices == null || devices.Length == 0)
            {
                AudioDeviceMenu.Items.Add(new MenuFlyoutItem { Text = "Default", IsEnabled = false });
                return;
            }
            if (!devices.Any(d => (d.DeviceIdentifier ?? "") == current))
                current = "";
            foreach (var dev in devices)
            {
                string devId = dev.DeviceIdentifier ?? "";
                string desc = string.IsNullOrWhiteSpace(dev.Description) ? (devId == "" ? "Default" : devId) : dev.Description;
                var mi = new ToggleMenuFlyoutItem { Text = desc, IsChecked = devId == current };
                mi.Click += (_, _) =>
                {
                    _selectedAudioDeviceId = devId;
                    _mediaPlayer.SetOutputDevice(devId);
                    ShowOsd($"Audio: {desc}");
                    RefreshAudioDeviceMenu();
                };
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

    private void QuitAtEnd_Click(object sender, RoutedEventArgs e)
    {
        _quitAtEnd = !_quitAtEnd;
        QuitAtEndIcon.Opacity = _quitAtEnd ? 1 : 0;
        ShowOsd(_quitAtEnd ? "Quit at end of playlist: On" : "Quit at end of playlist: Off");
    }

    private async void OpenClipboard_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var data = Clipboard.GetContent();
            if (data.Contains(StandardDataFormats.Text))
            {
                string raw = (await data.GetTextAsync()).Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(raw))
                {
                    ShowOsd("Clipboard is empty");
                    return;
                }
                if (File.Exists(raw) || Uri.TryCreate(raw, UriKind.Absolute, out _))
                {
                    AddSourcesAndPlay(new[] { raw }, playFirst: true);
                    return;
                }
            }
            ShowOsd("No valid path or URL in clipboard");
        }
        catch
        {
            ShowOsd("Could not read clipboard");
        }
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

    private async void CodecInfo_Click(object sender, RoutedEventArgs e)
    {
        string info;
        if (_mediaPlayer?.Media?.Tracks == null || _mediaPlayer.Media.Tracks.Length == 0)
            info = "No codec information available.";
        else
        {
            var sb = new System.Text.StringBuilder();
            int idx = 0;
            foreach (var tr in _mediaPlayer.Media.Tracks)
            {
                string codec = DecodeFourCc(tr.Codec);
                sb.AppendLine($"Stream {idx++}");
                sb.AppendLine($"  Type:     {tr.TrackType}");
                sb.AppendLine($"  Codec:    {codec}");
                if (!string.IsNullOrWhiteSpace(tr.Language)) sb.AppendLine($"  Language: {tr.Language}");
                if (!string.IsNullOrWhiteSpace(tr.Description)) sb.AppendLine($"  Details:  {tr.Description}");
                if (tr.Bitrate > 0) sb.AppendLine($"  Bitrate:  {tr.Bitrate / 1000} kb/s");
                if (tr.TrackType == TrackType.Video)
                {
                    sb.AppendLine($"  Size:     {tr.Data.Video.Width}×{tr.Data.Video.Height}");
                    if (tr.Data.Video.FrameRateDen > 0 && tr.Data.Video.FrameRateNum > 0)
                        sb.AppendLine($"  FPS:      {(double)tr.Data.Video.FrameRateNum / tr.Data.Video.FrameRateDen:0.###}");
                    var up = ComputeUpscaleStatus();
                    if (up.ViewW > 0 && up.ViewH > 0)
                    {
                        sb.AppendLine($"  Viewport: {up.ViewW}×{up.ViewH}");
                        sb.AppendLine($"  Output:   {up.FitW}×{up.FitH}");
                        sb.AppendLine($"  Upscaler: {up.Summary}");
                    }
                }
                else if (tr.TrackType == TrackType.Audio)
                {
                    sb.AppendLine($"  Channels: {tr.Data.Audio.Channels}");
                    sb.AppendLine($"  Rate:     {tr.Data.Audio.Rate} Hz");
                }
                sb.AppendLine();
            }
            info = sb.ToString().TrimEnd();
        }
        var scroll = new ScrollViewer
        {
            MaxHeight = 380,
            Content = new TextBlock { Text = info, FontFamily = new FontFamily("Consolas"), FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxWidth = 440, IsTextSelectionEnabled = true }
        };
        await ShowDialogAsync("Codec Information", scroll, null, "Close");
    }

    private async void Messages_Click(object sender, RoutedEventArgs e)
    {
        var box = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            Height = 300,
            Width = 500
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);

        string LoadText()
        {
            lock (_sessionLogs)
                return _sessionLogs.Count > 0 ? string.Join("\r\n", _sessionLogs) : "No messages logged in this session.";
        }
        box.Text = LoadText();

        var clearBtn = new Button { Content = "Clear" };
        clearBtn.Click += (_, _) =>
        {
            lock (_sessionLogs) _sessionLogs.Clear();
            box.Text = LoadText();
        };

        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(box);
        panel.Children.Add(clearBtn);
        await ShowDialogAsync("Messages", panel, null, "Close");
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
            "Shift+Left / Right  Seek −5s / +5s\n" +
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

    private async void Help_Click(object sender, RoutedEventArgs e)
    {
        var panel = new StackPanel { Spacing = 10, MaxWidth = 440 };
        panel.Children.Add(new TextBlock
        {
            Text = "VLC WinUI Quick Guide",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 15
        });
        panel.Children.Add(new TextBlock
        {
            Text = "• Open media: Drag & drop files/folders onto the window, press Ctrl+O, Ctrl+V (clipboard URL/path), or Ctrl+N (network stream).\n" +
                   "• Playback & Playlist: Press Ctrl+L to toggle the floating playlist. Use Space to play/pause, scroll on the seek bar (±5s) or volume (±5%, up to 200%), and click total time to toggle remaining time.\n" +
                   "• Video & Audio: Right-click anywhere on the video for the context menu. Toggle View → Dense Interface, Advanced Controls, Status Bar, or Always on top.\n" +
                   "• Subtitles: Drag in .srt files or open Subtitle → Add Subtitle File..., customize style under Tools → Preferences (Ctrl+P), or search online via View → VLsub.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5
        });
        panel.Children.Add(new HyperlinkButton
        {
            Content = "Official VLC Documentation",
            NavigateUri = new Uri("https://docs.videolan.me/vlc-user/desktop/3.0/en/index.html")
        });
        await ShowDialogAsync("Help", panel, null, "Close");
    }

    private static readonly HttpClient UpdateHttp = CreateUpdateClient();
    private static HttpClient CreateUpdateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("VlcWinUI");
        c.DefaultRequestHeaders.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return c;
    }

    private sealed record UpdateCheckResult(
        Version CurrentVer,
        string CurrentText,
        string Tag,
        string? ReleaseUrl,
        string Body,
        string? AssetName,
        string? AssetUrl,
        long AssetSize,
        bool IsUpdateAvailable);

    private static (Version Ver, string Text) GetCurrentAppVersion()
    {
        var asmVer = typeof(MainWindow).Assembly.GetName().Version;
        var currentVer = asmVer != null ? new Version(asmVer.Major, asmVer.Minor, Math.Max(0, asmVer.Build)) : new Version(1, 0, 0);
        return (currentVer, $"{currentVer.Major}.{currentVer.Minor}.{currentVer.Build}");
    }

    private static async Task<UpdateCheckResult> FetchLatestUpdateAsync(CancellationToken ct)
    {
        var (currentVer, currentText) = GetCurrentAppVersion();
        using var resp = await UpdateHttp.GetAsync("https://api.github.com/repos/rahulp73/vlc-winui/releases/latest", ct);
        resp.EnsureSuccessStatusCode();
        string json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var rootEl = doc.RootElement;

        string tag = rootEl.TryGetProperty("tag_name", out var tp) ? tp.GetString() ?? "" : "";
        string htmlUrl = rootEl.TryGetProperty("html_url", out var hp) ? hp.GetString() ?? "" : "";
        string body = rootEl.TryGetProperty("body", out var bp) ? bp.GetString() ?? "" : "";
        string? assetName = null;
        string? assetUrl = null;
        long assetSize = 0;

        if (rootEl.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in assets.EnumerateArray())
            {
                string name = a.TryGetProperty("name", out var np) ? np.GetString() ?? "" : "";
                if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                assetName = name;
                assetUrl = a.TryGetProperty("browser_download_url", out var up) ? up.GetString() : null;
                assetSize = a.TryGetProperty("size", out var sp) && sp.TryGetInt64(out long sz) ? sz : 0;
                break;
            }
        }

        string cleanVer = tag.TrimStart('v', 'V');
        bool isNewer = false;
        if (Version.TryParse(cleanVer, out var latestVer) && latestVer != null)
        {
            var normLatest = new Version(latestVer.Major, latestVer.Minor, Math.Max(0, latestVer.Build));
            isNewer = normLatest > currentVer;
        }

        return new UpdateCheckResult(currentVer, currentText, tag, string.IsNullOrWhiteSpace(htmlUrl) ? null : htmlUrl, body, assetName, assetUrl, assetSize, isNewer);
    }

    private async Task AutoCheckUpdatesOnStartupAsync()
    {
        if (!_autoCheckUpdates) return;
        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (_lastUpdateCheckUtc > 0 && nowUnix - _lastUpdateCheckUtc < 86_400) return;

        try
        {
            await Task.Delay(2500);
            if (_isDisposed || !_autoCheckUpdates) return;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var result = await FetchLatestUpdateAsync(cts.Token);
            if (_isDisposed) return;
            _lastUpdateCheckUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            SaveSettings();

            if (result.IsUpdateAvailable && !_isDialogOpen)
            {
                DispatcherQueue.TryEnqueue(async () =>
                {
                    if (_isDisposed || _isDialogOpen) return;
                    await ShowUpdateDialogAsync(result);
                });
            }
        }
        catch { /* Stay silent offline or on transient API errors */ }
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) => await ShowUpdateDialogAsync(prefetched: null);

    private async Task ShowUpdateDialogAsync(UpdateCheckResult? prefetched)
    {
        var (_, currentText) = GetCurrentAppVersion();

        var panel = new StackPanel { Spacing = 10, Width = 440 };
        var statusText = new TextBlock
        {
            Text = $"Checking for updates... (Current: VLC WinUI {currentText})",
            TextWrapping = TextWrapping.Wrap
        };
        var progress = new ProgressBar { IsIndeterminate = true, Minimum = 0, Maximum = 100 };
        var notesScroll = new ScrollViewer { MaxHeight = 160, Visibility = Visibility.Collapsed };
        var notesText = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = GetThemeBrush("TextFillColorSecondaryBrush") };
        notesScroll.Content = notesText;
        var actionRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Visibility = Visibility.Collapsed };
        var installBtn = new Button { Content = "Download & Install", Style = Application.Current.Resources["AccentButtonStyle"] as Style, Visibility = Visibility.Collapsed };
        var linkBtn = new HyperlinkButton
        {
            Content = "View Releases on GitHub",
            NavigateUri = new Uri("https://github.com/rahulp73/vlc-winui/releases")
        };
        actionRow.Children.Add(installBtn);
        actionRow.Children.Add(linkBtn);

        panel.Children.Add(statusText);
        panel.Children.Add(progress);
        panel.Children.Add(notesScroll);
        panel.Children.Add(actionRow);

        string? assetUrl = null;
        string? assetName = null;
        long assetSize = 0;

        void ApplyResult(UpdateCheckResult res)
        {
            assetName = res.AssetName;
            assetUrl = res.AssetUrl;
            assetSize = res.AssetSize;
            if (!string.IsNullOrWhiteSpace(res.ReleaseUrl) && Uri.TryCreate(res.ReleaseUrl, UriKind.Absolute, out var releaseUri))
                linkBtn.NavigateUri = releaseUri;

            if (res.IsUpdateAvailable)
            {
                string sizeText = assetSize > 0 ? $" ({assetSize / 1048576.0:0.0} MB)" : "";
                statusText.Text = $"Update available: VLC WinUI {res.Tag}{sizeText}\nCurrent version: {res.CurrentText}";
                if (!string.IsNullOrWhiteSpace(res.Body))
                {
                    notesText.Text = res.Body;
                    notesScroll.Visibility = Visibility.Visible;
                }
                if (!string.IsNullOrWhiteSpace(assetUrl))
                {
                    installBtn.Content = $"Download & Install{sizeText}";
                    installBtn.Visibility = Visibility.Visible;
                }
                linkBtn.Content = "Release Notes";
            }
            else if (Version.TryParse(res.Tag.TrimStart('v', 'V'), out _))
            {
                statusText.Text = $"You're up to date!\nCurrent version: VLC WinUI {res.CurrentText} (Latest: {res.Tag})";
            }
            else
            {
                statusText.Text = $"Latest release on GitHub: {res.Tag}\nCurrent version: {res.CurrentText}";
            }
            progress.IsIndeterminate = false;
            progress.Visibility = Visibility.Collapsed;
            actionRow.Visibility = Visibility.Visible;
        }

        var dialog = new ContentDialog
        {
            Title = prefetched != null ? "Update Available" : "Check for Updates",
            Content = panel,
            CloseButtonText = "Close",
            XamlRoot = RootGrid.XamlRoot,
            RequestedTheme = RootGrid.ActualTheme
        };

        installBtn.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(assetUrl)) return;
            installBtn.IsEnabled = false;
            dialog.IsPrimaryButtonEnabled = false;
            progress.Visibility = Visibility.Visible;
            progress.IsIndeterminate = assetSize <= 0;
            progress.Value = 0;

            try
            {
                string fileName = string.IsNullOrWhiteSpace(assetName) ? "VLC-WinUI-Update-Setup.exe" : assetName;
                string tempPath = Path.Combine(Path.GetTempPath(), fileName);
                using var resp = await UpdateHttp.GetAsync(assetUrl, HttpCompletionOption.ResponseHeadersRead);
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? assetSize;
                if (total > 0) progress.IsIndeterminate = false;

                await using (var src = await resp.Content.ReadAsStreamAsync())
                await using (var dst = File.Create(tempPath))
                {
                    byte[] buf = new byte[81920];
                    long received = 0;
                    long lastUiUpdate = 0;
                    int n;
                    while ((n = await src.ReadAsync(buf)) > 0)
                    {
                        await dst.WriteAsync(buf.AsMemory(0, n));
                        received += n;
                        long now = Environment.TickCount64;
                        if (now - lastUiUpdate > 80)
                        {
                            lastUiUpdate = now;
                            if (total > 0)
                            {
                                progress.Value = (double)received / total * 100.0;
                                statusText.Text = $"Downloading {fileName}: {received / 1048576.0:0.0} / {total / 1048576.0:0.0} MB";
                            }
                            else
                                statusText.Text = $"Downloading {fileName}: {received / 1048576.0:0.0} MB";
                        }
                    }
                }

                statusText.Text = "Starting installer...";
                progress.Value = 100;
                Process.Start(new ProcessStartInfo(tempPath) { UseShellExecute = true });
                dialog.Hide();
                Close();
            }
            catch (Exception ex)
            {
                statusText.Text = $"Download failed: {ex.Message}";
                installBtn.IsEnabled = true;
                progress.Visibility = Visibility.Collapsed;
            }
        };

        if (prefetched != null)
        {
            ApplyResult(prefetched);
        }
        else
        {
            dialog.Opened += async (_, _) =>
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    var res = await FetchLatestUpdateAsync(cts.Token);
                    _lastUpdateCheckUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    SaveSettings();
                    ApplyResult(res);
                }
                catch (Exception ex)
                {
                    statusText.Text = $"Could not check for updates: {ex.Message}\nCurrent version: VLC WinUI {currentText}";
                    progress.IsIndeterminate = false;
                    progress.Visibility = Visibility.Collapsed;
                    actionRow.Visibility = Visibility.Visible;
                }
            };
        }

        _isDialogOpen = true;
        if (_isFullscreen) SetFullscreenControlsVisible(true);
        try { await dialog.ShowAsync(); }
        finally { _isDialogOpen = false; }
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

        // Let Ctrl+... MenuBar accelerators handle themselves cleanly (except Left/Right seek, V clipboard open, Ctrl+Shift+P PiP)
        if (ctrl && shift && !alt && e.Key == VirtualKey.P)
        {
            SetPipMode(!_isPipMode);
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key is not (VirtualKey.Left or VirtualKey.Right or VirtualKey.V)) return;
        if (ctrl && e.Key == VirtualKey.V && !shift && !alt)
        {
            OpenClipboard_Click(sender, e);
            e.Handled = true;
            return;
        }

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
            case VirtualKey.Escape when _isPipMode && !ctrl && !alt: SetPipMode(false); e.Handled = true; break;
            case VirtualKey.Escape when _isFullscreen && !ctrl && !alt: SetFullscreen(false); e.Handled = true; break;
            case VirtualKey.Right:
                SeekRelative(ctrl && alt ? 300_000 : (ctrl ? 60_000 : (shift ? 5_000 : 10_000)));
                e.Handled = true; break;
            case VirtualKey.Left:
                SeekRelative(ctrl && alt ? -300_000 : (ctrl ? -60_000 : (shift ? -5_000 : -10_000)));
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
        UpdateOsdOffsetForFormatHud();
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

    private void LoadResumePositions()
    {
        _resumePositions.Clear();
        try
        {
            if (!File.Exists(ResumeFilePath)) return;
            foreach (string line in File.ReadAllLines(ResumeFilePath))
            {
                var parts = line.Split('\t', 3);
                if (parts.Length < 3) continue;
                if (long.TryParse(parts[0], out long pos) && long.TryParse(parts[1], out long len) && !string.IsNullOrWhiteSpace(parts[2]))
                    _resumePositions[parts[2]] = (pos, len);
            }
        }
        catch { }
    }

    private void SaveResumePositions()
    {
        try
        {
            var lines = _resumePositions
                .Select(kv => $"{kv.Value.TimeMs}\t{kv.Value.LengthMs}\t{kv.Key}");
            File.WriteAllLines(ResumeFilePath, lines);
        }
        catch { }
    }

    private void SaveCurrentResumePosition(bool writeDisk)
    {
        if (!_resumeEnabled || _currentItem == null || _mediaPlayer == null) return;
        long timeMs = _mediaPlayer.Time;
        long lenMs = _mediaPlayer.Length;
        if (lenMs <= 0) return;

        bool pastStart = timeMs > 60_000;
        bool nearEnd = timeMs >= lenMs * 0.95;

        // Avoid overwriting a saved resume point before the user answers the Continue prompt
        if (_pendingResumeSource == _currentItem.Source && !pastStart) return;

        if (nearEnd)
            _resumePositions.Remove(_currentItem.Source);
        else if (pastStart)
            _resumePositions[_currentItem.Source] = (timeMs, lenMs);
        else
            return;

        if (writeDisk) SaveResumePositions();
    }

    private void MaybeShowPendingResume(long lengthMs)
    {
        if (!_resumeEnabled || _reloadingEngine || _currentItem == null || _pendingResumeSource != _currentItem.Source) return;
        long target = _pendingResumeMs;
        if (lengthMs <= 0 || target <= 60_000 || target >= lengthMs * 0.95)
        {
            _pendingResumeSource = null;
            _pendingResumeMs = 0;
            return;
        }
        if (ResumeBanner.Opacity >= 1) return;
        ResumeTimeHint.Text = $"({FormatTime(target)})";
        ResumeBanner.Opacity = 1;
        ResumeBanner.IsHitTestVisible = true;
        UpdateTopRightHudTranslation();
        _resumeHideTimer.Stop();
        _resumeHideTimer.Start();
    }

    private void HideResumeBanner()
    {
        _resumeHideTimer.Stop();
        _pendingResumeSource = null;
        _pendingResumeMs = 0;
        if (ResumeBanner != null)
        {
            ResumeBanner.Opacity = 0;
            ResumeBanner.IsHitTestVisible = false;
        }
        UpdateTopRightHudTranslation();
    }

    private (int SrcW, int SrcH, int ViewW, int ViewH, int FitW, int FitH, string? Tag, string Summary) ComputeUpscaleStatus()
    {
        if (_mediaPlayer?.Media?.Tracks == null || VideoHost == null)
            return (0, 0, 0, 0, 0, 0, null, "Linear Sampler");

        int srcW = 0, srcH = 0;
        uint sarNum = 1, sarDen = 1;
        int activeVidId = _mediaPlayer.VideoTrack;
        foreach (var tr in _mediaPlayer.Media.Tracks)
        {
            if (tr.TrackType != TrackType.Video) continue;
            if (activeVidId <= 0 || tr.Id == activeVidId)
            {
                srcW = (int)tr.Data.Video.Width;
                srcH = (int)tr.Data.Video.Height;
                if (tr.Data.Video.SarNum > 0 && tr.Data.Video.SarDen > 0)
                {
                    sarNum = tr.Data.Video.SarNum;
                    sarDen = tr.Data.Video.SarDen;
                }
                if (tr.Id == activeVidId) break;
            }
        }

        double dpi = VideoHost.XamlRoot?.RasterizationScale ?? 1.0;
        int viewW = (int)Math.Round(VideoHost.ActualWidth * dpi);
        int viewH = (int)Math.Round(VideoHost.ActualHeight * dpi);
        if (srcW <= 0 || srcH <= 0 || viewW <= 0 || viewH <= 0)
            return (srcW, srcH, viewW, viewH, 0, 0, null, _d3d11UpscaleMode);

        double dar = ((double)srcW * sarNum) / ((double)srcH * sarDen);
        int fitW, fitH;
        if ((double)viewW / viewH > dar)
        {
            fitH = viewH;
            fitW = (int)Math.Round(viewH * dar);
        }
        else
        {
            fitW = viewW;
            fitH = (int)Math.Round(viewW / dar);
        }

        bool enlarging = srcW < fitW || srcH < fitH;
        if (_d3d11UpscaleMode == "super")
        {
            var sr = DisplayHdrInfo.DetectSuperResolutionSupport();
            if (!sr.AnySupported)
                return (srcW, srcH, viewW, viewH, fitW, fitH, null, "Linear Sampler (no supported VSR GPU)");
            return enlarging
                ? (srcW, srcH, viewW, viewH, fitW, fitH, "VSR", "Super Resolution (active — enlarging; check Messages for driver status)")
                : (srcW, srcH, viewW, viewH, fitW, fitH, null, "Super Resolution (standby — video not enlarged)");
        }
        if (_d3d11UpscaleMode == "processor")
        {
            return enlarging
                ? (srcW, srcH, viewW, viewH, fitW, fitH, "VP", "Video Processor (active — enlarging)")
                : (srcW, srcH, viewW, viewH, fitW, fitH, null, "Video Processor (standby — video not enlarged)");
        }
        return (srcW, srcH, viewW, viewH, fitW, fitH, null, _d3d11UpscaleMode == "point" ? "Point Sampler" : "Linear Sampler");
    }

    private void UpdateTopRightHudTranslation()
    {
        if (TopRightHud == null) return;
        float x = _isPlaylistOpen ? -(float)(PlaylistPaneBorder.Width + 12) : 0f;
        float y = _isPipMode
            ? ((MiniPlayerOverlay != null && MiniPlayerOverlay.Opacity > 0) ? 40f : 0f)
            : ((ResumeBanner != null && ResumeBanner.Opacity > 0) ? 42f : 0f);
        TopRightHud.Translation = new Vector3(x, y, 0f);
        UpdateOsdOffsetForFormatHud();
    }

    private void UpdateOsdOffsetForFormatHud()
    {
        if (OsdBadge == null || FormatHudPanel == null) return;
        if (FormatHudPanel.Opacity > 0 && FormatHudPanel.ActualHeight > 0)
            OsdBadge.Translation = new Vector3(0f, (float)FormatHudPanel.ActualHeight + 8f, 0f);
        else
            OsdBadge.Translation = Vector3.Zero;
    }

    private void ApplyVideoTrack(int id)
    {
        _videoTrackDisabled = (id == -1);
        _mediaPlayer?.SetVideoTrack(id);
        if (_videoTrackDisabled)
        {
            ClearAudioArtwork();
            ShowIdleScreen(string.IsNullOrEmpty(_activeVisualization));
        }
        else if ((_mediaPlayer?.VideoTrackCount ?? 0) > 0 && _mediaPlayer?.IsPlaying == true)
        {
            ShowIdleScreen(false);
        }
        RefreshAllDynamicMenus();
    }

    private async Task InspectAndShowFormatHudAsync(PlaylistItem item, bool forceShow, int? audioTrackIdOverride = null)
    {
        string source = item.Source;
        ContainerFormatInfo info;
        if (_formatInspectedSource == source && _currentFormatInfo != null)
        {
            info = _currentFormatInfo;
        }
        else if (!item.IsNetworkUri && File.Exists(source))
        {
            info = await Task.Run(() => MediaFormatInspector.Inspect(source));
            if (_isDisposed || _currentItem?.Source != source) return;
            _currentFormatInfo = info;
            _formatInspectedSource = source;
        }
        else
        {
            info = new ContainerFormatInfo();
            _currentFormatInfo = info;
            _formatInspectedSource = source;
        }

        if (_isDisposed || _mediaPlayer == null || _currentItem?.Source != source) return;

        // Give LibVLC a moment on fresh playback start to populate track codec/channel info
        if (!forceShow && (_mediaPlayer.Media?.Tracks == null || _mediaPlayer.Media.Tracks.Length == 0))
        {
            await Task.Delay(350);
            if (_isDisposed || _mediaPlayer == null || _currentItem?.Source != source) return;
        }

        if (!forceShow && _formatHudShownForSource == source) return;
        _formatHudShownForSource = source;

        // 1. Video dynamic range section (DOLBY VISION / HDR10 / HLG / SDR + live Windows HDR & upscaler state)
        bool hasVideo = !_videoTrackDisabled && _mediaPlayer.VideoTrackCount > 0 && string.IsNullOrEmpty(_activeVisualization);
        bool? monitorHdrOn = hasVideo ? DisplayHdrInfo.IsWindowMonitorHdrEnabled(_hwnd) : null;
        bool hdrOutputActive = monitorHdrOn == true;
        var upscale = hasVideo ? ComputeUpscaleStatus() : default;
        string scaleNote = (hasVideo && upscale.Tag != null)
            ? $"{upscale.SrcW}×{upscale.SrcH} → {upscale.FitW}×{upscale.FitH} · {upscale.Tag}"
            : "";

        if (hasVideo && info.IsHdr)
        {
            HdrBadgeTitle.Text = info.HdrLabel;
            string outState = hdrOutputActive
                ? "PASSTHROUGH"
                : (monitorHdrOn == false ? "TONE-MAPPED → SDR" : "");
            var parts = new List<string>(3);
            if (!string.IsNullOrEmpty(info.HdrSubLabel)) parts.Add(info.HdrSubLabel);
            if (!string.IsNullOrEmpty(outState)) parts.Add(outState);
            if (!string.IsNullOrEmpty(scaleNote)) parts.Add(scaleNote);
            HdrBadgeSub.Text = string.Join(" · ", parts);
            HdrBadgeSub.Visibility = parts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            FormatHudPanel.BorderBrush = new SolidColorBrush(info.IsDolbyVision
                ? ColorHelper.FromArgb(210, 255, 255, 255)
                : ColorHelper.FromArgb(hdrOutputActive ? (byte)220 : (byte)160, 224, 177, 90));
            HdrBadge.Visibility = Visibility.Visible;
        }
        else if (hasVideo)
        {
            HdrBadgeTitle.Text = "SDR";
            bool autoHdr = string.Equals(_d3d11HdrMode, "generate", StringComparison.OrdinalIgnoreCase)
                           && monitorHdrOn == true
                           && DisplayHdrInfo.DetectNvidiaTrueHdrSupport().Supported;
            var parts = new List<string>(2);
            if (autoHdr) parts.Add("RTX HDR");
            if (!string.IsNullOrEmpty(scaleNote)) parts.Add(scaleNote);
            HdrBadgeSub.Text = string.Join(" · ", parts);
            HdrBadgeSub.Visibility = parts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            FormatHudPanel.BorderBrush = autoHdr
                ? new SolidColorBrush(ColorHelper.FromArgb(200, 224, 177, 90))
                : (GetThemeBrush("CardStrokeColorDefaultBrush") ?? new SolidColorBrush(ColorHelper.FromArgb(72, 255, 255, 255)));
            HdrBadge.Visibility = Visibility.Visible;
        }
        else
        {
            FormatHudPanel.BorderBrush = GetThemeBrush("CardStrokeColorDefaultBrush") ?? new SolidColorBrush(ColorHelper.FromArgb(72, 255, 255, 255));
            HdrBadge.Visibility = Visibility.Collapsed;
        }

        // 2. Audio format pill (matches active audio track + container Atmos/TrueHD/DTS metadata)
        int activeAudioId = audioTrackIdOverride ?? _mediaPlayer.AudioTrack;
        bool showAudio = false;
        if (activeAudioId != -1)
        {
            string vlcCodec = "";
            string? vlcDesc = null;
            uint vlcCh = 0;
            int activeAudioOrd = -1;
            var tracks = _mediaPlayer.Media?.Tracks;
            if (tracks != null)
            {
                int ord = 0;
                foreach (var tr in tracks)
                {
                    if (tr.TrackType != TrackType.Audio) continue;
                    if (activeAudioId == tr.Id || (activeAudioOrd < 0 && activeAudioId <= 0))
                    {
                        vlcCodec = DecodeFourCc(tr.Codec);
                        vlcDesc = tr.Description;
                        vlcCh = tr.Data.Audio.Channels;
                        activeAudioOrd = ord;
                        if (activeAudioId == tr.Id) break;
                    }
                    ord++;
                }
            }
            ContainerAudioInfo? cAudio = null;
            if (activeAudioOrd >= 0 && activeAudioOrd < info.AudioTracks.Count)
                cAudio = info.AudioTracks[activeAudioOrd];
            else if (info.AudioTracks.Count == 1)
                cAudio = info.AudioTracks[0];

            // Include AudioTrackDescription label (often holds "Atmos" / "DTS-HD MA" hints from MKV)
            if (_mediaPlayer.AudioTrackDescription != null)
            {
                foreach (var td in _mediaPlayer.AudioTrackDescription)
                {
                    if (td.Id == activeAudioId && !string.IsNullOrWhiteSpace(td.Name))
                    {
                        vlcDesc = $"{vlcDesc} {td.Name}".Trim();
                        break;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(vlcCodec) || cAudio != null)
            {
                var (title, chLabel) = MediaFormatInspector.FormatAudioBadge(vlcCodec, vlcDesc, vlcCh, cAudio);
                AudioBadgeTitle.Text = title;
                AudioBadgeChannelsText.Text = chLabel;
                AudioBadgeChannels.Visibility = string.IsNullOrEmpty(chLabel) ? Visibility.Collapsed : Visibility.Visible;
                showAudio = true;
            }
        }
        AudioBadge.Visibility = showAudio ? Visibility.Visible : Visibility.Collapsed;
        FormatHudDivider.Visibility = (HdrBadge.Visibility == Visibility.Visible && showAudio)
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (HdrBadge.Visibility == Visibility.Visible || showAudio)
        {
            FormatHudPanel.Opacity = 1;
            FormatHudPanel.UpdateLayout();
            UpdateTopRightHudTranslation();
            _formatHudTimer.Stop();
            _formatHudTimer.Start();
        }
        else
        {
            FormatHudPanel.Opacity = 0;
            OsdBadge.Translation = Vector3.Zero;
        }
    }

    private void ResumeContinue_Click(object sender, RoutedEventArgs e)
    {
        long target = _pendingResumeMs;
        HideResumeBanner();
        if (_mediaPlayer != null && target > 0 && _mediaPlayer.Length > 0)
        {
            long clamped = Math.Clamp(target, 0, _mediaPlayer.Length);
            _mediaPlayer.Time = clamped;
            ElapsedText.Text = FormatTime(clamped);
            UpdateDurationText(clamped, _mediaPlayer.Length);
            _updatingSeekFromVlc = true;
            SeekSlider.Value = Math.Clamp((double)clamped / _mediaPlayer.Length * 1000.0, 0, 1000);
            _updatingSeekFromVlc = false;
            ShowOsd($"Resumed at {FormatTime(clamped)}");
        }
    }

    private void ResumeDismiss_Click(object sender, RoutedEventArgs e) => HideResumeBanner();

    // ==================== TASKBAR THUMBNAIL BUTTON STATE ====================
    private void UpdateBridgeState(bool playing)
    {
        bool hasPlaylist = _allItems.Count > 0;
        _mediaBridge?.UpdatePlaybackState(playing, hasPlaylist);
        if (MiniPlayPauseIcon != null)
            MiniPlayPauseIcon.Glyph = playing ? "\uE769" : "\uE768";
    }

    // ==================== FEATURE 2: SEEK-BAR HOVER PREVIEW & CHAPTER TICKS ====================
    private void ChapterTicksCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => DrawChapterTicks();

    private void RebuildChapterTicks()
    {
        try
        {
            if (_mediaPlayer != null && _mediaPlayer.Length > 0 && _mediaPlayer.ChapterCount > 0)
            {
                int titleIdx = _mediaPlayer.Title >= 0 ? _mediaPlayer.Title : 0;
                _chapters = _mediaPlayer.FullChapterDescriptions(titleIdx);
            }
            else
            {
                _chapters = null;
            }
        }
        catch { _chapters = null; }
        DrawChapterTicks();
    }

    private void DrawChapterTicks()
    {
        if (ChapterTicksCanvas == null) return;
        ChapterTicksCanvas.Children.Clear();
        long len = _mediaPlayer?.Length ?? 0;
        double w = ChapterTicksCanvas.ActualWidth;
        if (_chapters == null || len <= 0 || w <= 4) return;
        double h = ChapterTicksCanvas.ActualHeight > 0 ? ChapterTicksCanvas.ActualHeight : 12;
        var tickBrush = new SolidColorBrush(ColorHelper.FromArgb(190, 255, 255, 255));
        foreach (var ch in _chapters)
        {
            if (ch.TimeOffset <= 0 || ch.TimeOffset >= len) continue;
            double x = Math.Clamp((double)ch.TimeOffset / len * w, 0, w - 2);
            var rect = new Microsoft.UI.Xaml.Shapes.Rectangle
            {
                Width = 2,
                Height = 8,
                RadiusX = 1,
                RadiusY = 1,
                Fill = tickBrush
            };
            Canvas.SetLeft(rect, x - 1);
            Canvas.SetTop(rect, (h - 8) / 2.0);
            ChapterTicksCanvas.Children.Add(rect);
        }
    }

    private void SeekSlider_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_isPipMode || _mediaPlayer == null || _mediaPlayer.Length <= 0 || SeekSlider.ActualWidth <= 20)
        {
            HideSeekPreview();
            return;
        }

        var pos = e.GetCurrentPoint(SeekSlider).Position;
        double ratio = Math.Clamp((pos.X - 10.0) / Math.Max(1.0, SeekSlider.ActualWidth - 20.0), 0.0, 1.0);
        long posMs = (long)Math.Round(ratio * _mediaPlayer.Length);

        SeekPreviewTime.Text = FormatTime(posMs);
        string? chapterName = null;
        if (_chapters != null)
        {
            foreach (var ch in _chapters)
            {
                if (ch.TimeOffset <= posMs && !string.IsNullOrWhiteSpace(ch.Name))
                    chapterName = ch.Name;
            }
        }
        if (!string.IsNullOrWhiteSpace(chapterName))
        {
            SeekPreviewChapter.Text = chapterName;
            SeekPreviewChapter.Visibility = Visibility.Visible;
        }
        else
        {
            SeekPreviewChapter.Visibility = Visibility.Collapsed;
        }

        bool canThumb = !_currentIsAudioOnly && !_videoTrackDisabled && _currentItem != null
                        && !_currentItem.IsNetworkUri && File.Exists(_currentItem.Source);
        if (!canThumb)
        {
            SeekPreviewImageHost.Visibility = Visibility.Collapsed;
            SeekPreviewImage.Source = null;
        }

        double xInHost = SeekSlider.TransformToVisual(VideoHost).TransformPoint(new Windows.Foundation.Point(pos.X, 0)).X;
        _lastSeekHoverXInHost = xInHost;
        PositionSeekPreviewCard(xInHost, canThumb);
        SeekPreviewCard.Opacity = 1;

        _isHoveringSeek = true;
        if (canThumb && _currentItem != null && _thumbProvider != null)
        {
            long bucket = SeekThumbnailProvider.GetBucket(posMs, _mediaPlayer.Length);
            if (_thumbProvider.TryGetCached(_currentItem.Source, posMs, _mediaPlayer.Length, out var cached))
            {
                if (_shownThumbBucket != bucket)
                    RenderSeekThumbnail(cached, force: true);
            }
            else
            {
                _thumbProvider.RequestFrame(_currentItem.Source, posMs, _mediaPlayer.Length, GetActiveVideoDisplayAspect());
            }
        }
    }

    private double GetActiveVideoDisplayAspect()
    {
        try
        {
            if (_mediaPlayer?.Media?.Tracks != null)
            {
                int activeVidId = _mediaPlayer.VideoTrack;
                foreach (var tr in _mediaPlayer.Media.Tracks)
                {
                    if (tr.TrackType != TrackType.Video) continue;
                    if (activeVidId <= 0 || tr.Id == activeVidId)
                    {
                        uint w = tr.Data.Video.Width;
                        uint h = tr.Data.Video.Height;
                        uint sarN = tr.Data.Video.SarNum > 0 ? tr.Data.Video.SarNum : 1;
                        uint sarD = tr.Data.Video.SarDen > 0 ? tr.Data.Video.SarDen : 1;
                        if (w > 0 && h > 0) return ((double)w * sarN) / ((double)h * sarD);
                    }
                }
            }
        }
        catch { }
        return 16.0 / 9.0;
    }

    private void PositionSeekPreviewCard(double xInHost, bool expectThumb)
    {
        double cardW = SeekPreviewCard.ActualWidth > 0 ? SeekPreviewCard.ActualWidth : (expectThumb ? 194 : 68);
        double left = Math.Clamp(xInHost - cardW / 2.0, 8, Math.Max(8, VideoHost.ActualWidth - cardW - 8));
        double bottom = _isFullscreen
            ? Math.Max(12, ControlBar.ActualHeight + (_isDense ? 22 : 32))
            : 10;
        SeekPreviewCard.Margin = new Thickness(left, 0, 0, bottom);
    }

    private void RenderSeekThumbnail(SeekThumbnailProvider.ThumbFrame frame, bool force = false)
    {
        if (_isDisposed || !_isHoveringSeek || _currentItem?.Source != frame.Source) return;
        try
        {
            if (_seekPreviewBitmap == null || _seekPreviewBmpW != frame.Width || _seekPreviewBmpH != frame.Height)
            {
                _seekPreviewBmpW = frame.Width;
                _seekPreviewBmpH = frame.Height;
                _seekPreviewBitmap = new WriteableBitmap(frame.Width, frame.Height);
                SeekPreviewImage.Source = _seekPreviewBitmap;
            }
            using (var stream = _seekPreviewBitmap.PixelBuffer.AsStream())
            {
                stream.Seek(0, SeekOrigin.Begin);
                stream.Write(frame.Bgra, 0, frame.Bgra.Length);
            }
            _seekPreviewBitmap.Invalidate();
            _shownThumbBucket = frame.Bucket;

            bool wasCollapsed = SeekPreviewImageHost.Visibility != Visibility.Visible;
            SeekPreviewImageHost.Visibility = Visibility.Visible;
            if (wasCollapsed)
            {
                SeekPreviewCard.UpdateLayout();
                PositionSeekPreviewCard(_lastSeekHoverXInHost, expectThumb: true);
            }
        }
        catch { }
    }

    private void SeekSlider_PointerExited(object sender, PointerRoutedEventArgs e) => HideSeekPreview();

    private void HideSeekPreview(bool resetImage = false)
    {
        _isHoveringSeek = false;
        if (SeekPreviewCard != null) SeekPreviewCard.Opacity = 0;
        if (resetImage)
        {
            _shownThumbBucket = -1;
            _seekPreviewBitmap = null;
            _seekPreviewBmpW = 0;
            _seekPreviewBmpH = 0;
            if (SeekPreviewImage != null) SeekPreviewImage.Source = null;
            if (SeekPreviewImageHost != null) SeekPreviewImageHost.Visibility = Visibility.Collapsed;
        }
    }

    // ==================== FEATURE 3: REMEMBER AUDIO & SUBTITLE TRACKS ====================
    private void LoadRememberedTracks()
    {
        _rememberedTracks.Clear();
        try
        {
            if (!File.Exists(TracksFilePath)) return;
            foreach (string line in File.ReadAllLines(TracksFilePath))
            {
                var parts = line.Split('\t', 3);
                if (parts.Length < 3) continue;
                if (int.TryParse(parts[0], out int aId) && int.TryParse(parts[1], out int sId) && !string.IsNullOrWhiteSpace(parts[2]))
                    _rememberedTracks[parts[2]] = (aId, sId);
            }
        }
        catch { }
    }

    private void SaveRememberedTracks()
    {
        try
        {
            var lines = _rememberedTracks.Select(kv => $"{kv.Value.AudioId}\t{kv.Value.SubId}\t{kv.Key}");
            File.WriteAllLines(TracksFilePath, lines);
        }
        catch { }
    }

    private void RecordCurrentTracks(int? audioIdOverride = null, int? subIdOverride = null)
    {
        if (!_rememberTracks || _currentItem == null || _mediaPlayer == null) return;
        string src = _currentItem.Source;
        bool had = _rememberedTracks.TryGetValue(src, out var cur);
        int a = audioIdOverride ?? (had ? cur.AudioId : -2);
        int s = subIdOverride ?? (had ? cur.SubId : -2);
        _rememberedTracks[src] = (a, s);
        SaveRememberedTracks();
    }

    private void TryRestoreRememberedTracks()
    {
        if (!_rememberTracks || _reloadingEngine || _currentItem == null || _mediaPlayer == null) return;
        string src = _currentItem.Source;
        if (_tracksRestoredForSource == src) return;
        if (!_rememberedTracks.TryGetValue(src, out var saved))
        {
            _tracksRestoredForSource = src;
            return;
        }

        var audioTracks = _mediaPlayer.AudioTrackDescription;
        var subTracks = _mediaPlayer.SpuDescription;
        if ((audioTracks == null || audioTracks.Length == 0) && (subTracks == null || subTracks.Length == 0))
            return;

        _tracksRestoredForSource = src;
        if (saved.AudioId >= -1 && audioTracks != null && audioTracks.Any(t => t.Id == saved.AudioId) && _mediaPlayer.AudioTrack != saved.AudioId)
        {
            _mediaPlayer.SetAudioTrack(saved.AudioId);
            _ = InspectAndShowFormatHudAsync(_currentItem, forceShow: false, audioTrackIdOverride: saved.AudioId);
        }
        if (saved.SubId >= -1 && subTracks != null && subTracks.Any(t => t.Id == saved.SubId) && _mediaPlayer.Spu != saved.SubId)
        {
            _mediaPlayer.SetSpu(saved.SubId);
        }
    }

    // ==================== FEATURE 5: MINI PLAYER / PICTURE-IN-PICTURE ====================
    private void TogglePip_Click(object sender, RoutedEventArgs e) => SetPipMode(!_isPipMode);

    private void SetMiniPlayerOverlayVisible(bool visible)
    {
        if (MiniPlayerOverlay == null) return;
        MiniPlayerOverlay.Opacity = visible ? 1 : 0;
        MiniPlayerOverlay.IsHitTestVisible = visible;
        UpdateTopRightHudTranslation();
    }

    private void SetPipMode(bool enable)
    {
        if (_isPipMode == enable) return;
        if (enable && _isFullscreen) SetFullscreen(false);

        _isPipMode = enable;
        if (PipBtn != null) PipBtn.IsChecked = enable;
        HideSeekPreview();

        if (enable)
        {
            _prePipWasMaximized = _overlappedPresenter?.State == OverlappedPresenterState.Maximized;
            _prePipWasResizable = _overlappedPresenter?.IsResizable ?? true;
            _prePipWasPlaylistOpen = _isPlaylistOpen;
            _prePipWasMinimal = _isMinimal;
            if (_prePipWasMaximized) _overlappedPresenter?.Restore();
            _prePipPos = _appWindow.Position;
            _prePipSize = _appWindow.Size;

            // Drop Mica backdrop & switch RootGrid to black so Light-mode frame can never leak a white line at the top
            _windowBackdrop ??= SystemBackdrop;
            SystemBackdrop = null;
            ExtendsContentIntoTitleBar = false;
            RootGrid.Background = _blackBrush;
            TitleBarRow.Height = new GridLength(0);
            AppTitleBar.Visibility = Visibility.Collapsed;
            MenuBarHost.Visibility = Visibility.Collapsed;
            Grid.SetRow(StageContainer, 0);
            Grid.SetRowSpan(StageContainer, 3);
            if (_prePipWasPlaylistOpen) SetPlaylistOpen(false, animate: false);
            DockedBarRow.Height = new GridLength(0);
            ControlBar.Visibility = Visibility.Collapsed;
            TopRightHud.Margin = new Thickness(10);
            ApplyResumeBannerMode(pip: true);
            UpdateTopRightHudTranslation();

            // Strip native Win32 frame styles + set DWMWA_COLOR_NONE so zero white pixels appear on any side
            if (_overlappedPresenter != null)
            {
                _overlappedPresenter.IsResizable = false;
                _overlappedPresenter.SetBorderAndTitleBar(false, false);
                _overlappedPresenter.IsAlwaysOnTop = true;
            }
            _savedPipStyle = GetWindowLongPtr(_hwnd, GWL_STYLE);
            long framelessStyle = _savedPipStyle.ToInt64() & ~(WS_CAPTION | WS_THICKFRAME | WS_BORDER | WS_DLGFRAME);
            SetWindowLongPtr(_hwnd, GWL_STYLE, (IntPtr)framelessStyle);
            SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED);
            SetDwmPipBorder(true);

            var area = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
            double dpi = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;
            double dar = GetActiveVideoDisplayAspect();
            int w = (int)Math.Round(420 * dpi);
            int h = (int)Math.Round(w / dar);
            int minW = (int)Math.Round(280 * dpi);
            int minH = (int)Math.Round(158 * dpi);
            if (h < minH) { h = minH; w = (int)Math.Round(h * dar); }
            int maxH = (int)Math.Round(area.WorkArea.Height * 0.65);
            if (h > maxH) { h = maxH; w = (int)Math.Round(h * dar); }
            if (w < minW) { w = minW; h = (int)Math.Round(w / dar); }
            _appWindow.MoveAndResize(new RectInt32(
                area.WorkArea.X + area.WorkArea.Width - w - 16,
                area.WorkArea.Y + area.WorkArea.Height - h - 16,
                w, h));

            MiniPlayerTitle.Text = _activeWindowVideoTitle ?? "VLC media player";
            MiniPlayPauseIcon.Glyph = _mediaPlayer?.IsPlaying == true ? "\uE769" : "\uE768";
            long curLen = _mediaPlayer?.Length ?? 0;
            long curTime = _mediaPlayer?.Time ?? 0;
            _updatingSeekFromVlc = true;
            if (MiniPlayerSeekSlider != null)
                MiniPlayerSeekSlider.Value = curLen > 0 ? Math.Clamp((double)curTime / curLen * 1000.0, 0, 1000) : 0;
            _updatingSeekFromVlc = false;
            if (MiniElapsedText != null) MiniElapsedText.Text = FormatTime(curTime);
            UpdateDurationText(curTime, curLen);
            MiniPlayerOverlay.Visibility = Visibility.Visible;
            MiniPlayerResizeLayer.Visibility = Visibility.Visible;
            EnsurePipResizeCursors();
            SetMiniPlayerOverlayVisible(true);
            _pipHideTimer.Stop();
            _pipHideTimer.Start();
            SetCursorHidden(false);
        }
        else
        {
            _pipHideTimer.Stop();
            _pipDragging = false;
            _pipResizeEdge = null;
            SetMiniPlayerOverlayVisible(false);
            MiniPlayerOverlay.Visibility = Visibility.Collapsed;
            MiniPlayerResizeLayer.Visibility = Visibility.Collapsed;
            TopRightHud.Margin = new Thickness(16);
            ApplyResumeBannerMode(pip: false);
            UpdateTopRightHudTranslation();
            ControlBar.Visibility = Visibility.Visible;
            DockedBarRow.Height = GridLength.Auto;
            Grid.SetRow(StageContainer, 2);
            Grid.SetRowSpan(StageContainer, 1);
            TitleBarRow.Height = new GridLength(_isDense ? 30 : 36);
            AppTitleBar.Visibility = Visibility.Visible;
            MenuBarHost.Visibility = _prePipWasMinimal ? Visibility.Collapsed : Visibility.Visible;

            if (_savedPipStyle != IntPtr.Zero)
            {
                SetWindowLongPtr(_hwnd, GWL_STYLE, _savedPipStyle);
                SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED);
                _savedPipStyle = IntPtr.Zero;
            }
            SetDwmPipBorder(false);
            if (_overlappedPresenter != null)
            {
                _overlappedPresenter.SetBorderAndTitleBar(true, true);
                _overlappedPresenter.IsResizable = _prePipWasResizable;
                _overlappedPresenter.IsAlwaysOnTop = _isAlwaysOnTop;
            }
            RootGrid.Background = _transparentBrush;
            if (_windowBackdrop != null)
                SystemBackdrop = _windowBackdrop;
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);
            UpdateTitleBarInsets();

            _appWindow.MoveAndResize(new RectInt32(
                _prePipPos.X, _prePipPos.Y,
                Math.Max(320, _prePipSize.Width), Math.Max(200, _prePipSize.Height)));
            if (_prePipWasMaximized) _overlappedPresenter?.Maximize();
            if (_prePipWasPlaylistOpen) SetPlaylistOpen(true, animate: false);
        }
    }

    private void ApplyResumeBannerMode(bool pip)
    {
        if (ResumeBanner == null) return;
        if (pip)
        {
            ResumeBanner.HorizontalAlignment = HorizontalAlignment.Center;
            ResumeBanner.Margin = new Thickness(10, 48, 10, 0);
            ResumeBanner.CornerRadius = new CornerRadius(10);
            ResumeBanner.BorderThickness = new Thickness(1);
            ResumeBanner.BorderBrush = GetThemeBrush("CardStrokeColorDefaultBrush");
            ResumeBanner.Background = GetThemeBrush("FullscreenControlBarBrush");
            ResumeBanner.Padding = new Thickness(10, 4, 6, 4);
            Canvas.SetZIndex(ResumeBanner, 31);
            ResumePromptText.Text = "Resume?";
            ResumePromptText.FontSize = 11.5;
            ResumeTimeHint.FontSize = 11.5;
        }
        else
        {
            ResumeBanner.HorizontalAlignment = HorizontalAlignment.Stretch;
            ResumeBanner.Margin = new Thickness(0);
            ResumeBanner.CornerRadius = new CornerRadius(0);
            ResumeBanner.BorderThickness = new Thickness(0, 0, 0, 1);
            ResumeBanner.BorderBrush = GetThemeBrush("DividerStrokeColorDefaultBrush");
            ResumeBanner.Background = GetThemeBrush("TransportBarAcrylicBrush");
            ResumeBanner.Padding = new Thickness(12, 5, 12, 5);
            Canvas.SetZIndex(ResumeBanner, 20);
            ResumePromptText.Text = "Do you want to restart the playback where left off?";
            ResumePromptText.FontSize = 12.5;
            ResumeTimeHint.FontSize = 12;
        }
    }

    private void SetDwmPipBorder(bool pip)
    {
        if (pip && _savedFrameBorderThickness < 0)
        {
            if (DwmGetWindowAttribute(_hwnd, DWMWA_VISIBLE_FRAME_BORDER_THICKNESS, out int cur, sizeof(int)) == 0 && cur >= 0)
                _savedFrameBorderThickness = cur;
        }
        int border = unchecked((int)(pip ? DWMWA_COLOR_NONE : DWMWA_COLOR_DEFAULT));
        int corner = (int)(pip ? 2 : DWMWCP_DEFAULT); // 2 = DWMWCP_ROUND
        int dark = pip ? 1 : (RootGrid.ActualTheme == ElementTheme.Dark ? 1 : 0);
        int thickness = pip ? 0 : (_savedFrameBorderThickness >= 0 ? _savedFrameBorderThickness : 1);
        DwmSetWindowAttribute(_hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        DwmSetWindowAttribute(_hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));
        DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        DwmSetWindowAttribute(_hwnd, DWMWA_VISIBLE_FRAME_BORDER_THICKNESS, ref thickness, sizeof(int));
    }

    private void EnsurePipResizeCursors()
    {
        if (_pipResizeCursorsSet || ProtectedCursorProp == null) return;
        _pipResizeCursorsSet = true;
        try
        {
            var we = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
            var ns = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth);
            var nwse = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthwestSoutheast);
            var nesw = InputSystemCursor.Create(InputSystemCursorShape.SizeNortheastSouthwest);
            ProtectedCursorProp.SetValue(PipEdgeLeft, we);
            ProtectedCursorProp.SetValue(PipEdgeRight, we);
            ProtectedCursorProp.SetValue(PipEdgeTop, ns);
            ProtectedCursorProp.SetValue(PipEdgeBottom, ns);
            ProtectedCursorProp.SetValue(PipCornerTL, nwse);
            ProtectedCursorProp.SetValue(MiniPlayerCornerGrip, nwse);
            ProtectedCursorProp.SetValue(PipCornerTR, nesw);
            ProtectedCursorProp.SetValue(PipCornerBL, nesw);
        }
        catch { }
    }

    private void PipResize_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPipMode || sender is not FrameworkElement el || el.Tag is not string edge) return;
        if (!e.GetCurrentPoint(el).Properties.IsLeftButtonPressed) return;
        _pipResizeEdge = edge;
        GetCursorPos(out _pipResizeStartCursor);
        _pipResizeStartPos = _appWindow.Position;
        _pipResizeStartSize = _appWindow.Size;
        el.CapturePointer(e.Pointer);
        _pipHideTimer.Stop();
        e.Handled = true;
    }

    private void PipResize_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPipMode || string.IsNullOrEmpty(_pipResizeEdge)) return;
        if (!GetCursorPos(out var cur)) return;

        double dpi = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;
        double dar = GetActiveVideoDisplayAspect();
        int minW = (int)Math.Round(280 * dpi);
        int minH = (int)Math.Round(158 * dpi);
        var area = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
        int maxW = Math.Max(minW, area.WorkArea.Width - 16);
        int maxH = Math.Max(minH, area.WorkArea.Height - 16);

        int dx = cur.X - _pipResizeStartCursor.X;
        int dy = cur.Y - _pipResizeStartCursor.Y;
        int startX = _pipResizeStartPos.X;
        int startY = _pipResizeStartPos.Y;
        int startW = _pipResizeStartSize.Width;
        int startH = _pipResizeStartSize.Height;

        int w = startW;
        int h = startH;

        bool hasL = _pipResizeEdge.Contains('L');
        bool hasR = _pipResizeEdge.Contains('R');
        bool hasT = _pipResizeEdge.Contains('T');
        bool hasB = _pipResizeEdge.Contains('B');

        // Lock resizing to the active video's exact aspect ratio so no black bars appear
        if ((hasL || hasR) && !(hasT || hasB))
        {
            w = startW + (hasR ? dx : -dx);
            h = (int)Math.Round(w / dar);
        }
        else if ((hasT || hasB) && !(hasL || hasR))
        {
            h = startH + (hasB ? dy : -dy);
            w = (int)Math.Round(h * dar);
        }
        else
        {
            int dw = hasR ? dx : -dx;
            int dh = hasB ? dy : -dy;
            if (Math.Abs(dw) >= Math.Abs(dh * dar))
            {
                w = startW + dw;
                h = (int)Math.Round(w / dar);
            }
            else
            {
                h = startH + dh;
                w = (int)Math.Round(h * dar);
            }
        }

        // Clamp min and max while preserving exact aspect ratio
        if (w < minW) { w = minW; h = (int)Math.Round(w / dar); }
        if (h < minH) { h = minH; w = (int)Math.Round(h * dar); }
        if (w > maxW) { w = maxW; h = (int)Math.Round(w / dar); }
        if (h > maxH) { h = maxH; w = (int)Math.Round(h * dar); }

        int x = hasL ? startX + (startW - w) : startX;
        int y = hasT ? startY + (startH - h) : startY;

        _appWindow.MoveAndResize(new RectInt32(x, y, w, h));
        e.Handled = true;
    }

    private void PipResize_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_pipResizeEdge)) return;
        _pipResizeEdge = null;
        if (sender is FrameworkElement el) el.ReleasePointerCapture(e.Pointer);
        if (_isPipMode)
        {
            _pipHideTimer.Stop();
            _pipHideTimer.Start();
        }
        e.Handled = true;
    }

    private void MiniSeekSlider_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _isMiniSeeking = true;
        _pipHideTimer.Stop();
    }
    private void MiniSeekSlider_PointerReleased(object sender, PointerRoutedEventArgs e) => CommitMiniSeek();
    private void MiniSeekSlider_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => CommitMiniSeek();
    private void MiniSeekSlider_ManipulationStarted(object sender, ManipulationStartedRoutedEventArgs e)
    {
        _isMiniSeeking = true;
        _pipHideTimer.Stop();
    }
    private void MiniSeekSlider_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e) => CommitMiniSeek();

    private void MiniSeekSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingSeekFromVlc || _mediaPlayer == null || _mediaPlayer.Length <= 0) return;
        long targetMs = (long)(e.NewValue / 1000.0 * _mediaPlayer.Length);
        if (MiniElapsedText != null) MiniElapsedText.Text = FormatTime(targetMs);
        if (_showRemainingTime) UpdateDurationText(targetMs, _mediaPlayer.Length);
        if (!_isMiniSeeking && Math.Abs(e.NewValue - e.OldValue) > 6)
            _mediaPlayer.Time = targetMs;
    }

    private void CommitMiniSeek()
    {
        if (!_isMiniSeeking) return;
        _isMiniSeeking = false;
        if (_mediaPlayer != null && _mediaPlayer.Length > 0 && MiniPlayerSeekSlider != null)
            _mediaPlayer.Time = (long)(MiniPlayerSeekSlider.Value / 1000.0 * _mediaPlayer.Length);
        if (_isPipMode)
        {
            _pipHideTimer.Stop();
            _pipHideTimer.Start();
        }
    }

    private void MiniPlayerDrag_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPipMode || !e.GetCurrentPoint(MiniPlayerTopBar).Properties.IsLeftButtonPressed) return;
        _pipDragging = true;
        GetCursorPos(out _pipDragStartCursor);
        _pipDragStartPos = _appWindow.Position;
        MiniPlayerTopBar.CapturePointer(e.Pointer);
        _pipHideTimer.Stop();
        e.Handled = true;
    }

    private void MiniPlayerDrag_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_pipDragging || !_isPipMode) return;
        if (GetCursorPos(out var cur))
        {
            _appWindow.Move(new PointInt32(
                _pipDragStartPos.X + (cur.X - _pipDragStartCursor.X),
                _pipDragStartPos.Y + (cur.Y - _pipDragStartCursor.Y)));
        }
        e.Handled = true;
    }

    private void MiniPlayerDrag_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_pipDragging) return;
        _pipDragging = false;
        MiniPlayerTopBar.ReleasePointerCapture(e.Pointer);
        if (_isPipMode)
        {
            _pipHideTimer.Stop();
            _pipHideTimer.Start();
        }
        e.Handled = true;
    }

    // ==================== FEATURE 6: AUDIO-ONLY COVER ART & BLURRED BACKDROP ====================
    private void ClearAudioArtwork()
    {
        _lastArtworkSource = null;
        if (AudioArtBackdrop != null) { AudioArtBackdrop.Opacity = 0; AudioArtBackdrop.Source = null; }
        if (AudioArtScrim != null) AudioArtScrim.Opacity = 0;
        if (AudioArtCard != null) AudioArtCard.Visibility = Visibility.Collapsed;
        if (AudioArtImage != null) AudioArtImage.Source = null;
        _artworkBackdropSource?.Dispose();
        _artworkBackdropSource = null;
    }

    private async Task UpdateAudioArtworkAndMetadataAsync(PlaylistItem item)
    {
        var mp = _mediaPlayer;
        if (mp == null || mp.Media == null) return;
        bool isAudioOnly = mp.VideoTrackCount <= 0 && string.IsNullOrEmpty(_activeVisualization);
        _currentIsAudioOnly = isAudioOnly;
        if (!isAudioOnly)
        {
            ClearAudioArtwork();
            return;
        }

        string source = item.Source;
        var media = mp.Media;

        try
        {
            if (!item.IsNetworkUri && !media.IsParsed)
                await media.Parse(MediaParseOptions.ParseLocal, 1500);
        }
        catch { }

        if (_isDisposed || mp != _mediaPlayer || _currentItem?.Source != source || mp.Media == null) return;

        isAudioOnly = mp.VideoTrackCount <= 0 && string.IsNullOrEmpty(_activeVisualization);
        _currentIsAudioOnly = isAudioOnly;
        if (!isAudioOnly)
        {
            ClearAudioArtwork();
            return;
        }

        string? metaTitle = null, metaArtist = null, metaAlbum = null, artUrl = null;
        try
        {
            metaTitle = mp.Media.Meta(MetadataType.Title);
            metaArtist = mp.Media.Meta(MetadataType.Artist);
            metaAlbum = mp.Media.Meta(MetadataType.Album);
            artUrl = mp.Media.Meta(MetadataType.ArtworkURL);
        }
        catch { }

        string displayTitle = !string.IsNullOrWhiteSpace(metaTitle)
            ? metaTitle
            : (item.IsNetworkUri ? item.Title : Path.GetFileNameWithoutExtension(item.Title));
        string? artPath = MediaPreviewHelper.ResolveArtworkPath(artUrl, item.IsNetworkUri ? null : item.Source);

        if (string.IsNullOrEmpty(artPath))
        {
            ClearAudioArtwork();
            ShowIdleScreen(true);
            return;
        }

        if (_lastArtworkSource == artPath && AudioArtCard.Visibility == Visibility.Visible) return;
        _lastArtworkSource = artPath;

        try
        {
            AudioArtImage.Source = new BitmapImage(new Uri(artPath));
            AudioArtTitleText.Text = displayTitle;
            string sub = string.Join(" — ", new[] { metaArtist, metaAlbum }.Where(s => !string.IsNullOrWhiteSpace(s)));
            AudioArtSubtitleText.Text = sub;
            AudioArtSubtitleText.Visibility = string.IsNullOrEmpty(sub) ? Visibility.Collapsed : Visibility.Visible;
            AudioArtCard.Visibility = Visibility.Visible;
            IdleEmblem.Visibility = Visibility.Collapsed;

            var sb = await Task.Run(() => MediaPreviewHelper.CreateBlurredBackdropAsync(artPath));
            if (_isDisposed || _currentItem?.Source != source || !_currentIsAudioOnly || _lastArtworkSource != artPath)
            {
                sb?.Dispose();
                return;
            }
            if (sb != null)
            {
                var nextSrc = new SoftwareBitmapSource();
                await nextSrc.SetBitmapAsync(sb);
                sb.Dispose();
                var oldSrc = _artworkBackdropSource;
                _artworkBackdropSource = nextSrc;
                AudioArtBackdrop.Source = nextSrc;
                AudioArtBackdrop.Opacity = 1;
                AudioArtScrim.Opacity = 1;
                oldSrc?.Dispose();
            }
        }
        catch { }
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        SaveCurrentResumePosition(writeDisk: true);
        _isDisposed = true;
        SetCursorHidden(false);
        _blankCursor?.Dispose();
        _fsHideTimer.Stop();
        _osdHideTimer.Stop();
        _formatHudTimer.Stop();
        _resumeHideTimer.Stop();
        _thumbProvider?.Dispose();
        _pipHideTimer.Stop();
        _dwmTransitionRestoreTimer.Stop();
        _mediaBridge?.Dispose();
        ClearAudioArtwork();
        StopRendererDiscovery();
        _mediaPlayer?.Stop();
        VideoView.MediaPlayer = null;
        _equalizer?.Dispose();
        _mediaPlayer?.Dispose();
        _libVLC?.Dispose();
    }
}
