using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ZanburakVideoProcessor.Models;

namespace ZanburakVideoProcessor.Services;

public sealed class BackendClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromHours(2) };
    private readonly string? _apiHint;
    /// <summary>Serializes progress pings so they can never arrive out of order.</summary>
    private readonly SemaphoreSlim _progressGate = new(1, 1);

    public BackendClient(string? apiHint = null)
    {
        _apiHint = apiHint;
    }

    public async Task<TaskPayload> ClaimAsync(string publicId, CancellationToken ct)
    {
        var tried = new List<string>();
        Exception? last = null;
        foreach (var api in CandidateApis())
        {
            var url = $"{api}/local-processor/tasks/{publicId}/claim";
            tried.Add(url);
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var res = await _http.SendAsync(req, ct);
                var body = await res.Content.ReadAsStringAsync(ct);
                if (!res.IsSuccessStatusCode)
                {
                    last = new InvalidOperationException(ExtractMessage(body, $"دریافت اطلاعات عملیات ناموفق بود ({(int)res.StatusCode})."));
                    continue;
                }

                var payload = JsonSerializer.Deserialize<TaskPayload>(body, JsonOptions)
                    ?? throw new InvalidOperationException("پاسخ Backend نامعتبر است.");
                if (string.IsNullOrWhiteSpace(payload.ApiBaseUrl))
                {
                    payload.ApiBaseUrl = api;
                }
                if (string.IsNullOrWhiteSpace(payload.SourceUrl))
                {
                    payload.SourceUrl = api + "/local-processor/source";
                }
                if (string.IsNullOrWhiteSpace(payload.BundleUrl))
                {
                    payload.BundleUrl = api + "/local-processor/bundle";
                }
                if (string.IsNullOrWhiteSpace(payload.BundleCompleteUrl))
                {
                    payload.BundleCompleteUrl = api + "/local-processor/bundle/complete";
                }

                return payload;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                last = ex;
            }
        }

        var detail = last?.Message ?? "ارتباط با Backend برقرار نشد.";
        throw new InvalidOperationException(
            detail + " آدرس‌های تلاش‌شده: " + string.Join(" | ", tried));
    }

    public async Task ReportProgressAsync(TaskPayload task, string phase, int? encode = null, int? upload = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(task.ProgressUrl))
        {
            return;
        }

        var data = new Dictionary<string, object?> { ["phase"] = phase };
        if (encode.HasValue) data["encode_progress"] = encode.Value;
        if (upload.HasValue) data["upload_progress"] = upload.Value;
        // Wait (bounded) for the previous ping so an older phase can never be
        // applied after a newer one and make the bar jump backwards.
        var acquired = false;
        try
        {
            acquired = await _progressGate.WaitAsync(TimeSpan.FromSeconds(5), ct);
            using var req = new HttpRequestMessage(HttpMethod.Post, task.ProgressUrl)
            {
                Content = new StringContent(JsonSerializer.Serialize(data), Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", task.AccessToken);
            using var res = await _http.SendAsync(req, ct);
            _ = res.StatusCode;
        }
        catch
        {
            // progress is best-effort
        }
        finally
        {
            if (acquired) _progressGate.Release();
        }
    }

    /// <summary>
    /// Reports the terminal "completed" phase and returns true only when the backend
    /// accepted it. Callers must not show a success state when this is false.
    /// </summary>
    public async Task<bool> ReportCompletedAsync(TaskPayload task, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(task.ProgressUrl))
        {
            return false;
        }

        var data = new Dictionary<string, object?>
        {
            ["phase"] = "completed",
            ["encode_progress"] = 100,
            ["upload_progress"] = 100,
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, task.ProgressUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(data), Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", task.AccessToken);
        var acquired = false;
        try
        {
            acquired = await _progressGate.WaitAsync(TimeSpan.FromSeconds(5), ct);
            using var res = await _http.SendAsync(req, ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            return res.IsSuccessStatusCode && body.Contains("completed", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (acquired) _progressGate.Release();
        }
    }

    public async Task FailAsync(TaskPayload task, string message, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(task.FailUrl))
        {
            return;
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, task.FailUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { error_message = message }), Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", task.AccessToken);
        try
        {
            using var res = await _http.SendAsync(req, ct);
            _ = res.StatusCode;
        }
        catch
        {
            // ignore
        }
    }

    public async Task DownloadWatermarkAsync(TaskPayload task, string destPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(task.WatermarkImageUrl))
        {
            return;
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, task.WatermarkImageUrl);
        if (!string.IsNullOrWhiteSpace(task.AccessToken))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", task.AccessToken);
        }
        using var res = await _http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode)
        {
            var body = await res.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException(ExtractMessage(body, $"دانلود تصویر واترمارک ناموفق بود (کد {(int)res.StatusCode})."));
        }
        await using var fs = File.Create(destPath);
        await res.Content.CopyToAsync(fs, ct);
    }

    public async Task DownloadSourceAsync(
        TaskPayload task,
        string destPath,
        IProgress<(long received, long? total)> progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(task.SourceUrl))
        {
            throw new InvalidOperationException("آدرس دانلود ویدیوی منبع از Backend نیامده است.");
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, task.SourceUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", task.AccessToken);
        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        var bodyOnError = res.IsSuccessStatusCode ? null : await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(ExtractMessage(bodyOnError ?? "", "دانلود ویدیوی آپلودشده از سرور ناموفق بود."));
        }

        var total = res.Content.Headers.ContentLength;
        await using var input = await res.Content.ReadAsStreamAsync(ct);
        await using var output = File.Create(destPath);
        var buffer = new byte[1024 * 256];
        long received = 0;
        int read;
        while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            received += read;
            progress.Report((received, total));
        }

        if (received < 1)
        {
            throw new InvalidOperationException("فایل منبع خالی دریافت شد.");
        }
    }

    public async Task UploadRawAsync(
        TaskPayload task,
        string filePath,
        IProgress<(long sent, long total)> progress,
        CancellationToken ct,
        int duration = 0)
    {
        if (!string.IsNullOrWhiteSpace(task.DirectRawUrl) && !string.IsNullOrWhiteSpace(task.DirectRawTarget))
        {
            await UploadRawDirectAsync(task, filePath, progress, ct, duration);
            return;
        }

        const int chunkSize = 8 * 1024 * 1024;
        var info = new FileInfo(filePath);
        var totalChunks = (int)Math.Ceiling(info.Length / (double)chunkSize);
        if (totalChunks < 1) totalChunks = 1;

        var startUrl = string.IsNullOrWhiteSpace(task.RawStartUrl)
            ? $"{task.ApiBaseUrl}/local-processor/raw/start"
            : task.RawStartUrl;
        var chunkUrl = string.IsNullOrWhiteSpace(task.RawChunkUrl)
            ? $"{task.ApiBaseUrl}/local-processor/raw/chunk"
            : task.RawChunkUrl;
        var completeUrl = string.IsNullOrWhiteSpace(task.RawCompleteUrl)
            ? $"{task.ApiBaseUrl}/local-processor/raw/complete"
            : task.RawCompleteUrl;

        // 1. raw/start -> get upload token
        string uploadToken;
        using (var startReq = new HttpRequestMessage(HttpMethod.Post, startUrl))
        {
            var payload = new Dictionary<string, object>
            {
                ["total_chunks"] = totalChunks,
                ["size"] = info.Length,
            };
            startReq.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            startReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", task.AccessToken);
            using var startRes = await _http.SendAsync(startReq, ct);
            var startBody = await startRes.Content.ReadAsStringAsync(ct);
            if (!startRes.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(ExtractMessage(startBody, "شروع آپلود ویدیوی خام ناموفق بود."));
            }

            using var doc = JsonDocument.Parse(startBody);
            uploadToken = doc.RootElement.GetProperty("upload_token").GetString()
                ?? throw new InvalidOperationException("توکن آپلود دریافت نشد.");
            if (doc.RootElement.TryGetProperty("chunk_url", out var cu) && !string.IsNullOrWhiteSpace(cu.GetString()))
            {
                chunkUrl = cu.GetString()!;
            }
        }

        // 2. Upload chunks with retry
        long sent = 0;
        await using var stream = File.OpenRead(filePath);
        var buffer = new byte[chunkSize];
        for (var i = 0; i < totalChunks; i++)
        {
            ct.ThrowIfCancellationRequested();
            var read = await stream.ReadAsync(buffer.AsMemory(0, chunkSize), ct);
            var chunkBytes = new byte[read];
            Array.Copy(buffer, chunkBytes, read);

            var uploaded = false;
            string lastError = "";
            for (var attempt = 1; attempt <= 4 && !uploaded; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var content = new MultipartFormDataContent();
                    content.Add(new ByteArrayContent(chunkBytes), "chunk", $"raw-chunk-{i}.bin");
                    content.Add(new StringContent(i.ToString()), "index");
                    content.Add(new StringContent(uploadToken), "upload_token");

                    using var req = new HttpRequestMessage(HttpMethod.Post, chunkUrl) { Content = content };
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", task.AccessToken);
                    using var res = await _http.SendAsync(req, ct);
                    var body = await res.Content.ReadAsStringAsync(ct);
                    if (res.IsSuccessStatusCode)
                    {
                        uploaded = true;
                    }
                    else
                    {
                        lastError = ExtractMessage(body, $"آپلود بخش {i} ویدیوی خام ناموفق بود (کد {(int)res.StatusCode}).");
                        if (attempt < 4) await Task.Delay(TimeSpan.FromSeconds(attempt * 1.5), ct);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                    if (attempt < 4) await Task.Delay(TimeSpan.FromSeconds(attempt * 1.5), ct);
                }
            }

            if (!uploaded)
            {
                throw new InvalidOperationException($"خطا در آپلود بخش {i} ویدیوی خام: {lastError}");
            }

            sent += read;
            progress.Report((sent, info.Length));
        }

        // 3. raw/complete with retry
        var rawCompleted = false;
        string rawCompleteError = "";
        for (var attempt = 1; attempt <= 4 && !rawCompleted; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var doneReq = new HttpRequestMessage(HttpMethod.Post, completeUrl);
                var payload = new Dictionary<string, object>
                {
                    ["upload_token"] = uploadToken,
                    ["total_chunks"] = totalChunks,
                    ["duration"] = duration,
                };
                doneReq.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                doneReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", task.AccessToken);
                using var doneRes = await _http.SendAsync(doneReq, ct);
                var doneBody = await doneRes.Content.ReadAsStringAsync(ct);
                if (doneRes.IsSuccessStatusCode)
                {
                    rawCompleted = true;
                }
                else
                {
                    rawCompleteError = ExtractMessage(doneBody, "ثبت نهایی ویدیوی خام ناموفق بود.");
                    if (attempt < 4) await Task.Delay(TimeSpan.FromSeconds(attempt * 1.5), ct);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                rawCompleteError = ex.Message;
                if (attempt < 4) await Task.Delay(TimeSpan.FromSeconds(attempt * 1.5), ct);
            }
        }

        if (!rawCompleted)
        {
            throw new InvalidOperationException($"ثبت نهایی ویدیوی خام ناموفق بود: {rawCompleteError}");
        }
    }

    public async Task UploadBundleAsync(
        TaskPayload task,
        string zipPath,
        IProgress<(long sent, long total)> progress,
        CancellationToken ct,
        int duration = 0)
    {
        if (!string.IsNullOrWhiteSpace(task.DirectBundleUrl) && !string.IsNullOrWhiteSpace(task.DirectBundleTarget))
        {
            await UploadBundleDirectAsync(task, zipPath, progress, ct, duration);
            return;
        }

        const int chunkSize = 8 * 1024 * 1024;
        var info = new FileInfo(zipPath);
        var totalChunks = (int)Math.Ceiling(info.Length / (double)chunkSize);
        long sent = 0;

        await using var stream = File.OpenRead(zipPath);
        var buffer = new byte[chunkSize];
        for (var i = 0; i < totalChunks; i++)
        {
            ct.ThrowIfCancellationRequested();
            var read = await stream.ReadAsync(buffer.AsMemory(0, chunkSize), ct);
            var chunkBytes = new byte[read];
            Array.Copy(buffer, chunkBytes, read);

            var uploaded = false;
            string lastError = "";
            for (var attempt = 1; attempt <= 4 && !uploaded; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var content = new MultipartFormDataContent();
                    content.Add(new ByteArrayContent(chunkBytes), "file", $"chunk-{i}.bin");
                    content.Add(new StringContent(i.ToString()), "chunkIndex");
                    content.Add(new StringContent(totalChunks.ToString()), "totalChunks");
                    using var req = new HttpRequestMessage(HttpMethod.Post, task.BundleUrl) { Content = content };
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", task.AccessToken);
                    using var res = await _http.SendAsync(req, ct);
                    var body = await res.Content.ReadAsStringAsync(ct);
                    if (res.IsSuccessStatusCode)
                    {
                        uploaded = true;
                    }
                    else
                    {
                        lastError = ExtractMessage(body, "آپلود خروجی ناموفق بود.");
                        if (attempt < 4) await Task.Delay(TimeSpan.FromSeconds(attempt * 1.5), ct);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                    if (attempt < 4) await Task.Delay(TimeSpan.FromSeconds(attempt * 1.5), ct);
                }
            }

            if (!uploaded)
            {
                throw new InvalidOperationException($"آپلود بخش {i} از خروجی‌های استریم پس از چند بار تلاش ناموفق بود: {lastError}");
            }

            sent += read;
            progress.Report((sent, info.Length));
        }

        var bundleCompleted = false;
        string bundleCompleteError = "";
        for (var attempt = 1; attempt <= 4 && !bundleCompleted; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var complete = new MultipartFormDataContent();
                complete.Add(new StringContent(totalChunks.ToString()), "totalChunks");
                using var doneReq = new HttpRequestMessage(HttpMethod.Post, task.BundleCompleteUrl) { Content = complete };
                doneReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", task.AccessToken);
                using var doneRes = await _http.SendAsync(doneReq, ct);
                var doneBody = await doneRes.Content.ReadAsStringAsync(ct);
                if (doneRes.IsSuccessStatusCode)
                {
                    bundleCompleted = true;
                }
                else
                {
                    bundleCompleteError = ExtractMessage(doneBody, "ثبت تکمیل آپلود ناموفق بود.");
                    if (attempt < 4) await Task.Delay(TimeSpan.FromSeconds(attempt * 1.5), ct);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                bundleCompleteError = ex.Message;
                if (attempt < 4) await Task.Delay(TimeSpan.FromSeconds(attempt * 1.5), ct);
            }
        }

        if (!bundleCompleted)
        {
            throw new InvalidOperationException($"ثبت تکمیل آپلود خروجی‌ها ناموفق بود: {bundleCompleteError}");
        }
    }

    public async Task UploadRawDirectAsync(
        TaskPayload task,
        string filePath,
        IProgress<(long sent, long total)> progress,
        CancellationToken ct,
        int duration = 0)
    {
        const int chunkSize = 8 * 1024 * 1024;
        var info = new FileInfo(filePath);
        var totalChunks = (int)Math.Ceiling(info.Length / (double)chunkSize);
        if (totalChunks < 1) totalChunks = 1;

        long sent = 0;
        await using var stream = File.OpenRead(filePath);
        var buffer = new byte[chunkSize];

        for (var i = 0; i < totalChunks; i++)
        {
            ct.ThrowIfCancellationRequested();
            var read = await stream.ReadAsync(buffer.AsMemory(0, chunkSize), ct);
            var chunkBytes = new byte[read];
            Array.Copy(buffer, chunkBytes, read);

            var uploaded = false;
            string lastError = "";
            for (var attempt = 1; attempt <= 4 && !uploaded; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var content = new MultipartFormDataContent();
                    content.Add(new StringContent(task.DirectRawTarget ?? ""), "target");
                    content.Add(new StringContent(task.DirectRawTs ?? ""), "ts");
                    content.Add(new StringContent(task.DirectRawSig ?? ""), "sig");
                    content.Add(new StringContent(i.ToString()), "chunkIndex");
                    content.Add(new StringContent(totalChunks.ToString()), "totalChunks");

                    var fileContent = new ByteArrayContent(chunkBytes);
                    fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                    content.Add(fileContent, "file", $"raw-chunk-{i}.bin");

                    using var req = new HttpRequestMessage(HttpMethod.Post, task.DirectRawUrl) { Content = content };
                    using var res = await _http.SendAsync(req, ct);
                    var body = await res.Content.ReadAsStringAsync(ct);
                    if (res.IsSuccessStatusCode)
                    {
                        uploaded = true;
                    }
                    else
                    {
                        lastError = ExtractMessage(body, $"آپلود مستقیم بخش {i} ویدیوی خام به هاست ناموفق بود (کد {(int)res.StatusCode}).");
                        if (attempt < 4) await Task.Delay(TimeSpan.FromSeconds(attempt * 1.5), ct);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                    if (attempt < 4) await Task.Delay(TimeSpan.FromSeconds(attempt * 1.5), ct);
                }
            }

            if (!uploaded)
            {
                throw new InvalidOperationException($"خطا در آپلود مستقیم بخش {i} ویدیوی خام: {lastError}");
            }

            sent += read;
            progress.Report((sent, info.Length));
        }

        // Notify Laravel backend that direct upload is complete
        var completeUrl = string.IsNullOrWhiteSpace(task.RawCompleteUrl)
            ? $"{task.ApiBaseUrl}/local-processor/raw/complete"
            : task.RawCompleteUrl;

        var rawCompleted = false;
        string rawCompleteError = "";
        for (var attempt = 1; attempt <= 4 && !rawCompleted; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var doneReq = new HttpRequestMessage(HttpMethod.Post, completeUrl);
                var payload = new Dictionary<string, object>
                {
                    ["direct"] = true,
                    ["size"] = info.Length,
                    ["duration"] = duration,
                };
                doneReq.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                doneReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", task.AccessToken);
                using var doneRes = await _http.SendAsync(doneReq, ct);
                var doneBody = await doneRes.Content.ReadAsStringAsync(ct);
                if (doneRes.IsSuccessStatusCode)
                {
                    rawCompleted = true;
                }
                else
                {
                    rawCompleteError = ExtractMessage(doneBody, "ثبت مستقیم ویدیوی خام در بک‌اند ناموفق بود.");
                    if (attempt < 4) await Task.Delay(TimeSpan.FromSeconds(attempt * 1.5), ct);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                rawCompleteError = ex.Message;
                if (attempt < 4) await Task.Delay(TimeSpan.FromSeconds(attempt * 1.5), ct);
            }
        }

        if (!rawCompleted)
        {
            throw new InvalidOperationException($"ثبت مستقیم ویدیوی خام ناموفق بود: {rawCompleteError}");
        }
    }

    public async Task UploadBundleDirectAsync(
        TaskPayload task,
        string zipPath,
        IProgress<(long sent, long total)> progress,
        CancellationToken ct,
        int duration = 0)
    {
        const int chunkSize = 8 * 1024 * 1024;
        var info = new FileInfo(zipPath);
        var totalChunks = (int)Math.Ceiling(info.Length / (double)chunkSize);
        if (totalChunks < 1) totalChunks = 1;

        long sent = 0;
        await using var stream = File.OpenRead(zipPath);
        var buffer = new byte[chunkSize];

        for (var i = 0; i < totalChunks; i++)
        {
            ct.ThrowIfCancellationRequested();
            var read = await stream.ReadAsync(buffer.AsMemory(0, chunkSize), ct);
            var chunkBytes = new byte[read];
            Array.Copy(buffer, chunkBytes, read);

            var uploaded = false;
            string lastError = "";
            for (var attempt = 1; attempt <= 4 && !uploaded; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var content = new MultipartFormDataContent();
                    content.Add(new StringContent(task.DirectBundleTarget ?? "bundle"), "target");
                    content.Add(new StringContent(task.DirectBundleTs ?? ""), "ts");
                    content.Add(new StringContent(task.DirectBundleSig ?? ""), "sig");
                    content.Add(new StringContent(i.ToString()), "chunkIndex");
                    content.Add(new StringContent(totalChunks.ToString()), "totalChunks");

                    var fileContent = new ByteArrayContent(chunkBytes);
                    fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                    content.Add(fileContent, "archive", $"bundle-chunk-{i}.bin");

                    using var req = new HttpRequestMessage(HttpMethod.Post, task.DirectBundleUrl) { Content = content };
                    using var res = await _http.SendAsync(req, ct);
                    var body = await res.Content.ReadAsStringAsync(ct);
                    if (res.IsSuccessStatusCode)
                    {
                        uploaded = true;
                    }
                    else
                    {
                        lastError = ExtractMessage(body, $"آپلود مستقیم خروجی استریم بخش {i} به هاست ناموفق بود (کد {(int)res.StatusCode}).");
                        if (attempt < 4) await Task.Delay(TimeSpan.FromSeconds(attempt * 1.5), ct);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                    if (attempt < 4) await Task.Delay(TimeSpan.FromSeconds(attempt * 1.5), ct);
                }
            }

            if (!uploaded)
            {
                throw new InvalidOperationException($"خطا در آپلود مستقیم بخش {i} خروجی استریم به هاست: {lastError}");
            }

            sent += read;
            progress.Report((sent, info.Length));
        }

        // Notify Laravel backend that bundle is uploaded & unpacked on host
        var completeUrl = string.IsNullOrWhiteSpace(task.BundleCompleteUrl)
            ? $"{task.ApiBaseUrl}/local-processor/bundle/complete"
            : task.BundleCompleteUrl;

        var bundleCompleted = false;
        string bundleCompleteError = "";
        for (var attempt = 1; attempt <= 4 && !bundleCompleted; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var doneReq = new HttpRequestMessage(HttpMethod.Post, completeUrl);
                var payload = new Dictionary<string, object>
                {
                    ["direct"] = true,
                    ["complete"] = true,
                    ["duration"] = duration,
                    ["manifest"] = new Dictionary<string, object>
                    {
                        ["duration"] = duration,
                    },
                };
                doneReq.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                doneReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", task.AccessToken);
                using var doneRes = await _http.SendAsync(doneReq, ct);
                var doneBody = await doneRes.Content.ReadAsStringAsync(ct);
                if (doneRes.IsSuccessStatusCode)
                {
                    bundleCompleted = true;
                }
                else
                {
                    bundleCompleteError = ExtractMessage(doneBody, "ثبت مستقیم بسته استریم در بک‌اند ناموفق بود.");
                    if (attempt < 4) await Task.Delay(TimeSpan.FromSeconds(attempt * 1.5), ct);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                bundleCompleteError = ex.Message;
                if (attempt < 4) await Task.Delay(TimeSpan.FromSeconds(attempt * 1.5), ct);
            }
        }

        if (!bundleCompleted)
        {
            throw new InvalidOperationException($"ثبت مستقیم بسته استریم در بک‌اند ناموفق بود: {bundleCompleteError}");
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _progressGate.Dispose();
    }

    private IEnumerable<string> CandidateApis()
    {
        var list = new List<string>();
        void Add(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            var api = value.Trim().TrimEnd('/');
            if (!api.EndsWith("/api", StringComparison.OrdinalIgnoreCase))
            {
                api += "/api";
            }

            if (!list.Exists(x => string.Equals(x, api, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(api);
            }
        }

        Add(_apiHint);
        Add(Environment.GetEnvironmentVariable("ZANBURAK_API_BASE_URL"));
        Add(ReadAppSettings());
        Add("http://localhost:8000/api");
        Add("https://api.zanburak.ir/api");
        return list;
    }

    private static string? ReadAppSettings()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
            if (!File.Exists(path))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty("ApiBaseUrl", out var url))
            {
                return url.GetString();
            }
        }
        catch
        {
            // fall through
        }

        return null;
    }

    private static string ExtractMessage(string body, string fallback)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("message", out var msg))
            {
                return msg.GetString() ?? fallback;
            }
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                return err.GetString() ?? fallback;
            }
        }
        catch
        {
            // ignore
        }

        return fallback;
    }
}
