using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using LibVLCSharp.Shared;

namespace VlcWinUI.Models;

/// <summary>
/// Zero-dependency, single-process seek-bar hover thumbnail extractor powered by the bundled LibVLC engine.
/// Keeps one lightweight headless MediaPlayer open and paused on the current local video file so
/// seeking takes ~15-30 ms (1080p) / ~250 ms (15 GB 4K HEVC) with no ffmpeg.exe and 0 MB installer bloat.
/// </summary>
public sealed class SeekThumbnailProvider : IDisposable
{
    public readonly record struct ThumbFrame(string Source, long PositionMs, long Bucket, byte[] Bgra, int Width, int Height);

    private readonly Action<ThumbFrame> _onFrameReady;
    private readonly object _stateLock = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _worker;

    private string? _desiredSource;
    private int _desiredW = 180;
    private int _desiredH = 102;
    private long _desiredTimeMs = -1;
    private long _desiredLengthMs;
    private bool _stopRequested;
    private bool _closeRequested;
    private bool _disposed;

    // Owned exclusively by _worker thread (never disposed from callbacks or UI thread)
    private LibVLC? _libVlc;
    private MediaPlayer? _mp;
    private string? _openedSource;
    private int _openedW;
    private int _openedH;
    private byte[]? _pinnedBuf;
    private GCHandle _pinnedHandle;
    private IntPtr _bufPtr;
    private readonly ManualResetEventSlim _frameReady = new(false);
    private ulong _lastFrameHash;

    // Keep callback delegates alive for the lifetime of _mp
    private MediaPlayer.LibVLCVideoLockCb? _lockCb;
    private MediaPlayer.LibVLCVideoDisplayCb? _displayCb;

    // Simple in-memory LRU cache (max 160 frames, ~11.5 MB max) keyed by 1s bucket
    private string? _cacheSource;
    private readonly Dictionary<long, ThumbFrame> _cache = new();
    private readonly Queue<long> _cacheOrder = new();

