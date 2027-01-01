using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace VlcWinUI.Models;

public sealed class ContainerAudioInfo
{
    public int TrackIndex { get; init; } // 0-based order among audio tracks
    public string CodecId { get; init; } = "";
    public string Name { get; init; } = "";
    public int Channels { get; init; }
    public bool IsAtmos { get; init; }
}

public sealed class ContainerFormatInfo
{
    public string HdrLabel { get; set; } = "";      // e.g. "DOLBY VISION", "HDR10", "HLG", ""
    public string HdrSubLabel { get; set; } = "";   // e.g. "PROFILE 8.1 · HDR10", "BT.2020 · PQ", ""
    public bool IsDolbyVision { get; set; }
    public bool IsHdr => !string.IsNullOrEmpty(HdrLabel);
    public List<ContainerAudioInfo> AudioTracks { get; } = new();
}

/// <summary>
/// Fast, read-only container header inspector (MKV/WebM EBML + MP4/MOV/M4V ISOBMFF)
/// to detect HDR10 / HLG / Dolby Vision and Dolby Atmos / TrueHD / DTS-HD metadata
/// that LibVLC 3.0.24's public libvlc_media_track_t does not expose.
/// Reads only metadata boxes/elements (skips media data payloads).
/// </summary>
public static class MediaFormatInspector
{
    public static ContainerFormatInfo Inspect(string filePath)
    {
        var info = new ContainerFormatInfo();
        try
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return info;

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < 16) return info;

            byte[] head = new byte[12];
            if (ReadExact(fs, head, 0, 12) < 12) return info;
            fs.Position = 0;

