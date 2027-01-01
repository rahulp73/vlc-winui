using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace VlcWinUI.Models;

public sealed class SubtitleSearchResult
{
    public int FileId { get; init; }
    public string Release { get; init; } = "";
    public string Language { get; init; } = "";
    public int Downloads { get; init; }
    public bool MovieHashMatch { get; init; }

    public override string ToString()
    {
        string tag = MovieHashMatch ? " [Hash Match]" : "";
        return $"[{Language}]{tag} {Release}  ({Downloads} dl)";
    }
}

public sealed class OpenSubtitlesSettings
{
    public string ApiKey { get; set; } = "";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
}

/// <summary>
/// Minimal OpenSubtitles.com REST API v1 client (zero external dependencies).
/// Users supply their own free API key (and optional login for downloads).
/// </summary>
public sealed class OpenSubtitlesClient
{
    private const string BaseUrl = "https://api.opensubtitles.com/api/v1";
    private const string UserAgent = "VlcWinUI v1.0.2";
    private static readonly HttpClient Http = CreateClient();

    private string? _jwtToken;
    private DateTimeOffset _tokenExpires = DateTimeOffset.MinValue;

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        c.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return c;
    }

    public static readonly (string Name, string Code)[] Languages =
    {
        ("English", "en"), ("Hindi", "hi"), ("Telugu", "te"), ("Tamil", "ta"),
        ("Malayalam", "ml"), ("Kannada", "kn"), ("Spanish", "es"), ("French", "fr"),
        ("German", "de"), ("Japanese", "ja"), ("Korean", "ko"), ("Chinese (Simplified)", "zh-cn"),
        ("Portuguese", "pt-pt"), ("Arabic", "ar"), ("Russian", "ru"), ("Italian", "it"),
        ("Any language", "")
    };

    /// <summary>Computes the official 64-bit OpenSubtitles movie hash (size + first 64KB + last 64KB).</summary>
    public static string ComputeMovieHash(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        long size = fs.Length;
        if (size < 65536 * 2)
            throw new InvalidOperationException("File is too small (< 128 KB) to compute an OpenSubtitles hash.");

        ulong hash = (ulong)size;
        byte[] buf = new byte[65536];

        ReadFully(fs, buf);
        for (int i = 0; i < buf.Length; i += 8)
            hash += BitConverter.ToUInt64(buf, i);

        fs.Seek(-65536, SeekOrigin.End);
        ReadFully(fs, buf);
        for (int i = 0; i < buf.Length; i += 8)
            hash += BitConverter.ToUInt64(buf, i);

        return hash.ToString("x16");
    }

    private static void ReadFully(Stream s, byte[] buf)
    {
        int read = 0;
        while (read < buf.Length)
        {
            int n = s.Read(buf, read, buf.Length - read);
            if (n <= 0) break;
            read += n;
        }
    }

    public void ClearSession()
    {
        _jwtToken = null;
        _tokenExpires = DateTimeOffset.MinValue;
    }

    private async Task EnsureLoginAsync(OpenSubtitlesSettings cfg)
    {
        if (string.IsNullOrWhiteSpace(cfg.Username) || string.IsNullOrWhiteSpace(cfg.Password))
            return;
        if (!string.IsNullOrEmpty(_jwtToken) && DateTimeOffset.UtcNow < _tokenExpires)
            return;

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/login");
        req.Headers.Add("Api-Key", cfg.ApiKey.Trim());
        string body = JsonSerializer.Serialize(new { username = cfg.Username.Trim(), password = cfg.Password });
        req.Content = new StringContent(body, Encoding.UTF8, "application/json");

        using var resp = await Http.SendAsync(req);
        string text = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Login failed ({(int)resp.StatusCode}): {ExtractMessage(text)}");

        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.TryGetProperty("token", out var tok))
        {
            _jwtToken = tok.GetString();
            _tokenExpires = DateTimeOffset.UtcNow.AddHours(20);
        }
    }

    public async Task<List<SubtitleSearchResult>> SearchAsync(
        OpenSubtitlesSettings cfg,
        string? query,
        string? movieHash,
        string? season,
        string? episode,
        string languageCode)
    {
        if (string.IsNullOrWhiteSpace(cfg.ApiKey))
            throw new InvalidOperationException("Enter your free OpenSubtitles.com API key in Show config first.");

        await EnsureLoginAsync(cfg);

        var qs = new List<string>();
        if (!string.IsNullOrWhiteSpace(movieHash)) qs.Add($"moviehash={Uri.EscapeDataString(movieHash.Trim())}");
        if (!string.IsNullOrWhiteSpace(query)) qs.Add($"query={Uri.EscapeDataString(query.Trim())}");
        if (!string.IsNullOrWhiteSpace(languageCode)) qs.Add($"languages={Uri.EscapeDataString(languageCode)}");
        if (!string.IsNullOrWhiteSpace(season) && int.TryParse(season.Trim(), out int s)) qs.Add($"season_number={s}");
        if (!string.IsNullOrWhiteSpace(episode) && int.TryParse(episode.Trim(), out int ep)) qs.Add($"episode_number={ep}");
        qs.Add("order_by=download_count");
        qs.Add("order_direction=desc");

        string url = $"{BaseUrl}/subtitles?{string.Join("&", qs)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("Api-Key", cfg.ApiKey.Trim());
        if (!string.IsNullOrEmpty(_jwtToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _jwtToken);

        using var resp = await Http.SendAsync(req);
        string text = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Search failed ({(int)resp.StatusCode}): {ExtractMessage(text)}");

        var results = new List<SubtitleSearchResult>();
        using var doc = JsonDocument.Parse(text);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return results;

        foreach (var item in data.EnumerateArray())
        {
            if (!item.TryGetProperty("attributes", out var attr)) continue;
            string lang = attr.TryGetProperty("language", out var lp) ? lp.GetString() ?? "" : "";
            string rel = attr.TryGetProperty("release", out var rp) ? rp.GetString() ?? "" : "";
            int dl = attr.TryGetProperty("download_count", out var dp) && dp.TryGetInt32(out int d) ? d : 0;
            bool hashMatch = attr.TryGetProperty("moviehash_match", out var mp) && mp.ValueKind == JsonValueKind.True;

            if (!attr.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array) continue;
            foreach (var f in files.EnumerateArray())
            {
                if (!f.TryGetProperty("file_id", out var fid) || !fid.TryGetInt32(out int fileId)) continue;
                string fname = f.TryGetProperty("file_name", out var fn) ? fn.GetString() ?? "" : "";
                results.Add(new SubtitleSearchResult
                {
                    FileId = fileId,
                    Release = string.IsNullOrWhiteSpace(rel) ? fname : rel,
                    Language = lang,
                    Downloads = dl,
                    MovieHashMatch = hashMatch
                });
                break; // take primary file entry per release
            }
        }
        return results;
    }

    public async Task<string> DownloadAsync(OpenSubtitlesSettings cfg, int fileId, string preferredVideoPath)
    {
        if (string.IsNullOrWhiteSpace(cfg.ApiKey))
            throw new InvalidOperationException("Enter your OpenSubtitles.com API key in Show config first.");

        await EnsureLoginAsync(cfg);

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/download");
        req.Headers.Add("Api-Key", cfg.ApiKey.Trim());
        if (!string.IsNullOrEmpty(_jwtToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _jwtToken);
        req.Content = new StringContent(JsonSerializer.Serialize(new { file_id = fileId }), Encoding.UTF8, "application/json");

        using var resp = await Http.SendAsync(req);
        string text = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Download failed ({(int)resp.StatusCode}): {ExtractMessage(text)}");

        using var doc = JsonDocument.Parse(text);
        string? link = doc.RootElement.TryGetProperty("link", out var lk) ? lk.GetString() : null;
        string? fileName = doc.RootElement.TryGetProperty("file_name", out var fn) ? fn.GetString() : null;
        if (string.IsNullOrWhiteSpace(link))
            throw new InvalidOperationException("API did not return a download link.");

        byte[] bytes = await Http.GetByteArrayAsync(link);
        string ext = Path.GetExtension(fileName ?? "");
        if (string.IsNullOrWhiteSpace(ext)) ext = ".srt";

        string targetDir = "";
        string baseName = $"sub_{fileId}";
        if (!string.IsNullOrWhiteSpace(preferredVideoPath) && File.Exists(preferredVideoPath))
        {
            targetDir = Path.GetDirectoryName(preferredVideoPath) ?? "";
            baseName = Path.GetFileNameWithoutExtension(preferredVideoPath);
        }
        if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
        {
            targetDir = Path.Combine(AppContext.BaseDirectory, "subtitles");
            Directory.CreateDirectory(targetDir);
        }

        string destPath = Path.Combine(targetDir, baseName + ext);
        try
        {
            await File.WriteAllBytesAsync(destPath, bytes);
        }
        catch
        {
            // Fallback to portable app folder if video directory is read-only
            string fallbackDir = Path.Combine(AppContext.BaseDirectory, "subtitles");
            Directory.CreateDirectory(fallbackDir);
            destPath = Path.Combine(fallbackDir, $"{baseName}_{fileId}{ext}");
            await File.WriteAllBytesAsync(destPath, bytes);
        }
        return destPath;
    }

    private static string ExtractMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("message", out var m)) return m.GetString() ?? json;
            if (doc.RootElement.TryGetProperty("error", out var e)) return e.GetString() ?? json;
        }
        catch { }
        return json.Length > 180 ? json[..180] : json;
    }
}
