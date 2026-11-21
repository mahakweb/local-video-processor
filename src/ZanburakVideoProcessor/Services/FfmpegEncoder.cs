using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ZanburakVideoProcessor.Models;

namespace ZanburakVideoProcessor.Services;

public sealed class ProbeResult
{
    public int Duration { get; init; }
    public int Width { get; init; } = 1920;
    public int Height { get; init; } = 1080;
    public double Fps { get; init; } = 30.0;
    public string Codec { get; init; } = "H.264";
    public long FileSizeBytes { get; init; }
    public int? BitrateKbps { get; init; }
}

public sealed class FfmpegEncoder
{
    private readonly FfmpegLocator _locator;
    private string _encoder = "libx264";
    public double LastReportedFps { get; private set; } = 0;

    public FfmpegEncoder(FfmpegLocator locator)
    {
        _locator = locator;
    }

    public ProbeResult Probe(string input)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _locator.FfprobePath,
            ArgumentList =
            {
                "-v", "quiet",
                "-print_format", "json",
                "-show_format",
                "-show_streams",
                input,
            },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("اجرای FFprobe ممکن نشد.");
        var json = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(30000);
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        var duration = 0;
        if (doc.RootElement.TryGetProperty("format", out var format)
            && format.TryGetProperty("duration", out var durEl)
            && double.TryParse(durEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dur))
        {
            duration = (int)Math.Round(dur);
        }

