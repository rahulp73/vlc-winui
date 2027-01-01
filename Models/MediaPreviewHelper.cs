using System;
using System.IO;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace VlcWinUI.Models;

/// <summary>
/// Helpers for:
/// 1. Resolving local/embedded album artwork paths for audio-only playback
/// 2. Generating a soft blurred ambient backdrop bitmap in pure C# (zero Win2D dependency)
/// </summary>
public static class MediaPreviewHelper
{
    private static readonly string[] SidecarCoverNames =
    {
        "cover.jpg", "cover.jpeg", "cover.png",
        "folder.jpg", "folder.jpeg", "folder.png",
        "front.jpg", "front.png", "album.jpg", "album.png"
    };

    public static string? ResolveArtworkPath(string? vlcArtworkUrl, string? mediaFilePath)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(vlcArtworkUrl))
            {
                if (Uri.TryCreate(vlcArtworkUrl, UriKind.Absolute, out var uri) && uri.IsFile)
                {
                    string p = uri.LocalPath;
                    if (File.Exists(p)) return p;
                }
                else if (File.Exists(vlcArtworkUrl))
                {
                    return vlcArtworkUrl;
                }
            }

            if (!string.IsNullOrWhiteSpace(mediaFilePath) && File.Exists(mediaFilePath))
            {
                string? dir = Path.GetDirectoryName(mediaFilePath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    foreach (string name in SidecarCoverNames)
                    {
                        string candidate = Path.Combine(dir, name);
                        if (File.Exists(candidate)) return candidate;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Decodes an image file downscaled to max 64px, applies 3 passes of box blur (Gaussian approximation),
    /// and returns a BGRA8 premultiplied SoftwareBitmap ready for a WinUI SoftwareBitmapSource backdrop.
    /// </summary>
    public static async Task<SoftwareBitmap?> CreateBlurredBackdropAsync(string imagePath)
    {
        try
        {
            byte[] fileBytes = await File.ReadAllBytesAsync(imagePath);
            using var ras = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(fileBytes);
                await writer.StoreAsync();
            }
            ras.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(ras);
            const uint targetSize = 72;
            double aspect = decoder.PixelHeight > 0 ? (double)decoder.PixelWidth / decoder.PixelHeight : 1.0;
            uint w = aspect >= 1 ? targetSize : Math.Max(16, (uint)Math.Round(targetSize * aspect));
            uint h = aspect >= 1 ? Math.Max(16, (uint)Math.Round(targetSize / aspect)) : targetSize;

            var transform = new BitmapTransform { ScaledWidth = w, ScaledHeight = h, InterpolationMode = BitmapInterpolationMode.Linear };
            var pd = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
                ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
            byte[] px = pd.DetachPixelData();
            byte[] tmp = new byte[px.Length];

            // 3-pass separable box blur ≈ smooth Gaussian blur
            for (int pass = 0; pass < 3; pass++)
            {
                BoxBlurH(px, tmp, (int)w, (int)h, 4);
                BoxBlurV(tmp, px, (int)w, (int)h, 4);
            }

            // Slight darken so foreground album art & white title stay crisp
            for (int i = 0; i < px.Length; i += 4)
            {
                px[i + 0] = (byte)(px[i + 0] * 0.58);
                px[i + 1] = (byte)(px[i + 1] * 0.58);
                px[i + 2] = (byte)(px[i + 2] * 0.58);
                px[i + 3] = 255;
            }

            var sb = new SoftwareBitmap(BitmapPixelFormat.Bgra8, (int)w, (int)h, BitmapAlphaMode.Premultiplied);
            var buf = Windows.Security.Cryptography.CryptographicBuffer.CreateFromByteArray(px);
            sb.CopyFromBuffer(buf);
            return sb;
        }
        catch
        {
            return null;
        }
    }

    private static void BoxBlurH(byte[] src, byte[] dst, int w, int h, int r)
    {
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                int b = 0, g = 0, red = 0, cnt = 0;
                int x0 = Math.Max(0, x - r), x1 = Math.Min(w - 1, x + r);
                for (int i = x0; i <= x1; i++)
                {
                    int o = (row + i) * 4;
                    b += src[o]; g += src[o + 1]; red += src[o + 2]; cnt++;
                }
                int d = (row + x) * 4;
                dst[d] = (byte)(b / cnt);
                dst[d + 1] = (byte)(g / cnt);
                dst[d + 2] = (byte)(red / cnt);
                dst[d + 3] = 255;
            }
        }
    }

    private static void BoxBlurV(byte[] src, byte[] dst, int w, int h, int r)
    {
        for (int y = 0; y < h; y++)
        {
            int y0 = Math.Max(0, y - r), y1 = Math.Min(h - 1, y + r);
            for (int x = 0; x < w; x++)
            {
                int b = 0, g = 0, red = 0, cnt = 0;
                for (int j = y0; j <= y1; j++)
                {
                    int o = (j * w + x) * 4;
                    b += src[o]; g += src[o + 1]; red += src[o + 2]; cnt++;
                }
                int d = (y * w + x) * 4;
                dst[d] = (byte)(b / cnt);
                dst[d + 1] = (byte)(g / cnt);
                dst[d + 2] = (byte)(red / cnt);
                dst[d + 3] = 255;
            }
        }
    }
}
