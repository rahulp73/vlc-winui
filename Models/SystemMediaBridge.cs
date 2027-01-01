using System;
using System.Runtime.InteropServices;

namespace VlcWinUI.Models;

/// <summary>
/// Unpackaged WinUI 3 bridge for taskbar thumbnail toolbar buttons (Prev / Play-Pause / Next) via ITaskbarList3.
/// Zero external packages; icons are generated in-memory as 16x16 ARGB HICONs.
/// </summary>
public sealed class SystemMediaBridge : IDisposable
{
    private const uint WM_COMMAND = 0x0111;
    private const int BTN_PREV = 1001;
    private const int BTN_PLAYPAUSE = 1002;
    private const int BTN_NEXT = 1003;

    private const uint THB_ICON = 0x0002;
    private const uint THB_TOOLTIP = 0x0004;
    private const uint THB_FLAGS = 0x0008;
    private const uint THBF_ENABLED = 0x0000;
    private const uint THBF_DISABLED = 0x0001;

    private enum TBPFLAG : uint
    {
        TBPF_NOPROGRESS = 0x0,
        TBPF_NORMAL = 0x2,
        TBPF_PAUSED = 0x8
    }

    private readonly IntPtr _hwnd;
    private readonly Action _onPlayPause;
    private readonly Action _onPrev;
    private readonly Action _onNext;

    private ITaskbarList3? _taskbar;
    private bool _thumbButtonsAdded;
    private uint _taskbarCreatedMsg;
    private SubclassProc? _subclassDelegate;
    private bool _subclassed;

    private IntPtr _iconPrev;
    private IntPtr _iconPlay;
    private IntPtr _iconPause;
    private IntPtr _iconNext;
    private bool _isPlaying;
    private bool _hasPlaylist;
    private bool _disposed;

    public SystemMediaBridge(
        IntPtr hwnd,
        Action onPlayPause,
        Action onPrev,
        Action onNext)
    {
        _hwnd = hwnd;
        _onPlayPause = onPlayPause;
        _onPrev = onPrev;
        _onNext = onNext;

        try { _iconPrev = CreateGlyphIcon(0); } catch { }
        try { _iconPlay = CreateGlyphIcon(1); } catch { }
        try { _iconPause = CreateGlyphIcon(2); } catch { }
        try { _iconNext = CreateGlyphIcon(3); } catch { }

        InitTaskbar();
    }

    private void InitTaskbar()
    {
        try
        {
            _taskbarCreatedMsg = RegisterWindowMessage("TaskbarButtonCreated");
            _subclassDelegate = WindowSubclassProc;
            _subclassed = SetWindowSubclass(_hwnd, _subclassDelegate, (UIntPtr)1, UIntPtr.Zero);

            var type = Type.GetTypeFromCLSID(new Guid("56fdf344-fd6d-11d0-958a-006097c9a090"));
            if (type != null)
            {
                _taskbar = (ITaskbarList3?)Activator.CreateInstance(type);
                _taskbar?.HrInit();
                TryAddThumbButtons();
            }
        }
        catch
        {
            _taskbar = null;
        }
    }

    public void EnsureThumbButtons() => TryAddThumbButtons();

    private void TryAddThumbButtons()
    {
        if (_disposed || _taskbar == null || _thumbButtonsAdded) return;
        try
        {
            var buttons = BuildThumbButtons(_isPlaying, _hasPlaylist);
            int hr = _taskbar.ThumbBarAddButtons(_hwnd, (uint)buttons.Length, buttons);
            if (hr == 0) _thumbButtonsAdded = true;
        }
        catch { }
    }

    private THUMBBUTTON[] BuildThumbButtons(bool playing, bool hasPlaylist)
    {
        uint navFlags = hasPlaylist ? THBF_ENABLED : THBF_DISABLED;
        return new[]
        {
            new THUMBBUTTON { dwMask = THB_ICON | THB_TOOLTIP | THB_FLAGS, iId = BTN_PREV, hIcon = _iconPrev, szTip = "Previous", dwFlags = navFlags },
            new THUMBBUTTON { dwMask = THB_ICON | THB_TOOLTIP | THB_FLAGS, iId = BTN_PLAYPAUSE, hIcon = playing ? _iconPause : _iconPlay, szTip = playing ? "Pause" : "Play", dwFlags = THBF_ENABLED },
            new THUMBBUTTON { dwMask = THB_ICON | THB_TOOLTIP | THB_FLAGS, iId = BTN_NEXT, hIcon = _iconNext, szTip = "Next", dwFlags = navFlags }
        };
    }

    private IntPtr WindowSubclassProc(IntPtr hWnd, uint uMsg, UIntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData)
    {
        if (!_disposed)
        {
            if (uMsg == WM_COMMAND && ((long)wParam & 0xFFFF) is BTN_PREV or BTN_PLAYPAUSE or BTN_NEXT)
            {
                int cmd = (int)((long)wParam & 0xFFFF);
                if (cmd == BTN_PREV) _onPrev();
                else if (cmd == BTN_PLAYPAUSE) _onPlayPause();
                else if (cmd == BTN_NEXT) _onNext();
                return IntPtr.Zero;
            }
            if (_taskbarCreatedMsg != 0 && uMsg == _taskbarCreatedMsg)
            {
                _thumbButtonsAdded = false;
                TryAddThumbButtons();
            }
        }
        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    public void UpdatePlaybackState(bool playing, bool hasPlaylist)
    {
        _isPlaying = playing;
        _hasPlaylist = hasPlaylist;

        if (_taskbar != null)
        {
            try
            {
                if (_thumbButtonsAdded)
                    _taskbar.ThumbBarUpdateButtons(_hwnd, 3, BuildThumbButtons(playing, hasPlaylist));
                else
                    TryAddThumbButtons();
            }
            catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_subclassed && _subclassDelegate != null)
            {
                RemoveWindowSubclass(_hwnd, _subclassDelegate, (UIntPtr)1);
                _subclassed = false;
            }
        }
        catch { }
        _taskbar = null;
        if (_iconPrev != IntPtr.Zero) { DestroyIcon(_iconPrev); _iconPrev = IntPtr.Zero; }
        if (_iconPlay != IntPtr.Zero) { DestroyIcon(_iconPlay); _iconPlay = IntPtr.Zero; }
        if (_iconPause != IntPtr.Zero) { DestroyIcon(_iconPause); _iconPause = IntPtr.Zero; }
        if (_iconNext != IntPtr.Zero) { DestroyIcon(_iconNext); _iconNext = IntPtr.Zero; }
    }