            if (head[0] == 0x1A && head[1] == 0x45 && head[2] == 0xDF && head[3] == 0xA3)
                ParseMkv(fs, info);
            else if (head[4] == (byte)'f' && head[5] == (byte)'t' && head[6] == (byte)'y' && head[7] == (byte)'p')
                ParseMp4(fs, info);
        }
        catch
        {
            // Best-effort metadata inspection; never fail playback.
        }
        return info;
    }

    // ==================== AUDIO / HDR LABEL HELPERS ====================
    public static (string Title, string Detail) FormatAudioBadge(
        string vlcCodecFourCc,
        string? vlcDescription,
        uint vlcChannels,
        ContainerAudioInfo? container)
    {
        string codecId = (container?.CodecId ?? "").ToLowerInvariant();
        string fourCc = (vlcCodecFourCc ?? "").ToLowerInvariant().Trim();
        string desc = $"{vlcDescription} {container?.Name}".Trim();
        string descLower = desc.ToLowerInvariant();
        bool hasAtmos = (container?.IsAtmos == true) || descLower.Contains("atmos");

        string title;
        if (hasAtmos && (codecId.Contains("truehd") || codecId.Contains("eac3") || codecId.Contains("mlp")
                         || fourCc is "mlpa" or "trhd" or "mlp" or "ec-3" or "eac3"))
        {
            title = "DOLBY ATMOS";
        }
        else if (codecId.Contains("truehd") || codecId.Contains("mlp") || fourCc is "mlpa" or "trhd" or "mlp")
        {
            title = "DOLBY TRUEHD";
        }
        else if (codecId.Contains("eac3") || fourCc is "ec-3" or "eac3")
        {
            title = "DOLBY DIGITAL+";
        }
        else if (codecId.Contains("ac3") || fourCc is "ac-3" or "a52" or "ac3")
        {
            title = "DOLBY DIGITAL";
        }
        else if (codecId.Contains("dts") || fourCc.StartsWith("dts"))
        {
            if (descLower.Contains("dts:x") || descLower.Contains("dtsx"))
                title = "DTS:X";
            else if (fourCc is "dtsl" || descLower.Contains("dts-hd ma") || descLower.Contains("master audio"))
                title = "DTS-HD MA";
            else if (fourCc is "dtsh" || descLower.Contains("dts-hd") || descLower.Contains("hra"))
                title = "DTS-HD";
            else
                title = "DTS";
        }
        else if (codecId.Contains("flac") || fourCc is "flac")
            title = "FLAC";
        else if (codecId.Contains("alac") || fourCc is "alac")
            title = "ALAC";
        else if (codecId.Contains("opus") || fourCc is "opus")
            title = "OPUS";
        else if (codecId.Contains("aac") || fourCc is "mp4a" or "aac")
            title = "AAC";
        else if (codecId.Contains("mpeg/l3") || fourCc is "mp3" or "mpga")
            title = "MP3";
        else if (codecId.Contains("vorbis") || fourCc is "vorb")
            title = "VORBIS";
        else if (codecId.Contains("pcm") || fourCc.Contains("pcm") || fourCc is "s16l" or "s24l" or "s32l" or "f32l" or "s16b" or "s24b")
            title = "PCM";
        else if (!string.IsNullOrWhiteSpace(fourCc))
            title = fourCc.ToUpperInvariant();
        else
            title = "AUDIO";

        uint ch = vlcChannels > 0 ? vlcChannels : (uint)(container?.Channels ?? 0);
        string detail = ch switch
        {
            0 => "",
            1 => "1.0",
            2 => "2.0",
            6 => "5.1",
            8 => "7.1",
            _ => $"{ch}CH"
        };
        return (title, detail);
    }

    private static void ApplyDolbyVision(ContainerFormatInfo info, int profile, bool hasHdr10Fallback, bool hasHlgFallback)
    {
        info.IsDolbyVision = true;
        info.HdrLabel = "DOLBY VISION";
        if (profile > 0)
        {
            info.HdrSubLabel = profile switch
            {
                5 => "PROFILE 5 · IPTPQc2",
                7 => "PROFILE 7 · HDR10 BASE",
                8 when hasHlgFallback => "PROFILE 8.4 · HLG BASE",
                8 => "PROFILE 8.1 · HDR10 BASE",
                _ => hasHdr10Fallback ? $"PROFILE {profile} · HDR10" : $"PROFILE {profile}"
            };
        }
        else
        {
            info.HdrSubLabel = hasHdr10Fallback ? "HDR10 BASE" : "";
        }
    }

    private static void ApplyColorTransfer(ContainerFormatInfo info, int transfer, int primaries, bool hasMastering)
    {
        if (info.IsDolbyVision)
        {
            if (transfer == 16 && info.HdrSubLabel == "") info.HdrSubLabel = "HDR10 BASE";
            else if (transfer == 18 && info.HdrSubLabel == "") info.HdrSubLabel = "HLG BASE";
            return;
        }
        if (transfer == 16) // SMPTE ST 2084 (PQ)
        {
            info.HdrLabel = (hasMastering || primaries == 9) ? "HDR10" : "HDR";
            info.HdrSubLabel = primaries == 9 ? "BT.2020 · PQ" : "PQ";
        }
        else if (transfer == 18) // ARIB STD-B67 (HLG)
        {
            info.HdrLabel = "HLG";
            info.HdrSubLabel = primaries == 9 ? "BT.2020 · HLG" : "HDR";
        }
    }

    // ==================== MKV / WEBM (EBML) PARSER ====================
    private static void ParseMkv(FileStream fs, ContainerFormatInfo info)
    {
        long len = fs.Length;
        // Skip EBML header
        if (!ReadEbmlId(fs, len, out ulong id) || !ReadEbmlSize(fs, len, out long size, out _)) return;
        if (id == 0x1A45DFA3 && size >= 0) fs.Position = Math.Min(len, fs.Position + size);

        // Expect Segment (0x18538067)
        if (!ReadEbmlId(fs, len, out id) || id != 0x18538067) return;
        if (!ReadEbmlSize(fs, len, out long segSize, out bool segUnknown)) return;
        long segDataStart = fs.Position;
        long segEnd = segUnknown || segSize < 0 ? len : Math.Min(len, segDataStart + segSize);

        long tracksSeekPos = -1;
        int scannedTop = 0;

        while (fs.Position < segEnd && scannedTop++ < 64)
        {
            if (!ReadEbmlId(fs, segEnd, out ulong elId) || !ReadEbmlSize(fs, segEnd, out long elSize, out bool elUnknown))
                break;
            long elStart = fs.Position;
            long elEnd = elUnknown || elSize < 0 ? segEnd : Math.Min(segEnd, elStart + elSize);

            if (elId == 0x1654AE6B) // Tracks
            {
                ParseMkvTracks(fs, elEnd, info);
                return;
            }
            if (elId == 0x114D9B74) // SeekHead
            {
                tracksSeekPos = FindMkvTracksInSeekHead(fs, elEnd, segDataStart);
            }
            else if (elId == 0x1F43B675) // Cluster — don't scan video frames
            {
                if (tracksSeekPos > segDataStart && tracksSeekPos < segEnd)
                {
                    fs.Position = tracksSeekPos;
                    if (ReadEbmlId(fs, segEnd, out ulong tid) && tid == 0x1654AE6B
                        && ReadEbmlSize(fs, segEnd, out long tSize, out bool tUnk))
                    {
                        long tEnd = tUnk || tSize < 0 ? segEnd : Math.Min(segEnd, fs.Position + tSize);
                        ParseMkvTracks(fs, tEnd, info);
                    }
                }
                return;
            }

            if (elUnknown || elSize < 0) break;
            fs.Position = elEnd;
        }
    }

    private static long FindMkvTracksInSeekHead(FileStream fs, long end, long segDataStart)
    {
        while (fs.Position < end)
        {
            if (!ReadEbmlId(fs, end, out ulong id) || !ReadEbmlSize(fs, end, out long size, out _)) break;
            long entryEnd = Math.Min(end, fs.Position + Math.Max(0, size));
            if (id == 0x4DBB) // Seek
            {
                ulong seekId = 0;
                long seekPos = -1;
                while (fs.Position < entryEnd)
                {
                    if (!ReadEbmlId(fs, entryEnd, out ulong sid) || !ReadEbmlSize(fs, entryEnd, out long ssz, out _)) break;
                    long sEnd = Math.Min(entryEnd, fs.Position + Math.Max(0, ssz));
                    if (sid == 0x53AB) seekId = ReadUIntBe(fs, (int)Math.Min(8, sEnd - fs.Position));
                    else if (sid == 0x53AC) seekPos = (long)ReadUIntBe(fs, (int)Math.Min(8, sEnd - fs.Position));
                    fs.Position = sEnd;
                }
                if (seekId == 0x1654AE6B && seekPos >= 0)
                    return segDataStart + seekPos;
            }
            fs.Position = entryEnd;
        }
        return -1;
    }

    private static void ParseMkvTracks(FileStream fs, long end, ContainerFormatInfo info)
    {
        int audioIdx = 0;
        while (fs.Position < end)
        {
            if (!ReadEbmlId(fs, end, out ulong id) || !ReadEbmlSize(fs, end, out long size, out _)) break;
            long entryEnd = Math.Min(end, fs.Position + Math.Max(0, size));
            if (id == 0xAE) // TrackEntry
            {
                ulong trackType = 0;
                string codecId = "";
                string name = "";
                int channels = 0;
                int transfer = 0, primaries = 0;
                bool hasMastering = false;
                bool hasDovi = false;
                int doviProfile = 0;
                byte[]? codecPrivate = null;

                while (fs.Position < entryEnd)
                {
                    if (!ReadEbmlId(fs, entryEnd, out ulong fid) || !ReadEbmlSize(fs, entryEnd, out long fsz, out _)) break;
                    long fEnd = Math.Min(entryEnd, fs.Position + Math.Max(0, fsz));

                    if (fid == 0x83) trackType = ReadUIntBe(fs, (int)Math.Min(8, fEnd - fs.Position));
                    else if (fid == 0x86) codecId = ReadUtf8(fs, (int)Math.Min(128, fEnd - fs.Position));
                    else if (fid == 0x536E) name = ReadUtf8(fs, (int)Math.Min(256, fEnd - fs.Position));
                    else if (fid == 0x63A2 && fEnd > fs.Position && fEnd - fs.Position <= 8192)
                    {
                        codecPrivate = new byte[fEnd - fs.Position];
                        ReadExact(fs, codecPrivate, 0, codecPrivate.Length);
                    }
                    else if (fid == 0xE0) // Video
                    {
                        while (fs.Position < fEnd)
                        {
                            if (!ReadEbmlId(fs, fEnd, out ulong vid) || !ReadEbmlSize(fs, fEnd, out long vsz, out _)) break;
                            long vEnd = Math.Min(fEnd, fs.Position + Math.Max(0, vsz));
                            if (vid == 0x55B0) // Colour
                            {
                                while (fs.Position < vEnd)
                                {
                                    if (!ReadEbmlId(fs, vEnd, out ulong cid) || !ReadEbmlSize(fs, vEnd, out long csz, out _)) break;
                                    long cEnd = Math.Min(vEnd, fs.Position + Math.Max(0, csz));
                                    if (cid == 0x55BA) transfer = (int)ReadUIntBe(fs, (int)Math.Min(4, cEnd - fs.Position));
                                    else if (cid == 0x55BB) primaries = (int)ReadUIntBe(fs, (int)Math.Min(4, cEnd - fs.Position));
                                    else if (cid == 0x55D0 || cid == 0x55BC) hasMastering = true;
                                    fs.Position = cEnd;
                                }
                            }
                            fs.Position = vEnd;
                        }
                    }
                    else if (fid == 0x41E4) // BlockAdditionMapping (Dolby Vision dvcC/dvvC)
                    {
                        ulong addIdType = 0;
                        byte[]? extra = null;
                        while (fs.Position < fEnd)
                        {
                            if (!ReadEbmlId(fs, fEnd, out ulong bid) || !ReadEbmlSize(fs, fEnd, out long bsz, out _)) break;
                            long bEnd = Math.Min(fEnd, fs.Position + Math.Max(0, bsz));
                            if (bid == 0x41E7) addIdType = ReadUIntBe(fs, (int)Math.Min(8, bEnd - fs.Position));
                            else if (bid == 0x41ED && bEnd - fs.Position >= 3 && bEnd - fs.Position <= 128)
                            {
                                extra = new byte[bEnd - fs.Position];
                                ReadExact(fs, extra, 0, extra.Length);
                            }
                            fs.Position = bEnd;
                        }
                        if (addIdType is 0x64766343 or 0x64767643) // 'dvcC' or 'dvvC'
                        {
                            hasDovi = true;
                            if (extra != null && extra.Length >= 3)
                                doviProfile = (extra[2] >> 1) & 0x7F;
                        }
                    }
                    else if (fid == 0xE1) // Audio
                    {
                        while (fs.Position < fEnd)
                        {
                            if (!ReadEbmlId(fs, fEnd, out ulong aid) || !ReadEbmlSize(fs, fEnd, out long asz, out _)) break;
                            long aEnd = Math.Min(fEnd, fs.Position + Math.Max(0, asz));
                            if (aid == 0x9F) channels = (int)ReadUIntBe(fs, (int)Math.Min(4, aEnd - fs.Position));
                            fs.Position = aEnd;
                        }
                    }
                    fs.Position = fEnd;
                }

                if (trackType == 1) // Video
                {
                    if ((transfer == 0 || primaries == 0) && codecPrivate != null)
                    {
                        if (codecId.Contains("HEVC", StringComparison.OrdinalIgnoreCase)
                            && TryReadHevcVuiColour(codecPrivate, out int vp, out int vt))
                        {
                            if (primaries == 0) primaries = vp;
                            if (transfer == 0) transfer = vt;
                        }
                        else if (codecId.Contains("AV1", StringComparison.OrdinalIgnoreCase)
                                 && TryReadAv1Colour(codecPrivate, out int ap, out int at))
                        {
                            if (primaries == 0) primaries = ap;
                            if (transfer == 0) transfer = at;
                        }
                    }

                    if (hasDovi)
                        ApplyDolbyVision(info, doviProfile, transfer == 16 || hasMastering, transfer == 18);
                    else if (transfer == 16 || transfer == 18)
                        ApplyColorTransfer(info, transfer, primaries, hasMastering);
                }
                else if (trackType == 2) // Audio
                {
                    info.AudioTracks.Add(new ContainerAudioInfo
                    {
                        TrackIndex = audioIdx++,
                        CodecId = codecId,
                        Name = name,
                        Channels = channels,
                        IsAtmos = name.Contains("atmos", StringComparison.OrdinalIgnoreCase)
                    });
                }
            }
            fs.Position = entryEnd;
        }
    }

    private static bool ReadEbmlId(FileStream fs, long limit, out ulong id)
    {
        id = 0;
        if (fs.Position >= limit) return false;
        int b0 = fs.ReadByte();
        if (b0 < 0) return false;
        int len = LeadingZeroMaskLength((byte)b0);
        if (len == 0 || fs.Position + (len - 1) > limit) return false;
        id = (ulong)b0;
        for (int i = 1; i < len; i++)
        {
            int bi = fs.ReadByte();
            if (bi < 0) return false;
            id = (id << 8) | (uint)bi;
        }
        return true;
    }

    private static bool ReadEbmlSize(FileStream fs, long limit, out long size, out bool unknown)
    {
        size = -1;
        unknown = false;
        if (fs.Position >= limit) return false;
        int b0 = fs.ReadByte();
        if (b0 < 0) return false;
        int len = LeadingZeroMaskLength((byte)b0);
        if (len == 0 || fs.Position + (len - 1) > limit) return false;
        ulong mask = (1UL << (8 - len)) - 1UL;
        ulong val = (ulong)b0 & mask;
        ulong allOnes = mask;
        for (int i = 1; i < len; i++)
        {
            int bi = fs.ReadByte();
            if (bi < 0) return false;
            val = (val << 8) | (uint)bi;
            allOnes = (allOnes << 8) | 0xFFUL;
        }
        if (val == allOnes) { unknown = true; return true; }
        size = val > long.MaxValue ? long.MaxValue : (long)val;
        return true;
    }

    private static int LeadingZeroMaskLength(byte b)
    {
        for (int i = 0; i < 8; i++)
            if ((b & (0x80 >> i)) != 0) return i + 1;
        return 0;
    }

    // ==================== MP4 / MOV / M4V (ISOBMFF) PARSER ====================
    private static void ParseMp4(FileStream fs, ContainerFormatInfo info)
    {
        long len = fs.Length;
        int audioIdx = 0;
        while (fs.Position + 8 <= len)
        {
            if (!ReadBoxHeader(fs, len, out string type, out long bodyStart, out long boxEnd)) break;
            if (type == "moov")
            {
                ParseMp4Container(fs, boxEnd, info, ref audioIdx);
                return;
            }
            if (boxEnd < bodyStart) break;
            fs.Position = boxEnd;
        }
    }

    private static void ParseMp4Container(FileStream fs, long end, ContainerFormatInfo info, ref int audioIdx)
    {
        while (fs.Position + 8 <= end)
        {
            if (!ReadBoxHeader(fs, end, out string type, out long bodyStart, out long boxEnd)) break;
            if (type is "trak" or "mdia" or "minf" or "stbl")
            {
                ParseMp4Container(fs, boxEnd, info, ref audioIdx);
            }
            else if (type == "stsd")
            {
                ParseMp4Stsd(fs, bodyStart, boxEnd, info, ref audioIdx);
            }
            if (boxEnd < fs.Position && boxEnd < bodyStart) break;
            fs.Position = boxEnd;
        }
    }

    private static void ParseMp4Stsd(FileStream fs, long bodyStart, long boxEnd, ContainerFormatInfo info, ref int audioIdx)
    {
        if (bodyStart + 8 > boxEnd) return;
        fs.Position = bodyStart + 4; // version/flags
        uint count = (uint)ReadUIntBe(fs, 4);
        for (uint i = 0; i < count && fs.Position + 8 <= boxEnd; i++)
        {
            if (!ReadBoxHeader(fs, boxEnd, out string codec, out long entryBody, out long entryEnd)) break;
            if (codec is "avc1" or "avc3" or "hvc1" or "hev1" or "av01" or "vp09" or "dvhe" or "dvh1" or "dvav" or "dva1" or "dav1")
            {
                if (entryBody + 78 <= entryEnd)
                {
                    fs.Position = entryBody + 78; // skip VisualSampleEntry fixed fields
                    bool hasDovi = codec is "dvhe" or "dvh1" or "dvav" or "dva1" or "dav1";
                    int doviProfile = 0;
                    int transfer = 0, primaries = 0;
                    bool hasMastering = false;

                    while (fs.Position + 8 <= entryEnd)
                    {
                        if (!ReadBoxHeader(fs, entryEnd, out string subType, out long sBody, out long sEnd)) break;
                        if (subType == "colr" && sBody + 10 <= sEnd)
                        {
                            string colrType = ReadUtf8(fs, 4);
                            if (colrType is "nclx" or "nclc")
                            {
                                primaries = (int)ReadUIntBe(fs, 2);
                                transfer = (int)ReadUIntBe(fs, 2);
                            }
                        }
                        else if (subType is "dvcC" or "dvvC" && sBody + 3 <= sEnd)
                        {
                            hasDovi = true;
                            byte[] hdr = new byte[3];
                            if (ReadExact(fs, hdr, 0, 3) == 3)
                                doviProfile = (hdr[2] >> 1) & 0x7F;
                        }
                        else if (subType is "mdcv" or "clli")
                        {
                            hasMastering = true;
                        }
                        else if (subType == "hvcC" && (transfer == 0 || primaries == 0) && sEnd > sBody && sEnd - sBody <= 8192)
                        {
                            byte[] hvcc = new byte[sEnd - sBody];
                            if (ReadExact(fs, hvcc, 0, hvcc.Length) == hvcc.Length
                                && TryReadHevcVuiColour(hvcc, out int vp, out int vt))
                            {
                                if (primaries == 0) primaries = vp;
                                if (transfer == 0) transfer = vt;
                            }
                        }
                        else if (subType == "av1C" && (transfer == 0 || primaries == 0) && sEnd > sBody && sEnd - sBody <= 8192)
                        {
                            byte[] av1c = new byte[sEnd - sBody];
                            if (ReadExact(fs, av1c, 0, av1c.Length) == av1c.Length
                                && TryReadAv1Colour(av1c, out int ap, out int at))
                            {
                                if (primaries == 0) primaries = ap;
                                if (transfer == 0) transfer = at;
                            }
                        }
                        if (sEnd < sBody) break;
                        fs.Position = sEnd;
                    }

                    if (hasDovi)
                        ApplyDolbyVision(info, doviProfile, transfer == 16 || hasMastering, transfer == 18);
                    else if (transfer == 16 || transfer == 18)
                        ApplyColorTransfer(info, transfer, primaries, hasMastering);
                }
            }
            else if (codec is "ec-3" or "ac-3" or "mlpa" or "dtsc" or "dtsh" or "dtsl" or "dtse" or "fLaC" or "Opus" or "mp4a" or "alac")
            {
                int channels = 0;
                bool isAtmos = false;
                if (entryBody + 28 <= entryEnd)
                {
                    fs.Position = entryBody + 16; // channelcount at offset 16 (version 0 AudioSampleEntry)
                    channels = (int)ReadUIntBe(fs, 2);
                    fs.Position = entryBody + 28;
                    while (fs.Position + 8 <= entryEnd)
                    {
                        if (!ReadBoxHeader(fs, entryEnd, out string subType, out long sBody, out long sEnd)) break;
                        if (subType == "dec3" && sEnd - sBody >= 6)
                        {
                            // EC3SpecificBox: if remaining bytes carry flag_ec3_extension_type_a (JOC/Atmos)
                            byte[] dec3 = new byte[Math.Min(64, sEnd - sBody)];
                            int got = ReadExact(fs, dec3, 0, dec3.Length);
                            if (got >= 5)
                            {
                                int numIndSub = dec3[2] & 0x07;
                                int pos = 3;
                                for (int s = 0; s <= numIndSub && pos + 2 < got; s++)
                                {
                                    int numDepSub = (dec3[pos + 2] >> 1) & 0x0F;
                                    pos += (numDepSub > 0) ? 4 : 3;
                                }
                                if (pos + 2 <= got && (dec3[pos] & 0x01) == 1 && dec3[pos + 1] > 0)
                                    isAtmos = true;
                            }
                        }
                        if (sEnd < sBody) break;
                        fs.Position = sEnd;
                    }
                }
                info.AudioTracks.Add(new ContainerAudioInfo
                {
                    TrackIndex = audioIdx++,
                    CodecId = codec,
                    Channels = channels,
                    IsAtmos = isAtmos
                });
            }
            if (entryEnd < entryBody) break;
            fs.Position = entryEnd;
        }
    }

    private static bool ReadBoxHeader(FileStream fs, long limit, out string type, out long bodyStart, out long boxEnd)
    {
        type = "";
        bodyStart = 0;
        boxEnd = 0;
        long start = fs.Position;
        if (start + 8 > limit) return false;
        byte[] hdr = new byte[8];
        if (ReadExact(fs, hdr, 0, 8) < 8) return false;
        uint sz32 = ((uint)hdr[0] << 24) | ((uint)hdr[1] << 16) | ((uint)hdr[2] << 8) | hdr[3];
        type = Encoding.ASCII.GetString(hdr, 4, 4);
        long size = sz32;
        bodyStart = start + 8;
        if (sz32 == 1)
        {
            if (start + 16 > limit) return false;
            size = (long)ReadUIntBe(fs, 8);
            bodyStart = start + 16;
        }
        else if (sz32 == 0)
        {
            boxEnd = limit;
            return true;
        }
        if (size < (bodyStart - start)) return false;
        boxEnd = Math.Min(limit, start + size);
        return true;
    }

    private static ulong ReadUIntBe(FileStream fs, int bytes)
    {
        ulong val = 0;
        for (int i = 0; i < bytes; i++)
        {
            int b = fs.ReadByte();
            if (b < 0) break;
            val = (val << 8) | (uint)b;
        }
        return val;
    }

    private static string ReadUtf8(FileStream fs, int maxBytes)
    {
        if (maxBytes <= 0) return "";
        byte[] buf = new byte[maxBytes];
        int got = ReadExact(fs, buf, 0, maxBytes);
        return Encoding.UTF8.GetString(buf, 0, got).TrimEnd('\0');
    }

    private static int ReadExact(FileStream fs, byte[] buf, int offset, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = fs.Read(buf, offset + total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    // ==================== HEVC (hvcC) & AV1 (av1C) COLOUR VUI FALLBACK ====================
    private static bool TryReadHevcVuiColour(byte[] hvcc, out int primaries, out int transfer)
    {
        primaries = 0;
        transfer = 0;
        if (hvcc.Length < 23) return false;
        int numArrays = hvcc[22];
        int pos = 23;
        for (int a = 0; a < numArrays && pos + 3 <= hvcc.Length; a++)
        {
            int nalType = hvcc[pos] & 0x3F;
            int numNalus = (hvcc[pos + 1] << 8) | hvcc[pos + 2];
            pos += 3;
            for (int n = 0; n < numNalus && pos + 2 <= hvcc.Length; n++)
            {
                int nalLen = (hvcc[pos] << 8) | hvcc[pos + 1];
                pos += 2;
                if (pos + nalLen > hvcc.Length) return false;
                if (nalType == 33 && nalLen > 2) // SPS
                {
                    byte[] rbsp = StripEmulationPrevention(hvcc, pos + 2, nalLen - 2);
                    if (ParseHevcSpsVuiColour(rbsp, out primaries, out transfer))
                        return true;
                }
                pos += nalLen;
            }
        }
        return false;
    }

    private static byte[] StripEmulationPrevention(byte[] src, int offset, int length)
    {
        var dst = new List<byte>(length);
        int zeros = 0;
        for (int i = 0; i < length; i++)
        {
            byte b = src[offset + i];
            if (zeros >= 2 && b == 0x03) { zeros = 0; continue; }
            dst.Add(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return dst.ToArray();
    }

    private sealed class BitReader
    {
        private readonly byte[] _data;
        private int _bitPos;
        public BitReader(byte[] data) { _data = data; }
        public int BitsLeft => (_data.Length * 8) - _bitPos;
        public uint ReadBits(int count)
        {
            uint val = 0;
            for (int i = 0; i < count; i++)
            {
                if (_bitPos >= _data.Length * 8) return val;
                val = (val << 1) | (uint)((_data[_bitPos >> 3] >> (7 - (_bitPos & 7))) & 1);
                _bitPos++;
            }
            return val;
        }
        public bool ReadBit() => ReadBits(1) != 0;
        public void SkipBits(int count) => _bitPos = Math.Min(_data.Length * 8, _bitPos + count);
        public uint ReadUE()
        {
            int zeros = 0;
            while (_bitPos < _data.Length * 8 && !ReadBit())
            {
                zeros++;
                if (zeros > 31) return 0;
            }
            if (zeros == 0) return 0;
            return ((1U << zeros) - 1U) + ReadBits(zeros);
        }
        public int ReadSE()
        {
            uint ue = ReadUE();
            int sign = (ue & 1) != 0 ? 1 : -1;
            return sign * (int)((ue + 1) >> 1);
        }
    }

    private static bool ParseHevcSpsVuiColour(byte[] rbsp, out int primaries, out int transfer)
    {
        primaries = 0;
        transfer = 0;
        var br = new BitReader(rbsp);
        br.SkipBits(4); // sps_video_parameter_set_id
        int maxSubLayersMinus1 = (int)br.ReadBits(3);
        br.SkipBits(1); // sps_temporal_id_nesting_flag

        // profile_tier_level(1, maxSubLayersMinus1)
        br.SkipBits(2 + 1 + 5 + 32 + 4 + 44 + 8);
        bool[] subProfilePresent = new bool[maxSubLayersMinus1];
        bool[] subLevelPresent = new bool[maxSubLayersMinus1];
        for (int i = 0; i < maxSubLayersMinus1; i++)
        {
            subProfilePresent[i] = br.ReadBit();
            subLevelPresent[i] = br.ReadBit();
        }
        if (maxSubLayersMinus1 > 0)
            br.SkipBits(2 * (8 - maxSubLayersMinus1));
        for (int i = 0; i < maxSubLayersMinus1; i++)
        {
            if (subProfilePresent[i]) br.SkipBits(88);
            if (subLevelPresent[i]) br.SkipBits(8);
        }

        br.ReadUE(); // sps_seq_parameter_set_id
        uint chromaFormatIdc = br.ReadUE();
        if (chromaFormatIdc == 3) br.SkipBits(1); // separate_colour_plane_flag
        br.ReadUE(); // pic_width_in_luma_samples
        br.ReadUE(); // pic_height_in_luma_samples
        if (br.ReadBit()) // conformance_window_flag
        {
            br.ReadUE(); br.ReadUE(); br.ReadUE(); br.ReadUE();
        }
        br.ReadUE(); // bit_depth_luma_minus8
        br.ReadUE(); // bit_depth_chroma_minus8
        int log2MaxPocLsbMinus4 = (int)br.ReadUE();
        bool subLayerOrdering = br.ReadBit();
        for (int i = subLayerOrdering ? 0 : maxSubLayersMinus1; i <= maxSubLayersMinus1; i++)
        {
            br.ReadUE(); br.ReadUE(); br.ReadUE();
        }
        for (int i = 0; i < 6; i++) br.ReadUE(); // coding/transform block sizes & depths

        if (br.ReadBit() && br.ReadBit()) // scaling_list_enabled && sps_scaling_list_data_present
            SkipHevcScalingListData(br);

        br.SkipBits(2); // amp_enabled_flag, sample_adaptive_offset_enabled_flag
        if (br.ReadBit()) // pcm_enabled_flag
        {
            br.SkipBits(8);
            br.ReadUE(); br.ReadUE();
            br.SkipBits(1);
        }

        int numStRps = (int)br.ReadUE();
        if (numStRps > 64) return false;
        int[] numPics = new int[numStRps];
        for (int i = 0; i < numStRps; i++)
            SkipHevcShortTermRps(br, i, numStRps, numPics);

        if (br.ReadBit()) // long_term_ref_pics_present_flag
        {
            int numLt = (int)br.ReadUE();
            if (numLt > 32) return false;
            int pocBits = log2MaxPocLsbMinus4 + 4;
            br.SkipBits(numLt * (pocBits + 1));
        }

        br.SkipBits(2); // sps_temporal_mvp_enabled_flag, strong_intra_smoothing_enabled_flag
        if (!br.ReadBit()) return false; // vui_parameters_present_flag

        // vui_parameters()
        if (br.ReadBit()) // aspect_ratio_info_present_flag
        {
            if (br.ReadBits(8) == 255) br.SkipBits(32); // Extended_SAR
        }
        if (br.ReadBit()) br.SkipBits(1); // overscan_info_present_flag
        if (!br.ReadBit()) return false; // video_signal_type_present_flag
        br.SkipBits(4); // video_format(3) + video_full_range_flag(1)
        if (!br.ReadBit()) return false; // colour_description_present_flag

        if (br.BitsLeft < 24) return false;
        primaries = (int)br.ReadBits(8);
        transfer = (int)br.ReadBits(8);
        br.SkipBits(8); // matrix_coeffs
        return true;
    }

    private static void SkipHevcScalingListData(BitReader br)
    {
        for (int sizeId = 0; sizeId < 4; sizeId++)
        {
            int step = sizeId == 3 ? 3 : 1;
            for (int matrixId = 0; matrixId < 6; matrixId += step)
            {
                if (!br.ReadBit())
                {
                    br.ReadUE();
                }
                else
                {
                    int coefNum = Math.Min(64, 1 << (4 + (sizeId << 1)));
                    if (sizeId > 1) br.ReadSE();
                    for (int k = 0; k < coefNum; k++) br.ReadSE();
                }
            }
        }
    }

    private static void SkipHevcShortTermRps(BitReader br, int stRpsIdx, int numStRps, int[] numPics)
    {
        bool interPredict = stRpsIdx != 0 && br.ReadBit();
        if (interPredict)
        {
            int refIdx = stRpsIdx - 1;
            if (stRpsIdx == numStRps)
                refIdx = stRpsIdx - (int)(br.ReadUE() + 1);
            br.SkipBits(1); // delta_rps_sign
            br.ReadUE();    // abs_delta_rps_minus1
            if (refIdx < 0 || refIdx >= stRpsIdx) return;
            int cnt = 0;
            for (int j = 0; j <= numPics[refIdx]; j++)
            {
                bool used = br.ReadBit();
                bool useDelta = used || br.ReadBit();
                if (useDelta) cnt++;
            }
            numPics[stRpsIdx] = cnt;
        }
        else
        {
            int numNeg = (int)br.ReadUE();
            int numPos = (int)br.ReadUE();
            if (numNeg > 32 || numPos > 32) return;
            for (int i = 0; i < numNeg; i++) { br.ReadUE(); br.SkipBits(1); }
            for (int i = 0; i < numPos; i++) { br.ReadUE(); br.SkipBits(1); }
            numPics[stRpsIdx] = numNeg + numPos;
        }
    }

    private static bool TryReadAv1Colour(byte[] av1c, out int primaries, out int transfer)
    {
        primaries = 0;
        transfer = 0;
        // av1C has 4-byte config header followed by configOBUs
        if (av1c.Length < 8) return false;
        int pos = 4;
        while (pos < av1c.Length)
        {
            byte obuHdr = av1c[pos++];
            int obuType = (obuHdr >> 3) & 0x0F;
            bool hasExt = (obuHdr & 0x04) != 0;
            bool hasSize = (obuHdr & 0x02) != 0;
            if (hasExt) { if (pos >= av1c.Length) return false; pos++; }
            int obuSize = av1c.Length - pos;
            if (hasSize)
            {
                obuSize = 0;
                for (int shift = 0; shift < 35 && pos < av1c.Length; shift += 7)
                {
                    byte b = av1c[pos++];
                    obuSize |= (b & 0x7F) << shift;
                    if ((b & 0x80) == 0) break;
                }
            }
            if (obuSize <= 0 || pos + obuSize > av1c.Length) return false;
            if (obuType == 1) // OBU_SEQUENCE_HEADER
            {
                var buf = new byte[obuSize];
                Buffer.BlockCopy(av1c, pos, buf, 0, obuSize);
                return ParseAv1SequenceHeaderColour(buf, out primaries, out transfer);
            }
            pos += obuSize;
        }
        return false;
    }

    private static bool ParseAv1SequenceHeaderColour(byte[] obu, out int primaries, out int transfer)
    {
        primaries = 0;
        transfer = 0;
        var br = new BitReader(obu);
        int seqProfile = (int)br.ReadBits(3);
        br.SkipBits(1); // still_picture
        bool reducedStill = br.ReadBit();
        if (!reducedStill)
        {
            bool timingInfo = br.ReadBit();
            bool decoderModel = false;
            if (timingInfo)
            {
                br.SkipBits(64); // num_units_in_display_tick + time_scale
                if (br.ReadBit()) // equal_picture_interval
                    SkipAv1Uvlc(br);
                decoderModel = br.ReadBit();
                if (decoderModel)
                    return false; // rare in av1C; avoid misaligned skip
            }
            bool initialDelay = br.ReadBit();
            int opPtsCnt = (int)br.ReadBits(5) + 1;
            for (int i = 0; i < opPtsCnt; i++)
            {
                br.SkipBits(12); // operating_point_idc
                uint seqLevel = br.ReadBits(5);
                if (seqLevel > 7) br.SkipBits(1); // seq_tier
                if (initialDelay && br.ReadBit()) return false;
            }
        }
        int fwBits = (int)br.ReadBits(4) + 1;
        int fhBits = (int)br.ReadBits(4) + 1;
        br.SkipBits(fwBits + fhBits);
        if (!reducedStill && br.ReadBit()) // frame_id_numbers_present_flag
            br.SkipBits(4 + 3);
        br.SkipBits(3); // use_128x128_superblock, enable_filter_intra, enable_intra_edge_filter
        if (!reducedStill)
        {
            br.SkipBits(4); // interintra, masked_compound, warped_motion, dual_filter
            bool enableOrderHint = br.ReadBit();
            if (enableOrderHint) br.SkipBits(2); // jnt_comp, ref_frame_mvs
            bool chooseScreen = br.ReadBit();
            int forceScreen = chooseScreen ? 2 : (br.ReadBit() ? 1 : 0);
            if (forceScreen > 0 && !br.ReadBit()) br.SkipBits(1); // seq_choose_integer_mv / seq_force_integer_mv
            if (enableOrderHint) br.SkipBits(3); // order_hint_bits_minus_1
        }
        br.SkipBits(3); // enable_superres, enable_cdef, enable_restoration
        // color_config()
        bool highBitdepth = br.ReadBit();
        if (seqProfile == 2 && highBitdepth) br.SkipBits(1); // twelve_bit
        if (seqProfile != 1) br.SkipBits(1); // mono_chrome
        if (!br.ReadBit()) return false; // color_description_present_flag
        if (br.BitsLeft < 24) return false;
        primaries = (int)br.ReadBits(8);
        transfer = (int)br.ReadBits(8);
        br.SkipBits(8); // matrix_coefficients
        return true;
    }

    private static void SkipAv1Uvlc(BitReader br)
    {
        int zeros = 0;
        while (br.BitsLeft > 0 && !br.ReadBit()) { zeros++; if (zeros > 31) return; }
        if (zeros < 32) br.SkipBits(zeros);
    }
}

/// <summary>
/// Queries Windows CCD (DisplayConfigGetDeviceInfo) for whether the monitor
/// currently hosting a window has Windows HDR (Advanced Color) enabled.
/// </summary>
public static class DisplayHdrInfo
{
    private const uint QDC_ONLY_ACTIVE_PATHS = 0x00000002;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const int ERROR_SUCCESS = 0;
    private const uint DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME = 1;
    private const uint DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO = 9;
    private const uint ADVANCED_COLOR_ENABLED_MASK = 0x2;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RATIONAL { public uint Numerator; public uint Denominator; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_SOURCE_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_TARGET_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint outputTechnology;
        public uint rotation;
        public uint scaling;
        public RATIONAL refreshRate;
        public uint scanLineOrdering;
        [MarshalAs(UnmanagedType.Bool)] public bool targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_INFO
    {
        public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
        public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_DEVICE_INFO_HEADER
    {
        public uint type;
        public uint size;
        public LUID adapterId;
        public uint id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAYCONFIG_SOURCE_DEVICE_NAME
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string viewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        public uint value;
        public uint colorEncoding;
        public uint bitsPerColorChannel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] DISPLAYCONFIG_PATH_INFO[] pathArray, ref uint numModeInfoArrayElements, [Out] byte[] modeInfoArray, IntPtr currentTopologyId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DEVICE_NAME requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO requestPacket);

    public static bool? IsWindowMonitorHdrEnabled(IntPtr hwnd)
    {
        try
        {
            string? targetGdiName = null;
            if (hwnd != IntPtr.Zero)
            {
                IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                if (hMon != IntPtr.Zero)
                {
                    var mi = new MONITORINFOEX { cbSize = (uint)Marshal.SizeOf<MONITORINFOEX>() };
                    if (GetMonitorInfo(hMon, ref mi))
                        targetGdiName = mi.szDevice;
                }
            }

            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount) != ERROR_SUCCESS || pathCount == 0)
                return null;

            var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new byte[Math.Max(1u, modeCount) * 64];
            if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != ERROR_SUCCESS)
                return null;

            for (uint i = 0; i < pathCount; i++)
            {
                if (!string.IsNullOrEmpty(targetGdiName))
                {
                    var srcName = new DISPLAYCONFIG_SOURCE_DEVICE_NAME
                    {
                        header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                        {
                            type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                            size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                            adapterId = paths[i].sourceInfo.adapterId,
                            id = paths[i].sourceInfo.id
                        }
                    };
                    if (DisplayConfigGetDeviceInfo(ref srcName) != ERROR_SUCCESS)
                        continue;
                    if (!string.Equals(srcName.viewGdiDeviceName, targetGdiName, StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                var colorInfo = new DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO
                {
                    header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                    {
                        type = DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO,
                        size = (uint)Marshal.SizeOf<DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO>(),
                        adapterId = paths[i].targetInfo.adapterId,
                        id = paths[i].targetInfo.id
                    }
                };
                if (DisplayConfigGetDeviceInfo(ref colorInfo) == ERROR_SUCCESS)
                    return (colorInfo.value & ADVANCED_COLOR_ENABLED_MASK) != 0;
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Matches LibVLC d3d11_tonemap.cpp: requires NVIDIA GPU (VEN_10DE) and
    /// WDDM driver revision*10000 + build >= 154500 (NVIDIA driver 545.00+).
    /// </summary>
    public static (bool Supported, string Reason) DetectNvidiaTrueHdrSupport()
    {
        try
        {
            using var classKey = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (classKey == null)
                return (false, "NVIDIA GPU not detected");

            string? oldestNvVer = null;
            foreach (string subName in classKey.GetSubKeyNames())
            {
                if (subName.Length != 4 || !int.TryParse(subName, out _)) continue;
                using var adapter = classKey.OpenSubKey(subName);
                if (adapter == null) continue;
                string matchId = adapter.GetValue("MatchingDeviceId") as string ?? "";
                if (!matchId.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase)) continue;

                string ver = adapter.GetValue("DriverVersion") as string ?? "";
                string[] parts = ver.Split('.');
                if (parts.Length == 4 && int.TryParse(parts[2], out int rev) && int.TryParse(parts[3], out int build))
                {
                    if (rev * 10000 + build >= 154500)
                        return (true, $"NVIDIA driver {ver}");
                    oldestNvVer = ver;
                }
                else if (oldestNvVer == null)
                {
                    oldestNvVer = string.IsNullOrWhiteSpace(ver) ? "unknown" : ver;
                }
            }

            if (oldestNvVer != null)
                return (false, $"NVIDIA driver 545+ required — found {oldestNvVer}");
        }
        catch { }
        return (false, "NVIDIA GPU with driver 545+ not detected");
    }

    public readonly record struct VendorVsrStatus(bool Supported, string Detail);
    public readonly record struct SuperResolutionSupport(VendorVsrStatus Nvidia, VendorVsrStatus Intel, VendorVsrStatus Amd)
    {
        public bool AnySupported => Nvidia.Supported || Intel.Supported || Amd.Supported;
    }

    /// <summary>
    /// Detects vendor-specific Super Resolution availability matching LibVLC d3d11_scaler.cpp:
    /// - NVIDIA RTX VSR: VEN_10DE with WDDM rev*10000+build > 153000 (driver 530+)
    /// - Intel VSR: VEN_8086 (no driver pre-check available in VLC)
    /// - AMD AMF HQ Scaler: VEN_1002 with amfrt64.dll present in System32
    /// </summary>
    public static SuperResolutionSupport DetectSuperResolutionSupport()
    {
        var nv = new VendorVsrStatus(false, "NVIDIA GPU with driver 530+ not detected");
        var intel = new VendorVsrStatus(false, "Intel GPU not detected");
        var amd = new VendorVsrStatus(false, "AMD GPU with amfrt64.dll not detected");

        try
        {
            using var classKey = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (classKey == null)
                return new SuperResolutionSupport(nv, intel, amd);

            bool hasAmfRuntime = File.Exists(Path.Combine(Environment.SystemDirectory, "amfrt64.dll"));

            foreach (string subName in classKey.GetSubKeyNames())
            {
                if (subName.Length != 4 || !int.TryParse(subName, out _)) continue;
                using var adapter = classKey.OpenSubKey(subName);
                if (adapter == null) continue;
                string matchId = adapter.GetValue("MatchingDeviceId") as string ?? "";
                string desc = adapter.GetValue("DriverDesc") as string ?? "";
                string ver = adapter.GetValue("DriverVersion") as string ?? "";

                if (matchId.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase) && !nv.Supported)
                {
                    string[] parts = ver.Split('.');
                    if (parts.Length == 4 && int.TryParse(parts[2], out int rev) && int.TryParse(parts[3], out int build)
                        && rev * 10000 + build > 153000)
                    {
                        nv = new VendorVsrStatus(true, string.IsNullOrWhiteSpace(desc) ? $"NVIDIA driver {ver}" : desc);
                    }
                    else
                    {
                        string vText = string.IsNullOrWhiteSpace(ver) ? "unknown" : ver;
                        nv = new VendorVsrStatus(false, $"NVIDIA driver 530+ required — found {vText}");
                    }
                }
                else if (matchId.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase) && !intel.Supported)
                {
                    intel = new VendorVsrStatus(true, string.IsNullOrWhiteSpace(desc) ? "Intel GPU detected" : desc);
                }
                else if (matchId.Contains("VEN_1002", StringComparison.OrdinalIgnoreCase) && !amd.Supported)
                {
                    if (hasAmfRuntime)
                        amd = new VendorVsrStatus(true, string.IsNullOrWhiteSpace(desc) ? "AMD AMF ready" : desc);
                    else
                        amd = new VendorVsrStatus(false, "amfrt64.dll not found");
                }
            }
        }
        catch { }

        return new SuperResolutionSupport(nv, intel, amd);
    }
}
