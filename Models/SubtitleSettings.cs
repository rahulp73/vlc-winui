using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;

namespace VlcWinUI.Models;

public sealed class SubtitleSettings
{
    public bool Enabled { get; set; } = true;
    public bool AutoDetectFiles { get; set; } = true;
    public string PreferredLanguage { get; set; } = "";
    public string Encoding { get; set; } = "";

    public string FontFamily { get; set; } = "Arial";
    public int RelFontSize { get; set; } = 0;        // VLC pi_sizes: 0=Auto, 20=Smaller, 18=Small, 16=Normal, 12=Large, 6=Larger
    public int TextScale { get; set; } = 100;        // 10..500 (%)
    public bool Bold { get; set; } = false;

    public uint FontColor { get; set; } = 0xFFFFFF;
    public int FontOpacity { get; set; } = 255;      // 0..255

    public int OutlineThickness { get; set; } = 4;   // VLC: 0=None, 2=Thin, 4=Normal, 6=Thick
    public uint OutlineColor { get; set; } = 0x000000;
    public int OutlineOpacity { get; set; } = 255;

    public bool ShadowEnabled { get; set; } = true;
    public uint ShadowColor { get; set; } = 0x000000;
    public int ShadowOpacity { get; set; } = 128;

    public bool BackgroundEnabled { get; set; } = false;
    public uint BackgroundColor { get; set; } = 0x000000;
    public int BackgroundOpacity { get; set; } = 128;

    public int MarginPx { get; set; } = 0;           // --sub-margin (-200..400)

    public SubtitleSettings Clone() => (SubtitleSettings)MemberwiseClone();

    public IEnumerable<string> ToLibVlcOptions()
    {
        yield return Enabled ? "--spu" : "--no-spu";
        yield return AutoDetectFiles ? "--sub-autodetect-file" : "--no-sub-autodetect-file";
        if (!string.IsNullOrWhiteSpace(PreferredLanguage))
            yield return $"--sub-language={PreferredLanguage.Trim()}";
        if (!string.IsNullOrWhiteSpace(Encoding))
            yield return $"--subsdec-encoding={Encoding.Trim()}";

        if (!string.IsNullOrWhiteSpace(FontFamily))
            yield return $"--freetype-font={FontFamily.Trim()}";
        yield return $"--freetype-rel-fontsize={RelFontSize}";
        yield return $"--sub-text-scale={Math.Clamp(TextScale, 10, 500)}";
        yield return Bold ? "--freetype-bold" : "--no-freetype-bold";

        yield return $"--freetype-color={FontColor & 0xFFFFFF}";
        yield return $"--freetype-opacity={Math.Clamp(FontOpacity, 0, 255)}";

        yield return $"--freetype-outline-thickness={Math.Clamp(OutlineThickness, 0, 50)}";
        yield return $"--freetype-outline-color={OutlineColor & 0xFFFFFF}";
        yield return $"--freetype-outline-opacity={Math.Clamp(OutlineOpacity, 0, 255)}";

        yield return $"--freetype-shadow-color={ShadowColor & 0xFFFFFF}";
        yield return $"--freetype-shadow-opacity={(ShadowEnabled ? Math.Clamp(ShadowOpacity, 0, 255) : 0)}";

        yield return $"--freetype-background-color={BackgroundColor & 0xFFFFFF}";
        yield return $"--freetype-background-opacity={(BackgroundEnabled ? Math.Clamp(BackgroundOpacity, 0, 255) : 0)}";

        yield return $"--sub-margin={Math.Clamp(MarginPx, -200, 400)}";
    }

    public IEnumerable<string> ToSettingsLines()
    {
        yield return $"sub.enabled={Enabled}";
        yield return $"sub.autodetect={AutoDetectFiles}";
        yield return $"sub.lang={PreferredLanguage}";
        yield return $"sub.encoding={Encoding}";
        yield return $"sub.font={FontFamily}";
        yield return $"sub.relsize={RelFontSize}";
        yield return $"sub.scale={TextScale}";
        yield return $"sub.bold={Bold}";
        yield return $"sub.color={FontColor:X6}";
        yield return $"sub.opacity={FontOpacity}";
        yield return $"sub.outline.thickness={OutlineThickness}";
        yield return $"sub.outline.color={OutlineColor:X6}";
        yield return $"sub.outline.opacity={OutlineOpacity}";
        yield return $"sub.shadow.enabled={ShadowEnabled}";
        yield return $"sub.shadow.color={ShadowColor:X6}";
        yield return $"sub.shadow.opacity={ShadowOpacity}";
        yield return $"sub.bg.enabled={BackgroundEnabled}";
        yield return $"sub.bg.color={BackgroundColor:X6}";
        yield return $"sub.bg.opacity={BackgroundOpacity}";
        yield return $"sub.margin={MarginPx}";
    }

