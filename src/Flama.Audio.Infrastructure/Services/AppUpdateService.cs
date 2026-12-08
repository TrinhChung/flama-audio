using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Flama.Audio.Core.Models;
using Microsoft.Extensions.Logging;

namespace Flama.Audio.Infrastructure.Services;

public sealed class AppUpdateService : IDisposable
{
    public const string DefaultManifestUrl = "https://api.flama.vn/api/download/flama-audio/latest.json";
    public const long MaxDownloadSizeBytes = 512L * 1024 * 1024;
    public const int MaxManifestBytes = 1024 * 1024;
    public const int MaxRedirects = 5;

    private static readonly string[] TrustedReleaseHosts = { "api.flama.vn", "media.flama.vn" };
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly AppVersionInfo _versionInfo;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _manifestUrl;
    private readonly string? _manifestUrlWarning;
    private readonly bool _allowDevManifest;
    private readonly ILogger<AppUpdateService>? _logger;
    private readonly SemaphoreSlim _updateGate = new(1, 1);
    private readonly object _statusLock = new();
    private bool _disposed;

    private AppUpdateStatus _currentStatus;

    public string UpdatesDirectory { get; }
    public string ManifestUrl => _manifestUrl;

    public AppUpdateStatus CurrentStatus
    {
        get
        {
            lock (_statusLock)
            {
                return _currentStatus;
            }
        }
    }

    public event EventHandler<AppUpdateStatus>? StatusChanged;

    public AppUpdateService(AppVersionInfo versionInfo, ILogger<AppUpdateService>? logger = null)
    {
        _versionInfo = versionInfo ?? throw new ArgumentNullException(nameof(versionInfo));
        _logger = logger;
        _allowDevManifest = IsDevManifestAllowed();
        _manifestUrl = ResolveManifestUrl(_allowDevManifest, out _manifestUrlWarning);
        UpdatesDirectory = GetDefaultUpdatesDirectory();
        _httpClient = CreateHardenedHttpClient();
        _ownsHttpClient = true;
        _currentStatus = new AppUpdateStatus(
            Stage: AppUpdateStage.Idle,
            CurrentVersion: _versionInfo.CurrentVersion,
            Message: "Chưa kiểm tra cập nhật");
    }

    internal AppUpdateService(
        AppVersionInfo versionInfo,
        HttpClient? httpClient,
        string manifestUrl,
        string updatesDirectory,
        bool allowDevManifest,
        ILogger<AppUpdateService>? logger = null)
    {
        _versionInfo = versionInfo ?? throw new ArgumentNullException(nameof(versionInfo));
        _logger = logger;
        _allowDevManifest = allowDevManifest;
        _manifestUrl = manifestUrl;
        UpdatesDirectory = Path.GetFullPath(updatesDirectory);
        _ownsHttpClient = httpClient == null;
        _httpClient = httpClient ?? CreateHardenedHttpClient();
        _currentStatus = new AppUpdateStatus(
            Stage: AppUpdateStage.Idle,
            CurrentVersion: _versionInfo.CurrentVersion,
            Message: "Chưa kiểm tra cập nhật");
    }