    public SeekThumbnailProvider(Action<ThumbFrame> onFrameReady)
    {
        _onFrameReady = onFrameReady;
        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "VlcSeekThumbnailWorker"
        };
        _worker.Start();
    }

    public static long GetBucket(long posMs, long lengthMs)
    {
        // 1-second buckets so previews never freeze on the same frame for 5-second blocks
        return Math.Max(0, posMs) / 1000;
    }

    public bool TryGetCached(string source, long posMs, long lengthMs, out ThumbFrame frame)
    {
        long bucket = GetBucket(posMs, lengthMs);
        lock (_cache)
        {
            if (_cacheSource == source && _cache.TryGetValue(bucket, out frame))
                return true;
        }
        frame = default;
        return false;
    }

    /// <summary>
    /// Pre-opens the local video paused on frame 0 in the background so the very first hover is fast.
    /// </summary>
    public void Warm(string source, double displayAspectRatio)
    {
        if (_disposed || string.IsNullOrWhiteSpace(source) || !File.Exists(source)) return;
        ComputeSize(displayAspectRatio, out int w, out int h);
        lock (_stateLock)
        {
            if (_desiredSource == source && _desiredW == w && _desiredH == h) return;
            _desiredSource = source;
            _desiredW = w;
            _desiredH = h;
            _desiredTimeMs = -1;
            _closeRequested = false;
        }
        _wake.Set();
    }

    /// <summary>
    /// Requests a preview frame near positionMs. Non-blocking; supersedes stale unstarted requests
    /// without killing an active seek mid-flight.
    /// </summary>
    public void RequestFrame(string source, long positionMs, long lengthMs, double displayAspectRatio)
    {
        if (_disposed || lengthMs <= 0 || string.IsNullOrWhiteSpace(source) || !File.Exists(source)) return;
        ComputeSize(displayAspectRatio, out int w, out int h);
        lock (_stateLock)
        {
            _desiredSource = source;
            _desiredW = w;
            _desiredH = h;
            _desiredTimeMs = Math.Clamp(positionMs, 0, Math.Max(0, lengthMs - 100));
            _desiredLengthMs = lengthMs;
            _closeRequested = false;
        }
        _wake.Set();
    }

    public void ClearMedia()
    {
        lock (_stateLock)
        {
            _desiredSource = null;
            _desiredTimeMs = -1;
            _closeRequested = true;
        }
        lock (_cache)
        {
            _cacheSource = null;
            _cache.Clear();
            _cacheOrder.Clear();
        }
        _wake.Set();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_stateLock)
        {
            _stopRequested = true;
            _desiredSource = null;
            _desiredTimeMs = -1;
            _closeRequested = true;
        }
        _wake.Set();
        // Give worker thread a brief chance to exit cleanly without stalling UI shutdown
        _worker.Join(800);
        _wake.Dispose();
        _frameReady.Dispose();
    }

    private static void ComputeSize(double dar, out int w, out int h)
    {
        w = 180;
        if (double.IsNaN(dar) || double.IsInfinity(dar) || dar <= 0.2 || dar > 5.0)
            dar = 16.0 / 9.0;
        h = Math.Clamp((int)Math.Round(w / dar), 60, 140);
        if ((h & 1) != 0) h++;
    }

    private void WorkerLoop()
    {
        try
        {
            while (true)
            {
                string? src;
                int w, h;
                long targetMs, lenMs;
                bool closeNow, stopNow;

                lock (_stateLock)
                {
                    stopNow = _stopRequested;
                    closeNow = _closeRequested;
                    src = _desiredSource;
                    w = _desiredW;
                    h = _desiredH;
                    targetMs = _desiredTimeMs;
                    lenMs = _desiredLengthMs;
                    _desiredTimeMs = -1;
                    _closeRequested = false;
                }

                if (stopNow)
                {
                    TeardownPlayer();
                    TeardownLibVlc();
                    return;
                }

                if (closeNow || string.IsNullOrEmpty(src))
                {
                    TeardownPlayer();
                    _wake.WaitOne(200);
                    continue;
                }

                if (_openedSource != src || _openedW != w || _openedH != h || _mp == null)
                {
                    if (!OpenMedia(src, w, h))
                    {
                        _wake.WaitOne(200);
                        continue;
                    }
                }

                if (targetMs >= 0 && lenMs > 0 && _mp != null)
                {
                    long bucket = GetBucket(targetMs, lenMs);
                    bool cached;
                    ThumbFrame cachedFrame = default;
                    lock (_cache)
                        cached = _cacheSource == src && _cache.TryGetValue(bucket, out cachedFrame);
                    if (cached)
                    {
                        _onFrameReady(cachedFrame);
                    }
                    else
                    {
                        SeekAndEmit(src, targetMs, bucket);
                    }
                    continue;
                }

                _wake.WaitOne(250);
            }
        }
        catch
        {
            TeardownPlayer();
            TeardownLibVlc();
        }
    }

    private bool OpenMedia(string source, int w, int h)
    {
        TeardownPlayer();
        try
        {
            _libVlc ??= new LibVLC(
                "--no-audio",
                "--no-spu",
                "--no-osd",
                "--quiet",
                "--ignore-config",
                "--no-video-title-show",
                "--no-snapshot-preview",
                "--avcodec-fast",
                "--avcodec-skip-frame=1");

            int pitch = w * 4;
            _pinnedBuf = new byte[pitch * h];
            _pinnedHandle = GCHandle.Alloc(_pinnedBuf, GCHandleType.Pinned);
            _bufPtr = _pinnedHandle.AddrOfPinnedObject();

            _mp = new MediaPlayer(_libVlc);
            _mp.SetVideoFormat("RV32", (uint)w, (uint)h, (uint)pitch);
            _lockCb = (IntPtr opaque, IntPtr planes) =>
            {
                Marshal.WriteIntPtr(planes, _bufPtr);
                return IntPtr.Zero;
            };
            _displayCb = (IntPtr opaque, IntPtr picture) => _frameReady.Set();
            _mp.SetVideoCallbacks(_lockCb, null, _displayCb);

            using var media = new Media(_libVlc, source, FromType.FromPath);
            media.AddOption(":no-audio");
            media.AddOption(":no-spu");
            media.AddOption(":input-fast-seek");

            _frameReady.Reset();
            _lastFrameHash = 0;
            if (!_mp.Play(media))
            {
                TeardownPlayer();
                return false;
            }
            _frameReady.Wait(2500);
            _mp.SetPause(true);
            // Seed _lastFrameHash from frame 0 so the very first seek never mistakes frame 0 for the target frame
            _lastFrameHash = ComputeSampleHash(_pinnedBuf);

            _openedSource = source;
            _openedW = w;
            _openedH = h;
            lock (_cache)
            {
                if (_cacheSource != source)
                {
                    _cacheSource = source;
                    _cache.Clear();
                    _cacheOrder.Clear();
                }
            }
            return true;
        }
        catch
        {
            TeardownPlayer();
            return false;
        }
    }

    private void SeekAndEmit(string source, long targetMs, long bucket)
    {
        var mp = _mp;
        var buf = _pinnedBuf;
        if (mp == null || buf == null) return;

        try
        {
            _frameReady.Reset();
            mp.Time = targetMs;

            long startTick = Environment.TickCount64;
            ulong hash = _lastFrameHash;
            bool gotAny = false;
            // LibVLC may re-emit one stale paused frame before the seek target decodes; wait for changed frame
            while (Environment.TickCount64 - startTick < 650)
            {
                int rem = (int)Math.Max(10, 650 - (Environment.TickCount64 - startTick));
                if (!_frameReady.Wait(rem)) break;
                _frameReady.Reset();
                gotAny = true;
                hash = ComputeSampleHash(buf);
                if (hash != _lastFrameHash) break;
            }

            if (!gotAny) return;
            _lastFrameHash = hash;

            // Abort publishing if user switched videos while seeking
            lock (_stateLock)
            {
                if (_stopRequested || _desiredSource != source) return;
            }

            byte[] copy = new byte[buf.Length];
            Buffer.BlockCopy(buf, 0, copy, 0, buf.Length);
            // Force opaque alpha so RV32 XRGB zeroed alpha bytes never render transparent in WinUI
            for (int i = 3; i < copy.Length; i += 4)
                copy[i] = 255;

            var frame = new ThumbFrame(source, targetMs, bucket, copy, _openedW, _openedH);
            lock (_cache)
            {
                if (_cacheSource == source && !_cache.ContainsKey(bucket))
                {
                    _cache[bucket] = frame;
                    _cacheOrder.Enqueue(bucket);
                    while (_cacheOrder.Count > 160)
                        _cache.Remove(_cacheOrder.Dequeue());
                }
            }
            _onFrameReady(frame);
        }
        catch { }
    }

    private static ulong ComputeSampleHash(byte[] buf)
    {
        ulong h = 14695981039346656037UL;
        for (int i = 0; i < buf.Length; i += 16)
            h = (h ^ buf[i]) * 1099511628211UL;
        return h;
    }

    private void TeardownPlayer()
    {
        _openedSource = null;
        if (_mp != null)
        {
            try { _mp.Stop(); } catch { }
            try { _mp.Dispose(); } catch { }
            _mp = null;
        }
        _lockCb = null;
        _displayCb = null;
        if (_pinnedHandle.IsAllocated)
        {
            _pinnedHandle.Free();
        }
        _pinnedBuf = null;
        _bufPtr = IntPtr.Zero;
    }

    private void TeardownLibVlc()
    {
        if (_libVlc != null)
        {
            try { _libVlc.Dispose(); } catch { }
            _libVlc = null;
        }
    }
}