    public void ApplySettingLine(string key, string val)
    {
        switch (key.ToLowerInvariant())
        {
            case "sub.enabled": if (bool.TryParse(val, out bool en)) Enabled = en; break;
            case "sub.autodetect": if (bool.TryParse(val, out bool ad)) AutoDetectFiles = ad; break;
            case "sub.lang": PreferredLanguage = val; break;
            case "sub.encoding": Encoding = val; break;
            case "sub.font": if (!string.IsNullOrWhiteSpace(val)) FontFamily = val; break;
            case "sub.relsize": if (int.TryParse(val, out int rs)) RelFontSize = rs; break;
            case "sub.scale": if (int.TryParse(val, out int sc)) TextScale = Math.Clamp(sc, 10, 500); break;
            case "sub.bold": if (bool.TryParse(val, out bool b)) Bold = b; break;
            case "sub.color": if (uint.TryParse(val, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint fc)) FontColor = fc & 0xFFFFFF; break;
            case "sub.opacity": if (int.TryParse(val, out int op)) FontOpacity = Math.Clamp(op, 0, 255); break;
            case "sub.outline.thickness": if (int.TryParse(val, out int ot)) OutlineThickness = Math.Clamp(ot, 0, 50); break;
            case "sub.outline.color": if (uint.TryParse(val, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint oc)) OutlineColor = oc & 0xFFFFFF; break;
            case "sub.outline.opacity": if (int.TryParse(val, out int oo)) OutlineOpacity = Math.Clamp(oo, 0, 255); break;
            case "sub.shadow.enabled": if (bool.TryParse(val, out bool se)) ShadowEnabled = se; break;
            case "sub.shadow.color": if (uint.TryParse(val, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint sc2)) ShadowColor = sc2 & 0xFFFFFF; break;
            case "sub.shadow.opacity": if (int.TryParse(val, out int so)) ShadowOpacity = Math.Clamp(so, 0, 255); break;
            case "sub.bg.enabled": if (bool.TryParse(val, out bool be)) BackgroundEnabled = be; break;
            case "sub.bg.color": if (uint.TryParse(val, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint bc)) BackgroundColor = bc & 0xFFFFFF; break;
            case "sub.bg.opacity": if (int.TryParse(val, out int bo)) BackgroundOpacity = Math.Clamp(bo, 0, 255); break;
            case "sub.margin": if (int.TryParse(val, out int m)) MarginPx = Math.Clamp(m, -200, 400); break;
        }
    }

    public static Windows.UI.Color ToColor(uint rgb, byte alpha = 255) =>
        Windows.UI.Color.FromArgb(alpha, (byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));

    public static uint FromColor(Windows.UI.Color c) => ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;

    // Zero-dependency GDI32 enumeration of installed Windows font families
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LOGFONTW
    {
        public int lfHeight, lfWidth, lfEscapement, lfOrientation, lfWeight;
        public byte lfItalic, lfUnderline, lfStrikeOut, lfCharSet, lfOutPrecision, lfClipPrecision, lfQuality, lfPitchAndFamily;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string lfFaceName;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
    private delegate int EnumFontFamExProc(ref LOGFONTW lpelfe, IntPtr lpntme, uint fontType, IntPtr lParam);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern int EnumFontFamiliesExW(IntPtr hdc, ref LOGFONTW lpLogfont, EnumFontFamExProc lpProc, IntPtr lParam, uint dwFlags);
    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    public static List<string> GetInstalledFontFamilies()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IntPtr hdc = GetDC(IntPtr.Zero);
        if (hdc != IntPtr.Zero)
        {
            try
            {
                var lf = new LOGFONTW { lfCharSet = 1 }; // DEFAULT_CHARSET
                EnumFontFamiliesExW(hdc, ref lf, (ref LOGFONTW f, IntPtr _, uint _, IntPtr _) =>
                {
                    if (!string.IsNullOrWhiteSpace(f.lfFaceName) && !f.lfFaceName.StartsWith('@'))
                        names.Add(f.lfFaceName);
                    return 1;
                }, IntPtr.Zero, 0);
            }
            finally { ReleaseDC(IntPtr.Zero, hdc); }
        }
        if (names.Count == 0)
        {
            names.Add("Arial");
            names.Add("Segoe UI");
            names.Add("Calibri");
            names.Add("Consolas");
        }
        var sorted = new List<string>(names);
        sorted.Sort(StringComparer.OrdinalIgnoreCase);
        return sorted;
    }
}