    public static string GetDefaultUpdatesDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Flama", "Audio", "updates");
    }

    internal static HttpClient CreateHardenedHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };

        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("FlamaAudio-Updater/1.0");
        return client;
    }

    public async Task<AppUpdateStatus> CheckAndDownloadUpdateAsync(bool userInitiated = false, CancellationToken ct = default)
    {
        await _updateGate.WaitAsync(ct).ConfigureAwait(false);
        string? partPath = null;

        try
        {
            if (!string.IsNullOrWhiteSpace(_manifestUrlWarning))
            {
                _logger?.LogWarning("{Warning}", _manifestUrlWarning);
            }

            Directory.CreateDirectory(UpdatesDirectory);

            PublishStatus(new AppUpdateStatus(
                Stage: AppUpdateStage.Checking,
                CurrentVersion: _versionInfo.CurrentVersion,
                Message: "Đang kiểm tra bản cập nhật mới...",
                Detail: _manifestUrl,
                Percent: -1,
                CheckedAt: DateTimeOffset.UtcNow));

            TimeSpan manifestTimeout = TimeSpan.FromSeconds(userInitiated ? 15 : 8);
            ReleaseManifest? manifest = await FetchManifestAsync(_manifestUrl, manifestTimeout, ct).ConfigureAwait(false);
            if (!ValidateManifest(manifest, _manifestUrl, _allowDevManifest, out string manifestError))
            {
                throw new InvalidOperationException(manifestError);
            }

            string latestVersion = NormalizeManifestVersion(manifest!.Version!);
            if (!AppVersionInfo.IsNewerVersion(_versionInfo.CurrentVersion, latestVersion))
            {
                return PublishStatus(new AppUpdateStatus(
                    Stage: AppUpdateStage.UpToDate,
                    CurrentVersion: _versionInfo.CurrentVersion,
                    LatestVersion: latestVersion,
                    Message: $"Bạn đang dùng bản mới nhất (v{_versionInfo.CurrentVersion}).",
                    Detail: manifest.PublishedAt ?? string.Empty,
                    Percent: 100,
                    CheckedAt: DateTimeOffset.UtcNow));
            }

            string expectedSha = manifest.Sha256!.Trim().ToLowerInvariant();
            string stagedPath = GetStagedExecutablePath(latestVersion);
            if (IsVerifiedStagedFile(stagedPath, manifest.SizeBytes, expectedSha))
            {
                _logger?.LogInformation("Using already verified staged update v{Version} at {Path}", latestVersion, stagedPath);
                PruneOldStagedUpdates(stagedPath);
                return PublishStatus(new AppUpdateStatus(
                    Stage: AppUpdateStage.ReadyToApply,
                    CurrentVersion: _versionInfo.CurrentVersion,
                    LatestVersion: latestVersion,
                    Message: $"Đã sẵn sàng cập nhật lên Flama Audio v{latestVersion}",
                    Detail: FormatSizeMb(manifest.SizeBytes),
                    Percent: 100,
                    StagedExecutablePath: stagedPath,
                    ExpectedSha256: expectedSha,
                    CheckedAt: DateTimeOffset.UtcNow));
            }

            SafeDeleteFile(stagedPath);
            partPath = stagedPath + ".part";
            SafeDeleteFile(partPath);

            string? primaryUrl = IsAllowedDownloadUrl(manifest.DownloadUrl, _manifestUrl, _allowDevManifest)
                ? manifest.DownloadUrl!.Trim()
                : null;
            string? fallbackUrl = IsAllowedDownloadUrl(manifest.LatestUrl, _manifestUrl, _allowDevManifest)
                ? manifest.LatestUrl!.Trim()
                : null;

            await DownloadWithFallbackAsync(primaryUrl, fallbackUrl, partPath, latestVersion, manifest.SizeBytes, ct)
                .ConfigureAwait(false);

            PublishStatus(new AppUpdateStatus(
                Stage: AppUpdateStage.Verifying,
                CurrentVersion: _versionInfo.CurrentVersion,
                LatestVersion: latestVersion,
                Message: $"Đang kiểm tra toàn vẹn bản v{latestVersion}...",
                Detail: "SHA-256 & PE header",
                Percent: 100,
                CheckedAt: DateTimeOffset.UtcNow));

            if (!IsValidPeHeader(partPath))
            {
                throw new InvalidDataException("Tệp tải về không phải tệp thực thi Windows (.exe) hợp lệ.");
            }

            string actualSha = ComputeFileSha256(partPath);
            if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Mã SHA-256 của tệp cập nhật không khớp manifest.");
            }

            File.Move(partPath, stagedPath, overwrite: true);
            PruneOldStagedUpdates(stagedPath);

            _logger?.LogInformation("Downloaded and verified Flama Audio v{Version} to {Path}", latestVersion, stagedPath);
            return PublishStatus(new AppUpdateStatus(
                Stage: AppUpdateStage.ReadyToApply,
                CurrentVersion: _versionInfo.CurrentVersion,
                LatestVersion: latestVersion,
                Message: $"Bản cập nhật v{latestVersion} đã tải xong và sẵn sàng cài đặt.",
                Detail: FormatSizeMb(manifest.SizeBytes),
                Percent: 100,
                StagedExecutablePath: stagedPath,
                ExpectedSha256: expectedSha,
                CheckedAt: DateTimeOffset.UtcNow));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Update check/download failed (userInitiated={UserInitiated})", userInitiated);
            return PublishStatus(new AppUpdateStatus(
                Stage: AppUpdateStage.Error,
                CurrentVersion: _versionInfo.CurrentVersion,
                Message: "Không thể kiểm tra hoặc tải bản cập nhật.",
                Detail: ex.Message,
                Percent: -1,
                CheckedAt: DateTimeOffset.UtcNow));
        }
        finally
        {
            if (partPath != null)
            {
                SafeDeleteFile(partPath);
            }
            _updateGate.Release();
        }
    }

    public bool VerifyStagedUpdateReady(out string? stagedPath, out string? error)
    {
        stagedPath = null;
        AppUpdateStatus snapshot = CurrentStatus;
        if (snapshot.Stage != AppUpdateStage.ReadyToApply || string.IsNullOrWhiteSpace(snapshot.StagedExecutablePath))
        {
            error = "Chưa có bản cập nhật nào sẵn sàng để cài đặt.";
            return false;
        }

        string candidateFull = Path.GetFullPath(snapshot.StagedExecutablePath);
        string updatesRoot = EnsureTrailingSeparator(Path.GetFullPath(UpdatesDirectory));
        if (!candidateFull.StartsWith(updatesRoot, StringComparison.OrdinalIgnoreCase))
        {
            error = "Đường dẫn tệp cập nhật nằm ngoài thư mục staging hợp lệ.";
            return false;
        }

        if (!File.Exists(candidateFull))
        {
            error = "Không tìm thấy tệp cập nhật đã tải.";
            return false;
        }

        if (!IsValidPeHeader(candidateFull))
        {
            error = "Tệp cập nhật không có chữ ký PE (.exe) hợp lệ.";
            return false;
        }

        if (!IsValidSha256Hex(snapshot.ExpectedSha256))
        {
            error = "Thiếu mã SHA-256 kiểm chứng cho bản cập nhật.";
            return false;
        }

        string actualSha = ComputeFileSha256(candidateFull);
        if (!string.Equals(actualSha, snapshot.ExpectedSha256!.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            error = "Tệp cập nhật đã bị thay đổi hoặc hỏng (SHA-256 không khớp).";
            return false;
        }

        stagedPath = candidateFull;
        error = null;
        return true;
    }

    public string GetStagedExecutablePath(string version)
    {
        string safeVersion = SanitizePathSegment(version);
        return Path.Combine(UpdatesDirectory, $"FlamaAudio-Portable-v{safeVersion}.exe");
    }

    internal static bool IsDevManifestAllowed()
    {
#if DEBUG
        return string.Equals(
            Environment.GetEnvironmentVariable("FLAMA_AUDIO_ALLOW_DEV_MANIFEST")?.Trim(),
            "1",
            StringComparison.Ordinal);
#else
        return false;
#endif
    }

    internal static string ResolveManifestUrl(bool allowDevManifest, out string? warning)
    {
#if DEBUG
        string? rawUrl = Environment.GetEnvironmentVariable("FLAMA_AUDIO_MANIFEST_URL");
        if (!string.IsNullOrWhiteSpace(rawUrl))
        {
            if (TryValidateManifestUrl(rawUrl, allowDevManifest, out string? validated, out string? reason))
            {
                warning = null;
                return validated!;
            }

            warning = $"[SECURITY] Rejected untrusted FLAMA_AUDIO_MANIFEST_URL: {reason}";
            return DefaultManifestUrl;
        }
#endif
        warning = null;
        return DefaultManifestUrl;
    }

    internal static bool IsAllowedManifestUrl(string? candidateUrl, bool allowDevManifest = false) =>
        TryValidateManifestUrl(candidateUrl, allowDevManifest, out _, out _);

    internal static bool TryValidateManifestUrl(
        string? candidateUrl,
        bool allowDevManifest,
        out string? validatedUrl,
        out string? rejectionReason)
    {
        validatedUrl = null;
        if (!TryCreateSafeUri(candidateUrl, out Uri? uri, out rejectionReason))
        {
            return false;
        }

        if (IsTrustedReleaseOrigin(uri!))
        {
            validatedUrl = uri!.AbsoluteUri;
            rejectionReason = null;
            return true;
        }

#if DEBUG
        if (allowDevManifest && IsLoopbackOrigin(uri!))
        {
            validatedUrl = uri!.AbsoluteUri;
            rejectionReason = null;
            return true;
        }
#endif

        rejectionReason = $"Untrusted manifest origin: {uri!.GetLeftPart(UriPartial.Authority)}";
        return false;
    }

    internal static bool IsAllowedDownloadUrl(string? url, string? manifestUrl = null, bool allowDevManifest = false)
    {
        if (!TryCreateSafeUri(url, out Uri? uri, out _))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(manifestUrl))
        {
            if (!IsAllowedManifestUrl(manifestUrl, allowDevManifest) ||
                !TryCreateSafeUri(manifestUrl, out Uri? manifestUri, out _))
            {
                return false;
            }

#if DEBUG
            if (allowDevManifest && IsLoopbackOrigin(manifestUri!))
            {
                return IsSameOrigin(uri!, manifestUri!) || IsTrustedReleaseOrigin(uri!);
            }
#endif

            return (string.Equals(uri!.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                    IsSameOrigin(uri, manifestUri!))
                || IsTrustedReleaseOrigin(uri!);
        }

        return IsTrustedReleaseOrigin(uri!);
    }

    internal static bool ValidateManifest(ReleaseManifest? manifest, string? manifestUrl, bool allowDevManifest, out string error)
    {
        if (manifest == null || string.IsNullOrWhiteSpace(manifest.Version))
        {
            error = "Manifest thiếu phiên bản phát hành.";
            return false;
        }

        if (!AppVersionInfo.TryParseSemVer(manifest.Version, out _))
        {
            error = $"Phiên bản trong manifest không đúng chuẩn SemVer: '{manifest.Version}'.";
            return false;
        }

        if (!IsValidSha256Hex(manifest.Sha256))
        {
            error = "Manifest thiếu hoặc sai định dạng SHA-256.";
            return false;
        }

        if (manifest.SizeBytes <= 0 || manifest.SizeBytes > MaxDownloadSizeBytes)
        {
            error = "Kích thước tệp trong manifest không hợp lệ.";
            return false;
        }

        if (!IsValidExeBasename(manifest.Filename))
        {
            error = "Tên tệp thực thi trong manifest không hợp lệ (chỉ chấp nhận tệp .exe hợp lệ).";
            return false;
        }

        bool hasPrimary = !string.IsNullOrWhiteSpace(manifest.DownloadUrl);
        bool hasFallback = !string.IsNullOrWhiteSpace(manifest.LatestUrl);
        if (!hasPrimary && !hasFallback)
        {
            error = "Manifest thiếu URL tải xuống.";
            return false;
        }

        if (hasPrimary && !IsAllowedDownloadUrl(manifest.DownloadUrl, manifestUrl, allowDevManifest))
        {
            error = "URL download_url trong manifest không thuộc nguồn tin cậy.";
            return false;
        }

        if (hasFallback && !IsAllowedDownloadUrl(manifest.LatestUrl, manifestUrl, allowDevManifest))
        {
            error = "URL latest_url trong manifest không thuộc nguồn tin cậy.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    internal static async Task<HttpResponseMessage> SendWithValidatedRedirectsAsync(
        HttpClient client,
        string initialUrl,
        Func<string, bool> isAllowedUrl,
        HttpCompletionOption completionOption,
        bool noCache,
        CancellationToken ct,
        int maxRedirects = MaxRedirects)
    {
        if (!isAllowedUrl(initialUrl))
        {
            throw new InvalidOperationException($"URL không được phép: {initialUrl}");
        }

        Uri currentUri = new Uri(initialUrl.Trim(), UriKind.Absolute);

        for (int hops = 0; ; hops++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            if (noCache)
            {
                req.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            }

            HttpResponseMessage resp = await client.SendAsync(req, completionOption, ct).ConfigureAwait(false);
            int code = (int)resp.StatusCode;
            bool isRedirect = code == 301 || code == 302 || code == 303 || code == 307 || code == 308;
            if (!isRedirect)
            {
                return resp;
            }

            Uri? location = resp.Headers.Location;
            resp.Dispose();

            if (location == null)
            {
                throw new InvalidOperationException("Máy chủ chuyển hướng nhưng thiếu header Location.");
            }

            if (hops >= maxRedirects)
            {
                throw new InvalidOperationException("Vượt quá số lần chuyển hướng HTTP cho phép.");
            }

            Uri nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);

            if (string.Equals(currentUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(nextUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Chặn chuyển hướng hạ cấp giao thức từ HTTPS xuống HTTP.");
            }

            if (!isAllowedUrl(nextUri.AbsoluteUri))
            {
                throw new InvalidOperationException($"Chặn chuyển hướng tới nguồn không tin cậy: {nextUri.GetLeftPart(UriPartial.Authority)}");
            }

            currentUri = nextUri;
        }
    }

    internal static bool IsValidSha256Hex(string? sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256))
        {
            return false;
        }

        string trimmed = sha256!.Trim();
        if (trimmed.Length != 64)
        {
            return false;
        }

        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            bool hex = (c >= '0' && c <= '9')
                || (c >= 'a' && c <= 'f')
                || (c >= 'A' && c <= 'F');
            if (!hex)
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsValidExeBasename(string? filename)
    {
        if (string.IsNullOrWhiteSpace(filename))
        {
            return false;
        }

        string trimmed = filename!.Trim();
        if (trimmed.Length > 128
            || trimmed.IndexOf('/') >= 0
            || trimmed.IndexOf('\\') >= 0
            || trimmed.IndexOf(':') >= 0
            || trimmed.Contains("..", StringComparison.Ordinal)
            || !string.Equals(Path.GetFileName(trimmed), trimmed, StringComparison.Ordinal)
            || !trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    internal static bool IsValidPeHeader(string filePath)
    {
        try
        {
            using var fs = File.OpenRead(filePath);
            if (fs.Length < 2)
            {
                return false;
            }

            Span<byte> magic = stackalloc byte[2];
            int read = fs.Read(magic);
            return read == 2 && magic[0] == (byte)'M' && magic[1] == (byte)'Z';
        }
        catch
        {
            return false;
        }
    }

    internal static string ComputeFileSha256(string filePath)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(filePath);
        byte[] hash = sha.ComputeHash(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private async Task<ReleaseManifest?> FetchManifestAsync(string manifestUrl, TimeSpan timeout, CancellationToken ct)
    {
        if (!IsAllowedManifestUrl(manifestUrl, _allowDevManifest))
        {
            throw new InvalidOperationException("URL manifest không hợp lệ hoặc không thuộc nguồn tin cậy.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        using HttpResponseMessage resp = await SendWithValidatedRedirectsAsync(
            _httpClient,
            manifestUrl,
            candidate => IsAllowedManifestUrl(candidate, _allowDevManifest),
            HttpCompletionOption.ResponseHeadersRead,
            noCache: true,
            timeoutCts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        long? contentLength = resp.Content.Headers.ContentLength;
        if (contentLength.HasValue && contentLength.Value > MaxManifestBytes)
        {
            throw new InvalidOperationException($"Kích thước manifest vượt giới hạn ({MaxManifestBytes} bytes).");
        }

        using Stream stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
        using var ms = new MemoryStream();
        byte[] buffer = new byte[16384];
        int totalRead = 0;

        while (true)
        {
            int read = await stream.ReadAsync(buffer, timeoutCts.Token).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            totalRead += read;
            if (totalRead > MaxManifestBytes)
            {
                throw new InvalidOperationException($"Kích thước manifest vượt giới hạn ({MaxManifestBytes} bytes).");
            }

            ms.Write(buffer, 0, read);
        }

        string json = Encoding.UTF8.GetString(ms.ToArray());
        return JsonSerializer.Deserialize<ReleaseManifest>(json, JsonOptions);
    }

    private async Task DownloadWithFallbackAsync(
        string? primaryUrl,
        string? fallbackUrl,
        string destPath,
        string version,
        long manifestSizeBytes,
        CancellationToken ct)
    {
        Exception? lastErr = null;
        string?[] urls = { primaryUrl, fallbackUrl };

        foreach (string? url in urls)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            try
            {
                await DownloadFileAsync(url!, destPath, version, manifestSizeBytes, ct).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastErr = ex;
                _logger?.LogWarning(ex, "Failed downloading Flama Audio v{Version} from {Url}", version, url);
                SafeDeleteFile(destPath);
            }
        }

        throw new InvalidOperationException(
            $"Không thể tải bản cập nhật v{version}: {lastErr?.Message ?? "Lỗi không xác định"}");
    }

    private async Task DownloadFileAsync(
        string url,
        string destPath,
        string version,
        long manifestSizeBytes,
        CancellationToken ct)
    {
        if (manifestSizeBytes <= 0 || manifestSizeBytes > MaxDownloadSizeBytes)
        {
            throw new InvalidOperationException("Kích thước gói cập nhật trong manifest không hợp lệ.");
        }

        using var downloadTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        downloadTimeoutCts.CancelAfter(TimeSpan.FromMinutes(10));

        using HttpResponseMessage resp = await SendWithValidatedRedirectsAsync(
            _httpClient,
            url,
            candidate => IsAllowedDownloadUrl(candidate, _manifestUrl, _allowDevManifest),
            HttpCompletionOption.ResponseHeadersRead,
            noCache: false,
            downloadTimeoutCts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        long? contentLength = resp.Content.Headers.ContentLength;
        if (contentLength.HasValue && (contentLength.Value <= 0 || contentLength.Value > MaxDownloadSizeBytes || contentLength.Value != manifestSizeBytes))
        {
            throw new InvalidOperationException(
                $"Dung lượng Content-Length không khớp manifest ({contentLength.Value} != {manifestSizeBytes} bytes).");
        }

        long totalBytes = contentLength ?? manifestSizeBytes;
        byte[] buffer = new byte[81920];
        long totalRead = 0;

        var sw = Stopwatch.StartNew();
        long lastReportMs = -200;

        using Stream srcStream = await resp.Content.ReadAsStreamAsync(downloadTimeoutCts.Token).ConfigureAwait(false);
        using var dstStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        while (true)
        {
            int read = await srcStream.ReadAsync(buffer, downloadTimeoutCts.Token).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            if (totalRead + read > manifestSizeBytes || totalRead + read > MaxDownloadSizeBytes)
            {
                throw new InvalidOperationException("Dung lượng tải về vượt quá kích thước khai báo trong manifest.");
            }

            await dstStream.WriteAsync(buffer.AsMemory(0, read), downloadTimeoutCts.Token).ConfigureAwait(false);
            totalRead += read;

            long elapsedMs = sw.ElapsedMilliseconds;
            if (elapsedMs - lastReportMs >= 120)
            {
                lastReportMs = elapsedMs;
                ReportDownloadProgress(version, totalRead, totalBytes, elapsedMs);
            }
        }

        await dstStream.FlushAsync(downloadTimeoutCts.Token).ConfigureAwait(false);
        if (totalRead != manifestSizeBytes)
        {
            throw new InvalidOperationException(
                $"Kích thước tệp tải về không khớp manifest ({totalRead} != {manifestSizeBytes} bytes).");
        }

        ReportDownloadProgress(version, totalRead, totalBytes, Math.Max(1, sw.ElapsedMilliseconds));
    }

    private void ReportDownloadProgress(string version, long downloadedBytes, long totalBytes, long elapsedMs)
    {
        double downloadedMb = downloadedBytes / (1024.0 * 1024.0);
        double totalMb = totalBytes / (1024.0 * 1024.0);
        double speedMbPerSec = elapsedMs > 50 ? downloadedMb / (elapsedMs / 1000.0) : 0;
        int percent = totalBytes > 0 ? Math.Clamp((int)(downloadedBytes * 100L / totalBytes), 0, 100) : -1;

        PublishStatus(new AppUpdateStatus(
            Stage: AppUpdateStage.Downloading,
            CurrentVersion: _versionInfo.CurrentVersion,
            LatestVersion: version,
            Message: $"Đang tải Flama Audio v{version}...",
            Detail: $"{downloadedMb:F1} / {totalMb:F1} MB ({percent}%) • {speedMbPerSec:F1} MB/s",
            Percent: percent,
            CheckedAt: DateTimeOffset.UtcNow));
    }

    private void PruneOldStagedUpdates(string keepPath)
    {
        try
        {
            if (!Directory.Exists(UpdatesDirectory))
            {
                return;
            }

            string normalizedKeep = Path.GetFullPath(keepPath);
            foreach (string file in Directory.EnumerateFiles(UpdatesDirectory, "FlamaAudio-Portable-v*.exe"))
            {
                string full = Path.GetFullPath(file);
                if (!string.Equals(full, normalizedKeep, StringComparison.OrdinalIgnoreCase))
                {
                    SafeDeleteFile(full);
                }
            }
        }
        catch
        {
        }
    }

    private static bool IsVerifiedStagedFile(string filePath, long expectedSizeBytes, string expectedSha256)
    {
        try
        {
            var info = new FileInfo(filePath);
            return info.Exists
                && info.Length == expectedSizeBytes
                && IsValidPeHeader(filePath)
                && string.Equals(ComputeFileSha256(filePath), expectedSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private AppUpdateStatus PublishStatus(AppUpdateStatus status)
    {
        lock (_statusLock)
        {
            _currentStatus = status;
        }

        StatusChanged?.Invoke(this, status);
        return status;
    }

    private static bool TryCreateSafeUri(string? url, out Uri? uri, out string? rejectionReason)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(url))
        {
            rejectionReason = "URL is empty.";
            return false;
        }

        string trimmed = url!.Trim();
        if (trimmed.IndexOf('\\') >= 0)
        {
            rejectionReason = "URL must not contain backslashes.";
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? parsed) || !parsed.IsAbsoluteUri)
        {
            rejectionReason = "URL is not a valid absolute URI.";
            return false;
        }

        if (!string.IsNullOrEmpty(parsed.UserInfo) || parsed.Authority.IndexOf('@') >= 0)
        {
            rejectionReason = "URL must not contain UserInfo.";
            return false;
        }

        if (parsed.Port <= 0 || string.IsNullOrWhiteSpace(parsed.DnsSafeHost))
        {
            rejectionReason = "URL host or port is invalid.";
            return false;
        }

        uri = parsed;
        rejectionReason = null;
        return true;
    }

    private static bool IsTrustedReleaseOrigin(Uri uri)
    {
        return string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && uri.IsDefaultPort
            && TrustedReleaseHosts.Any(h => string.Equals(uri.IdnHost, h, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsLoopbackOrigin(Uri uri)
    {
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string host = uri.DnsSafeHost.Trim().Trim('[', ']');
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(host, out IPAddress? ip) && IPAddress.IsLoopback(ip);
    }

    private static bool IsSameOrigin(Uri a, Uri b)
    {
        return string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.DnsSafeHost, b.DnsSafeHost, StringComparison.OrdinalIgnoreCase)
            && a.Port == b.Port;
    }

    private static string NormalizeManifestVersion(string rawVersion)
    {
        string trimmed = rawVersion.Trim();
        return trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase)
            ? trimmed.Substring(1)
            : trimmed;
    }

    private static string SanitizePathSegment(string value)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var cleaned = new char[value.Length];
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            cleaned[i] = Array.IndexOf(invalid, c) >= 0 || c == '/' || c == '\\' ? '_' : c;
        }

        string result = new string(cleaned).Trim();
        return string.IsNullOrEmpty(result) ? "unknown" : result;
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;

    private static string FormatSizeMb(long bytes) =>
        $"{bytes / (1024.0 * 1024.0):F1} MB";

    private static void SafeDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
        _updateGate.Dispose();
    }
}