    // ==================== IN-MEMORY 16x16 TOOLBAR ICONS ====================
    private static IntPtr CreateGlyphIcon(int kind)
    {
        const int sz = 16;
        // Build a 32-bit BGRA DIB + empty 1bpp AND mask inside an ICONDIRENTRY-less icon image
        int headerSize = 40;
        int colorBytes = sz * sz * 4;
        int maskStride = 4; // 16 bits padded to DWORD
        int maskBytes = maskStride * sz;
        byte[] img = new byte[headerSize + colorBytes + maskBytes];
        BitConverter.GetBytes(headerSize).CopyTo(img, 0);
        BitConverter.GetBytes(sz).CopyTo(img, 4);
        BitConverter.GetBytes(sz * 2).CopyTo(img, 8);
        BitConverter.GetBytes((ushort)1).CopyTo(img, 12);
        BitConverter.GetBytes((ushort)32).CopyTo(img, 14);

        void Plot(int x, int y, byte alpha = 255)
        {
            if (x < 0 || x >= sz || y < 0 || y >= sz) return;
            int dy = (sz - 1) - y; // bottom-up DIB
            int off = headerSize + (dy * sz + x) * 4;
            img[off + 0] = 240;
            img[off + 1] = 240;
            img[off + 2] = 240;
            img[off + 3] = alpha;
        }

        if (kind == 0) // Previous: bar | + left triangle
        {
            for (int y = 3; y <= 12; y++) { Plot(3, y); Plot(4, y); }
            for (int y = 3; y <= 12; y++)
            {
                int half = Math.Abs(y - 7);
                for (int x = 6 + (int)(half * 1.15); x <= 12; x++) Plot(x, y);
            }
        }
        else if (kind == 1) // Play triangle
        {
            for (int y = 2; y <= 13; y++)
            {
                double dist = Math.Abs(y - 7.5);
                int maxX = 12 - (int)Math.Round(dist * 1.45);
                for (int x = 4; x <= maxX; x++) Plot(x, y);
            }
        }
        else if (kind == 2) // Pause bars
        {
            for (int y = 3; y <= 12; y++)
            {
                Plot(4, y); Plot(5, y); Plot(6, y);
                Plot(9, y); Plot(10, y); Plot(11, y);
            }
        }
        else // Next: right triangle + bar |
        {
            for (int y = 3; y <= 12; y++)
            {
                int half = Math.Abs(y - 7);
                for (int x = 3; x <= 9 - (int)(half * 1.15); x++) Plot(x, y);
            }
            for (int y = 3; y <= 12; y++) { Plot(11, y); Plot(12, y); }
        }

        return CreateIconFromResourceEx(img, (uint)img.Length, true, 0x00030000, sz, sz, 0);
    }

    // ==================== NATIVE INTEROP ====================
    private delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, UIntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct THUMBBUTTON
    {
        public uint dwMask;
        public uint iId;
        public uint iBitmap;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szTip;
        public uint dwFlags;
    }

    [ComImport]
    [Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        [PreserveSig] int HrInit();
        [PreserveSig] int AddTab(IntPtr hwnd);
        [PreserveSig] int DeleteTab(IntPtr hwnd);
        [PreserveSig] int ActivateTab(IntPtr hwnd);
        [PreserveSig] int SetActiveAlt(IntPtr hwnd);
        [PreserveSig] int MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fFullscreen);
        [PreserveSig] int SetProgressValue(IntPtr hwnd, ulong ullCompleted, ulong ullTotal);
        [PreserveSig] int SetProgressState(IntPtr hwnd, TBPFLAG tbpFlags);
        [PreserveSig] int RegisterTab(IntPtr hwndTab, IntPtr hwndMDI);
        [PreserveSig] int UnregisterTab(IntPtr hwndTab);
        [PreserveSig] int SetTabOrder(IntPtr hwndTab, IntPtr hwndInsertBefore);
        [PreserveSig] int SetTabActive(IntPtr hwndTab, IntPtr hwndMDI, uint dwReserved);
        [PreserveSig] int ThumbBarAddButtons(IntPtr hwnd, uint cButtons, [MarshalAs(UnmanagedType.LPArray)] THUMBBUTTON[] pButton);
        [PreserveSig] int ThumbBarUpdateButtons(IntPtr hwnd, uint cButtons, [MarshalAs(UnmanagedType.LPArray)] THUMBBUTTON[] pButton);
        [PreserveSig] int ThumbBarSetImageList(IntPtr hwnd, IntPtr himl);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconFromResourceEx(byte[] presbits, uint dwResSize, [MarshalAs(UnmanagedType.Bool)] bool fIcon, uint dwVer, int cxDesired, int cyDesired, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass, UIntPtr dwRefData);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, UIntPtr wParam, IntPtr lParam);
}