        var width = 1920;
        var height = 1080;
        var codec = "H.264";
        double fps = 30.0;
        int? bitrate = null;
        if (doc.RootElement.TryGetProperty("streams", out var streams))
        {
            JsonElement? primaryStream = null;
            var maxPixels = 0;

            foreach (var stream in streams.EnumerateArray())
            {
                if (stream.TryGetProperty("codec_type", out var type) && type.GetString() == "video")
                {
                    bool isAttachedPic = false;
                    if (stream.TryGetProperty("disposition", out var disp) && disp.TryGetProperty("attached_pic", out var ap) && ap.GetInt32() == 1)
                    {
                        isAttachedPic = true;
                    }
                    if (stream.TryGetProperty("codec_name", out var cnVal) && (cnVal.GetString() == "mjpeg" || cnVal.GetString() == "png") && isAttachedPic)
                    {
                        continue;
                    }

                    var wVal = 0;
                    var hVal = 0;
                    if (stream.TryGetProperty("width", out var wEl)) wVal = wEl.GetInt32();
                    if (stream.TryGetProperty("height", out var hEl)) hVal = hEl.GetInt32();
                    var pixels = wVal * hVal;

                    if (primaryStream == null || (!isAttachedPic && pixels > maxPixels))
                    {
                        primaryStream = stream;
                        maxPixels = pixels;
                    }
                }
            }

            if (primaryStream.HasValue)
            {
                var stream = primaryStream.Value;
                if (stream.TryGetProperty("width", out var w)) width = w.GetInt32();
                if (stream.TryGetProperty("height", out var h)) height = h.GetInt32();
                if (stream.TryGetProperty("codec_name", out var cn)) codec = cn.GetString()?.ToUpperInvariant() ?? "H.264";
                if (stream.TryGetProperty("r_frame_rate", out var rfr))
                {
                    var parts = rfr.GetString()?.Split('/');
                    if (parts != null && parts.Length == 2 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var num) && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var den) && den > 0)
                    {
                        fps = Math.Round(num / den, 1);
                    }
                }
                if (stream.TryGetProperty("bit_rate", out var br) && int.TryParse(br.GetString(), out var b))
                {
                    bitrate = (int)Math.Round(b / 1000.0);
                }
                if (duration <= 0 && stream.TryGetProperty("duration", out var sDurEl) && double.TryParse(sDurEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var sDur))
                {
                    duration = (int)Math.Round(sDur);
                }
            }
        }

        long fileSizeBytes = 0;
        try { if (File.Exists(input)) fileSizeBytes = new FileInfo(input).Length; } catch { }

        if ((bitrate == null || bitrate <= 0) && fileSizeBytes > 0 && duration > 0)
        {
            bitrate = (int)Math.Round((fileSizeBytes * 8.0) / (duration * 1000.0));
        }

        return new ProbeResult
        {
            Duration = Math.Max(0, duration),
            Width = Math.Max(1, width),
            Height = Math.Max(144, height),
            Fps = fps > 0 ? fps : 30.0,
            Codec = codec,
            FileSizeBytes = fileSizeBytes,
            BitrateKbps = bitrate
        };
    }

    public async Task<string?> ExtractFrameAsync(string input, string outputPath, double atSeconds = 1.0, CancellationToken ct = default)
    {
        try
        {
            var args = new List<string>
            {
                "-hide_banner", "-v", "error",
                "-ss", atSeconds.ToString("0.##", CultureInfo.InvariantCulture),
                "-i", input,
                "-frames:v", "1",
                "-update", "1",
                "-q:v", "2",
                "-y",
                outputPath,
            };
            var code = await RunAsync(_locator.FfmpegPath, args, null, TimeSpan.FromSeconds(15), ct);
            return (code == 0 && File.Exists(outputPath)) ? outputPath : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<string?> ExtractThumbnailAsync(string input, string outputPath, double atSeconds, int width = 160, int height = 90, CancellationToken ct = default)
    {
        try
        {
            var args = new List<string>
            {
                "-hide_banner", "-v", "error",
                "-ss", atSeconds.ToString("0.##", CultureInfo.InvariantCulture),
                "-noaccurate_seek",
                "-i", input,
                "-frames:v", "1",
                "-vf", $"scale={width}:{height}",
                "-q:v", "5",
                "-y",
                outputPath,
            };
            var code = await RunAsync(_locator.FfmpegPath, args, null, TimeSpan.FromSeconds(5), ct);
            return (code == 0 && File.Exists(outputPath)) ? outputPath : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<bool> GenerateThumbnailGalleryAsync(string input, string outputPattern, double intervalSeconds, int width = 160, int height = 90, CancellationToken ct = default)
    {
        try
        {
            var fpsStr = intervalSeconds > 0 ? $"fps=1/{(int)intervalSeconds}" : "fps=1";
            var args = new List<string>
            {
                "-hide_banner", "-v", "error",
                "-threads", "2",
                "-i", input,
                "-vf", $"{fpsStr},scale={width}:{height}",
                "-q:v", "5",
                "-y",
                outputPattern,
            };
            var code = await RunAsync(_locator.FfmpegPath, args, null, TimeSpan.FromMinutes(5), ct);
            return code == 0;
        }
        catch
        {
            return false;
        }
    }

    public async Task DetectEncoderAsync(CancellationToken ct)
    {
        try
        {
            var args = new List<string>
            {
                "-hide_banner", "-f", "lavfi", "-i", "color=c=black:s=256x256:d=0.2",
                "-c:v", "h264_nvenc", "-preset", "p4", "-f", "null", "-",
            };
            var code = await RunAsync(_locator.FfmpegPath, args, null, TimeSpan.FromSeconds(20), ct);
            _encoder = code == 0 ? "h264_nvenc" : "libx264";
        }
        catch
        {
            _encoder = "libx264";
        }
    }

    public async Task<Dictionary<int, string>> EncodeAsync(
        string input,
        string workDir,
        TaskPayload task,
        ProbeResult probe,
        string? watermarkImage,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        var outputs = task.Outputs.Count > 0 ? task.Outputs : new List<string> { "stream" };
        var sourceHeight = probe.Height;
        var sourceWidth = probe.Width;

        var streamQs = outputs.Contains("stream") || outputs.Contains("trailer")
            ? NormalizeQualities(sourceHeight, sourceWidth, task.StreamQualities)
            : new List<int>();

        var downloadQs = outputs.Contains("download")
            ? NormalizeQualities(sourceHeight, sourceWidth, task.DownloadQualities)
            : new List<int>();

        var duration = probe.Duration > 0 ? probe.Duration : task.Raw.Duration;

        var allQualities = streamQs.Union(downloadQs).Distinct().OrderByDescending(q => q).ToList();
        if (allQualities.Count == 0)
        {
            if (outputs.Contains("stream") || outputs.Contains("trailer"))
            {
                streamQs = NormalizeQualities(sourceHeight, sourceWidth, new List<int> { 720, 480 });
                allQualities = new List<int>(streamQs);
            }
            if (outputs.Contains("download") && downloadQs.Count == 0)
            {
                downloadQs = NormalizeQualities(sourceHeight, sourceWidth, new List<int> { 720, 480 });
                allQualities = allQualities.Union(downloadQs).Distinct().OrderByDescending(q => q).ToList();
            }
        }

        var workRoot = Path.GetDirectoryName(workDir) ?? workDir;
        var renderedDir = Path.Combine(workRoot, "rendered");
        Directory.CreateDirectory(renderedDir);

        var renderedVideos = new Dictionary<int, string>();

        // Step 1: Render MP4 for each required quality (unified pass with watermark & encoder)
        var totalCount = Math.Max(1, allQualities.Count);
        for (var i = 0; i < allQualities.Count; i++)
        {
            var q = allQualities[i];
            var (w, h) = Dim(task, q);
            var vBit = CapBitrate(Bitrate(task, q), q, sourceHeight, probe.BitrateKbps);
            var aBit = AudioBitrate(task, q);

            var qDir = Path.Combine(renderedDir, $"{q}p");
            Directory.CreateDirectory(qDir);
            var mp4Path = Path.Combine(qDir, $"video-{q}p.mp4");

            var args = new List<string>
            {
                "-hide_banner", "-y", "-i", input,
                "-vf", BuildFilter(w, h, task.Watermark, watermarkImage),
                "-c:v", _encoder,
            };
            args.AddRange(EncoderParams(task, q, vBit));
            args.AddRange(new[]
            {
                "-b:v", vBit + "k",
                "-c:a", "aac",
                "-b:a", aBit + "k",
                "-movflags", "+faststart",
                mp4Path,
            });

            var startFrac = 0.05 + ((double)i / totalCount) * 0.70;
            var span = (1.0 / totalCount) * 0.70;
            await RunFfmpegWithProgress(args, duration, p => progress?.Report(startFrac + (p / 100.0) * span), ct);

            if (!File.Exists(mp4Path))
            {
                throw new InvalidOperationException($"خروجی ویدیو با کیفیت {q}p ساخته نشد.");
            }

            renderedVideos[q] = mp4Path;
        }

        // Step 2: If download output is requested, copy into workDir/download/{q}p/
        if (outputs.Contains("download"))
        {
            var dlDir = Path.Combine(workDir, "download");
            Directory.CreateDirectory(dlDir);
            foreach (var q in downloadQs)
            {
                if (renderedVideos.TryGetValue(q, out var srcMp4))
                {
                    var targetDir = Path.Combine(dlDir, $"{q}p");
                    Directory.CreateDirectory(targetDir);
                    var targetFile = Path.Combine(targetDir, $"video-{q}p.mp4");
                    File.Copy(srcMp4, targetFile, true);
                }
            }
        }

        // Step 3: If stream output is requested, generate encrypted HLS with -c copy
        if (outputs.Contains("stream"))
        {
            await GenerateHlsFromMp4sAsync(renderedVideos, Path.Combine(workDir, "stream"), streamQs, task, encrypted: true, ct);
        }

        // Step 4: If trailer output is requested
        if (outputs.Contains("trailer"))
        {
            var trailerQs = streamQs.Count > 0 ? streamQs : downloadQs;
            await GenerateHlsFromMp4sAsync(renderedVideos, Path.Combine(workDir, "trailer"), trailerQs, task, encrypted: false, ct);
        }

        // Step 5: If scrubbing thumbnails are enabled, generate gallery
        if (task.ThumbnailsEnabled)
        {
            var targetFolder = outputs.Contains("trailer") && !outputs.Contains("stream") ? "trailer" : "stream";
            try
            {
                var thumbDir = Path.Combine(workDir, targetFolder, "thumbnails");
                Directory.CreateDirectory(thumbDir);
                await GenerateThumbnailGalleryAsync(input, Path.Combine(thumbDir, "thumb_%04d.jpg"), 5.0, 160, 90, ct);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Thumbnails generation skipped: {ex.Message}");
            }
        }

        progress?.Report(0.80);
        return renderedVideos;
    }

    private async Task GenerateHlsFromMp4sAsync(
        Dictionary<int, string> mp4s,
        string outDir,
        List<int> qualities,
        TaskPayload task,
        bool encrypted,
        CancellationToken ct)
    {
        Directory.CreateDirectory(outDir);
        var keysDir = Path.Combine(outDir, "keys");
        Directory.CreateDirectory(keysDir);

        string? keyInfo = null;
        string? keyName = null;
        if (encrypted)
        {
            keyName = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant() + ".key";
            var keyBytes = RandomNumberGenerator.GetBytes(16);
            var keyPath = Path.Combine(keysDir, keyName);
            await File.WriteAllBytesAsync(keyPath, keyBytes, ct);
            var iv = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            keyInfo = Path.Combine(outDir, "hls_encryption.keyinfo");
            var absKey = keyPath.Replace('\\', '/');
            await File.WriteAllTextAsync(keyInfo, absKey + "\n" + absKey + "\n" + iv + "\n", ct);
        }

        var segment = Math.Max(2, task.HlsSegmentLength);
        var master = new StringBuilder();
        master.AppendLine("#EXTM3U");

        for (var i = 0; i < qualities.Count; i++)
        {
            var q = qualities[i];
            if (!mp4s.TryGetValue(q, out var mp4Path) || !File.Exists(mp4Path)) continue;

            var (w, h) = Dim(task, q);
            var vBit = Bitrate(task, q);
            var playlist = $"playlist_{i}_{vBit}.m3u8";
            var segments = $"playlist_{i}_{vBit}_%05d.ts";

            var args = new List<string>
            {
                "-hide_banner", "-y", "-i", mp4Path,
                "-c", "copy",
                "-hls_playlist_type", "vod",
                "-hls_time", segment.ToString(CultureInfo.InvariantCulture),
                "-hls_segment_filename", Path.Combine(outDir, segments),
            };

            if (keyInfo != null)
            {
                args.AddRange(new[] { "-hls_key_info_file", keyInfo, "-hls_flags", "independent_segments+periodic_rekey" });
            }
            else
            {
                args.AddRange(new[] { "-hls_flags", "independent_segments" });
            }

            args.Add(Path.Combine(outDir, playlist));
            await RunFfmpegWithProgress(args, 0, _ => { }, ct);

            RewriteKeyUris(Path.Combine(outDir, playlist), keyName);
            master.AppendLine($"#EXT-X-STREAM-INF:BANDWIDTH={vBit * 1000},RESOLUTION={w}x{h},CODECS=\"avc1.42c01f,mp4a.40.2\"");
            master.AppendLine(playlist);
        }

        master.AppendLine("#EXT-X-ENDLIST");
        await File.WriteAllTextAsync(Path.Combine(outDir, "playlist.m3u8"), master.ToString(), ct);

        if (keyInfo != null && File.Exists(keyInfo))
        {
            File.Delete(keyInfo);
        }
    }

    private async Task RunFfmpegWithProgress(List<string> args, int duration, Action<double> onPercent, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _locator.FfmpegPath,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("اجرای FFmpeg ممکن نشد.");
        var err = new StringBuilder();
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            err.AppendLine(e.Data);
            var fpsM = Regex.Match(e.Data, @"fps=\s*(\d+(?:\.\d+)?)");
            if (fpsM.Success && double.TryParse(fpsM.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var fpsVal))
            {
                LastReportedFps = fpsVal;
            }
            var m = Regex.Match(e.Data, @"time=(\d+):(\d+):(\d+(?:\.\d+)?)");
            if (m.Success && duration > 0)
            {
                var sec = int.Parse(m.Groups[1].Value) * 3600
                    + int.Parse(m.Groups[2].Value) * 60
                    + double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
                onPercent(Math.Min(99, sec * 100.0 / duration));
            }
        };
        proc.BeginErrorReadLine();
        await proc.WaitForExitAsync(ct);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException("پردازش FFmpeg ناموفق بود.\n" + Trim(err.ToString(), 800));
        }
    }

    private static async Task<int> RunAsync(string file, List<string> args, string? cwd, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = file,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (cwd != null) psi.WorkingDirectory = cwd;
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("اجرای فرایند ممکن نشد.");
        var completed = await Task.Run(() => proc.WaitForExit((int)timeout.TotalMilliseconds), ct);
        if (!completed)
        {
            try { proc.Kill(true); } catch { /* ignore */ }
            return -1;
        }
        return proc.ExitCode;
    }

    private IEnumerable<string> EncoderParams(TaskPayload task, int quality, int videoBitrate)
    {
        var maxrate = (int)Math.Round(videoBitrate * 1.35);
        var bufsize = (int)Math.Round(videoBitrate * 2.2);
        var cq = Crf(task, quality);
        if (_encoder.Contains("nvenc", StringComparison.OrdinalIgnoreCase))
        {
            return new[]
            {
                "-preset", "p4", "-rc", "vbr", "-cq", cq.ToString(),
                "-maxrate", maxrate + "k", "-bufsize", bufsize + "k",
                "-profile:v", "high", "-spatial-aq", "1", "-temporal-aq", "1",
                "-g", "48", "-pix_fmt", "yuv420p",
            };
        }

        return new[]
        {
            "-preset", "veryfast", "-crf", cq.ToString(),
            "-maxrate", maxrate + "k", "-bufsize", bufsize + "k",
            "-profile:v", "high", "-level", "4.1", "-threads", "0",
            "-g", "48", "-keyint_min", "48", "-sc_threshold", "0", "-pix_fmt", "yuv420p",
        };
    }

    private static string BuildFilter(int width, int height, WatermarkInfo wm, string? imagePath)
    {
        width -= width % 2;
        height -= height % 2;
        if (wm is not { Enabled: true })
        {
            return $"scale={width}:{height}";
        }

        var scaleRatio = height / 720.0;
        var margin = Math.Max(2, (int)Math.Round(height * 0.03));
        if (wm.Type == "image" && !string.IsNullOrWhiteSpace(imagePath) && File.Exists(imagePath))
        {
            var path = imagePath.Replace('\\', '/').Replace(":", "\\:").Replace("'", "\\'");
            var (ox, oy) = OverlayXy(wm.Position, margin);
            var wmW = Math.Max(16, (int)Math.Round(width * wm.ImageScale));
            wmW -= wmW % 2;
            return $"[in]scale={width}:{height}[bg];movie='{path}',scale={wmW}:-1,format=rgba,colorchannelmixer=aa={wm.Opacity:0.00}[wm];[bg][wm]overlay={ox}:{oy}[out]";
        }

        var font = ResolveFont(wm.Font).Replace('\\', '/').Replace(":", "\\:");
        var baseFontSize = wm.FontSize > 0 ? wm.FontSize : 24;
        var fontSize = Math.Max(7, (int)Math.Round(baseFontSize * scaleRatio));
        var (x, y) = DrawTextXy(wm.Position, margin);
        var text = EscapeDrawText(wm.Text);
        var parts = new List<string>
        {
            $"fontfile='{font}'",
            $"text='{text}'",
            "fontsize=" + fontSize,
            $"fontcolor={FfmpegColor(wm.FontColor, wm.Opacity)}",
            "x=" + x,
            "y=" + y,
        };
        if (wm.BorderEnabled && wm.BorderWidth > 0)
        {
            var borderW = Math.Max(1, (int)Math.Round(wm.BorderWidth * scaleRatio));
            parts.Add("borderw=" + borderW);
            parts.Add("bordercolor=" + FfmpegColor(wm.BorderColor, Math.Min(1, wm.Opacity + 0.1)));
        }
        else
        {
            parts.Add("borderw=0");
        }

        if (wm.BgEnabled)
        {
            var pad = Math.Max(1, (int)Math.Round((wm.BgPadding > 0 ? wm.BgPadding : 8) * scaleRatio));
            parts.Add("box=1");
            parts.Add("boxborderw=" + pad);
            parts.Add("boxcolor=" + FfmpegColor(wm.BgColor, wm.BgOpacity * wm.Opacity));
        }

        return $"scale={width}:{height},drawtext={string.Join(':', parts)}";
    }

    private static string ResolveFont(string key)
    {
        var yekanFont = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "Fonts", "YekanBakhRegular.ttf");
        var yekanBold = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "Fonts", "YekanBakhBold.ttf");
        var map = new Dictionary<string, string>
        {
            ["yekan"] = yekanFont,
            ["yekanbakh"] = yekanFont,
            ["yekan-bakh"] = yekanFont,
            ["yekan-bold"] = yekanBold,
            ["yekanbakhbold"] = yekanBold,
            ["tahoma"] = @"C:\Windows\Fonts\tahoma.ttf",
            ["tahoma-bold"] = @"C:\Windows\Fonts\tahomabd.ttf",
            ["arial"] = @"C:\Windows\Fonts\arial.ttf",
            ["arial-bold"] = @"C:\Windows\Fonts\arialbd.ttf",
            ["segoe"] = @"C:\Windows\Fonts\segoeui.ttf",
            ["segoe-bold"] = @"C:\Windows\Fonts\segoeuib.ttf",
        };
        foreach (var path in new[] { map.GetValueOrDefault(key?.ToLowerInvariant() ?? ""), yekanFont, @"C:\Windows\Fonts\tahoma.ttf", @"C:\Windows\Fonts\arial.ttf" })
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) return path;
        }

        return @"C:\Windows\Fonts\arial.ttf";
    }

    private static (string x, string y) DrawTextXy(string position, int margin)
    {
        var m = Math.Max(1, margin).ToString();
        return position switch
        {
            "top-left" => (m, m),
            "top-right" => ($"w-tw-{m}", m),
            "center" => ("(w-tw)/2", "(h-th)/2"),
            "bottom-left" => (m, $"h-th-{m}"),
            _ => ($"w-tw-{m}", $"h-th-{m}"),
        };
    }

    private static (string x, string y) OverlayXy(string position, int margin)
    {
        var m = Math.Max(1, margin).ToString();
        return position switch
        {
            "top-left" => (m, m),
            "top-right" => ($"W-w-{m}", m),
            "center" => ("(W-w)/2", "(H-h)/2"),
            "bottom-left" => (m, $"H-h-{m}"),
            _ => ($"W-w-{m}", $"H-h-{m}"),
        };
    }

    private static string EscapeDrawText(string text) =>
        text.Replace("\\", "\\\\").Replace(":", "\\:").Replace("'", "\\'").Replace("%", "\\%");

    private static string FfmpegColor(string hex, double alpha)
    {
        hex = hex.Trim().TrimStart('#');
        if (!Regex.IsMatch(hex, "^[0-9a-fA-F]{6}$")) hex = "FFFFFF";
        return $"0x{hex.ToUpperInvariant()}@{Math.Clamp(alpha, 0, 1):0.00}";
    }

    private static void RewriteKeyUris(string playlistPath, string? keyName)
    {
        if (!File.Exists(playlistPath) || string.IsNullOrWhiteSpace(keyName)) return;
        var text = File.ReadAllText(playlistPath);
        text = Regex.Replace(text, @"URI=""[^""]+""", $"URI=\"{keyName}\"");
        File.WriteAllText(playlistPath, text);
    }

    private static List<int> NormalizeQualities(int sourceHeight, int sourceWidth, List<int> requested)
    {
        var ladder = new[] { 1080, 720, 480, 360, 240, 144 };
        var valid = requested.Where(ladder.Contains).Distinct().ToList();

        var effectiveHeight = sourceHeight;
        if (sourceWidth >= 1900 || sourceHeight >= 1000)
        {
            effectiveHeight = Math.Max(effectiveHeight, 1080);
        }
        else if (sourceWidth >= 1200 || sourceHeight >= 700)
        {
            effectiveHeight = Math.Max(effectiveHeight, 720);
        }
        else if (sourceWidth > 0)
        {
            var aspectH = (int)Math.Round((sourceWidth * 9.0) / 16.0);
            effectiveHeight = Math.Max(effectiveHeight, aspectH);
        }

        if (effectiveHeight > 0)
        {
            var filtered = valid.Where(q => q <= effectiveHeight).OrderByDescending(q => q).ToList();
            if (filtered.Count > 0) return filtered;
        }
        return valid.OrderByDescending(q => q).ToList();
    }

    private static (int w, int h) Dim(TaskPayload task, int q)
    {
        if (task.Ffmpeg.Dimensions.TryGetValue(q.ToString(), out var arr) && arr.Length >= 2) return (arr[0], arr[1]);
        return q switch
        {
            144 => (256, 144),
            240 => (426, 240),
            360 => (640, 360),
            480 => (854, 480),
            1080 => (1920, 1080),
            _ => (1280, 720),
        };
    }

    private static int Bitrate(TaskPayload task, int q)
    {
        if (task.Ffmpeg.VideoBitrateKbps.TryGetValue(q.ToString(), out var v)) return v;
        return q switch { 144 => 200, 240 => 350, 360 => 600, 480 => 1000, 1080 => 3500, _ => 1800 };
    }

    private static int AudioBitrate(TaskPayload task, int q)
    {
        if (task.Ffmpeg.AudioBitrateKbps.TryGetValue(q.ToString(), out var v)) return v;
        return q is 1080 or 720 ? 128 : q == 480 ? 112 : 96;
    }

    private static int Crf(TaskPayload task, int q)
    {
        if (task.Ffmpeg.Crf.TryGetValue(q.ToString(), out var v)) return v;
        return q switch { 1080 => 20, 720 => 21, 480 => 23, _ => 24 };
    }

    private static int CapBitrate(int target, int quality, int sourceHeight, int? sourceBitrateKbps)
    {
        if (sourceBitrateKbps is > 0)
        {
            var ratio = Math.Min(1.0, (double)quality / Math.Max(144, sourceHeight));
            var scaledMax = (int)Math.Round(sourceBitrateKbps.Value * Math.Pow(ratio, 1.2));
            return Math.Min(target, Math.Max(100, scaledMax));
        }
        return target;
    }

    private static string Trim(string value, int max) => value.Length <= max ? value : value[^max..];
}
