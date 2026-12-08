using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Flama.Audio.Core.Models;
using Flama.Audio.Infrastructure.Services;
using Xunit;

namespace Flama.Audio.Tests;

public class AppUpdateServiceTests
{
    private static byte[] MakePePayload(string suffix = "flama-audio-binary")
    {
        byte[] suffixBytes = Encoding.UTF8.GetBytes(suffix);
        var payload = new byte[Math.Max(128, 2 + suffixBytes.Length)];
        payload[0] = (byte)'M';
        payload[1] = (byte)'Z';
        Buffer.BlockCopy(suffixBytes, 0, payload, 2, suffixBytes.Length);
        return payload;
    }

    private static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string MakeManifestJson(
        string version,
        string sha256,
        long sizeBytes,
        string filename = "FlamaAudio-Portable.exe",
        string downloadUrl = "https://api.flama.vn/api/download/flama-audio?v=1.3.1",
        string latestUrl = "https://api.flama.vn/api/download/flama-audio")
    {
        return JsonSerializer.Serialize(new
        {
            name = "Flama Audio",
            version,
            tag = $"v{version}",
            platform = "win-x64",
            filename,
            download_url = downloadUrl,
            latest_url = latestUrl,
            sha256,
            size_bytes = sizeBytes,
            published_at = "2026-12-08T12:00:00Z"
        });
    }

    [Theory]
    [InlineData("1.3.0", "1.3.1", true)]
    [InlineData("1.3.0-rc.1", "1.3.0", true)]
    [InlineData("1.3.0-alpha.1", "1.3.0-alpha.2", true)]
    [InlineData("1.3.0", "1.3.0", false)]
    [InlineData("1.3.0", "1.3.0+abc1234", false)]
    [InlineData("1.3.0", "1.2.9", false)]
    [InlineData("1.3.0", "1.3.0-rc.1", false)]
    [InlineData("invalid", "1.3.1", false)]
    [InlineData("1.3.0", "not-semver", false)]
    public void IsNewerVersion_EnforcesSemVerAndBlocksDowngrades(string current, string candidate, bool expected)
    {
        Assert.Equal(expected, AppVersionInfo.IsNewerVersion(current, candidate));
    }

    [Fact]
    public void AppVersionInfo_NormalizesBuildMetadataSuffix()
    {
        var info = new AppVersionInfo("1.3.0+deadbeef");
        Assert.Equal("1.3.0", info.CurrentVersion);
        Assert.Equal("1.3.0", AppVersionInfo.FromAssembly(null).CurrentVersion);
        Assert.Equal("1.0.0", AppVersionInfo.FromAssembly(typeof(AppVersionInfo).Assembly).CurrentVersion);
    }

    [Theory]
    [InlineData("https://api.flama.vn/api/download/flama-audio/latest.json", false, true)]
    [InlineData("https://media.flama.vn/releases/flama-audio/latest.json", false, true)]
    [InlineData("http://api.flama.vn/api/download/flama-audio/latest.json", false, false)]
    [InlineData("https://api.flama.vn:8443/api/download/flama-audio/latest.json", false, false)]
    [InlineData("https://user:pass@api.flama.vn/api/download/flama-audio/latest.json", false, false)]
    [InlineData("https://evil.example/latest.json", false, false)]
    [InlineData("https://api.flama.vn/api\\latest.json", false, false)]
    [InlineData("http://127.0.0.1:4789/latest.json", false, false)]
    public void TrustedOriginValidation_RejectsUntrustedOrMalformedUrls(string url, bool allowDev, bool expected)
    {
        Assert.Equal(expected, AppUpdateService.IsAllowedManifestUrl(url, allowDev));
        Assert.Equal(expected, AppUpdateService.IsAllowedDownloadUrl(url, null, allowDev));
    }

    [Fact]
    public async Task RedirectGuard_RejectsDowngradeToHttpAndUntrustedTargets()
    {
        using var downgradeClient = new HttpClient(new StubHttpMessageHandler(req =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("http://api.flama.vn/api/download/flama-audio");
            return resp;
        }));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AppUpdateService.SendWithValidatedRedirectsAsync(
                downgradeClient,
                AppUpdateService.DefaultManifestUrl,
                url => AppUpdateService.IsAllowedDownloadUrl(url, AppUpdateService.DefaultManifestUrl, allowDevManifest: false),
                HttpCompletionOption.ResponseHeadersRead,
                noCache: true,
                CancellationToken.None));

        using var untrustedRedirectClient = new HttpClient(new StubHttpMessageHandler(req =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("https://evil.example/payload.exe");
            return resp;
        }));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AppUpdateService.SendWithValidatedRedirectsAsync(
                untrustedRedirectClient,
                AppUpdateService.DefaultManifestUrl,
                url => AppUpdateService.IsAllowedDownloadUrl(url, AppUpdateService.DefaultManifestUrl, allowDevManifest: false),
                HttpCompletionOption.ResponseHeadersRead,
                noCache: true,
                CancellationToken.None));

        using var tooManyRedirectsClient = new HttpClient(new StubHttpMessageHandler(req =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("https://media.flama.vn/releases/flama-audio/latest.json");
            return resp;
        }));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AppUpdateService.SendWithValidatedRedirectsAsync(
                tooManyRedirectsClient,
                AppUpdateService.DefaultManifestUrl,
                url => AppUpdateService.IsAllowedManifestUrl(url, allowDevManifest: false),
                HttpCompletionOption.ResponseHeadersRead,
                noCache: true,
                CancellationToken.None));
    }

    [Fact]
    public void ValidateManifest_RejectsUnsafeFilenamesAndInvalidFields()
    {
        string sha = new string('a', 64);

        var traversal = new ReleaseManifest
        {
            Version = "1.3.1",
            Sha256 = sha,
            SizeBytes = 1024,
            Filename = "..\\FlamaAudio.exe",
            DownloadUrl = "https://api.flama.vn/api/download/flama-audio"
        };
        Assert.False(AppUpdateService.ValidateManifest(traversal, AppUpdateService.DefaultManifestUrl, false, out _));

        var nonExe = new ReleaseManifest
        {
            Version = "1.3.1",
            Sha256 = sha,
            SizeBytes = 1024,
            Filename = "FlamaAudio.bat",
            DownloadUrl = "https://api.flama.vn/api/download/flama-audio"
        };
        Assert.False(AppUpdateService.ValidateManifest(nonExe, AppUpdateService.DefaultManifestUrl, false, out _));

        var zeroSize = new ReleaseManifest
        {
            Version = "1.3.1",
            Sha256 = sha,
            SizeBytes = 0,
            Filename = "FlamaAudio-Portable.exe",
            DownloadUrl = "https://api.flama.vn/api/download/flama-audio"
        };
        Assert.False(AppUpdateService.ValidateManifest(zeroSize, AppUpdateService.DefaultManifestUrl, false, out _));

        var badSha = new ReleaseManifest
        {
            Version = "1.3.1",
            Sha256 = "not-sha256",
            SizeBytes = 1024,
            Filename = "FlamaAudio-Portable.exe",
            DownloadUrl = "https://api.flama.vn/api/download/flama-audio"
        };
        Assert.False(AppUpdateService.ValidateManifest(badSha, AppUpdateService.DefaultManifestUrl, false, out _));

        var valid = new ReleaseManifest
        {
            Version = "1.3.1",
            Sha256 = sha,
            SizeBytes = 1024,
            Filename = "FlamaAudio-Portable.exe",
            DownloadUrl = "https://media.flama.vn/releases/flama-audio/FlamaAudio-Portable.exe"
        };
        Assert.True(AppUpdateService.ValidateManifest(valid, AppUpdateService.DefaultManifestUrl, false, out _));
    }

    [Fact]
    public async Task CheckAndDownloadUpdateAsync_DownloadsVerifiesCachesAndPrunes()
    {
        string updatesDir = Path.Combine(Path.GetTempPath(), "flama-audio-update-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(updatesDir);
        try
        {
            string oldStaged = Path.Combine(updatesDir, "FlamaAudio-Portable-v1.3.0.exe");
            await File.WriteAllBytesAsync(oldStaged, MakePePayload("old-1.3.0"));

            byte[] payload = MakePePayload("flama-audio-1.3.1");
            string sha = Sha256Hex(payload);
            string manifestJson = MakeManifestJson("1.3.1", sha, payload.Length);

            int binaryFetchCount = 0;
            using var client = new HttpClient(new StubHttpMessageHandler(req =>
            {
                if (req.RequestUri!.AbsoluteUri.EndsWith("/latest.json", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(manifestJson, Encoding.UTF8, "application/json")
                    };
                }

                binaryFetchCount++;
                var content = new ByteArrayContent(payload);
                content.Headers.ContentLength = payload.Length;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }));

            var service = new AppUpdateService(
                new AppVersionInfo("1.3.0"),
                client,
                AppUpdateService.DefaultManifestUrl,
                updatesDir,
                allowDevManifest: false);

            var status = await service.CheckAndDownloadUpdateAsync(userInitiated: true);
            Assert.Equal(AppUpdateStage.ReadyToApply, status.Stage);
            Assert.Equal("1.3.1", status.LatestVersion);
            Assert.Equal(sha, status.ExpectedSha256);
            Assert.True(File.Exists(status.StagedExecutablePath!));
            Assert.False(File.Exists(oldStaged));
            Assert.False(File.Exists(status.StagedExecutablePath + ".part"));
            Assert.Equal(1, binaryFetchCount);
            Assert.True(service.VerifyStagedUpdateReady(out string? readyPath, out string? error), error);
            Assert.Equal(status.StagedExecutablePath, readyPath);

            // Second check hits verified staged cache without re-downloading EXE
            var cachedStatus = await service.CheckAndDownloadUpdateAsync(userInitiated: true);
            Assert.Equal(AppUpdateStage.ReadyToApply, cachedStatus.Stage);
            Assert.Equal(1, binaryFetchCount);
        }
        finally
        {
            if (Directory.Exists(updatesDir))
            {
                Directory.Delete(updatesDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CheckAndDownloadUpdateAsync_UpToDateAndOfflineFailOpen()
    {
        string updatesDir = Path.Combine(Path.GetTempPath(), "flama-audio-uptodate-" + Guid.NewGuid().ToString("N"));
        try
        {
            byte[] payload = MakePePayload();
            string manifestJson = MakeManifestJson("1.3.0", Sha256Hex(payload), payload.Length);
            bool downloadedBinary = false;

            using var upToDateClient = new HttpClient(new StubHttpMessageHandler(req =>
            {
                if (!req.RequestUri!.AbsoluteUri.EndsWith("/latest.json", StringComparison.Ordinal))
                {
                    downloadedBinary = true;
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(manifestJson, Encoding.UTF8, "application/json")
                };
            }));

            var upToDateSvc = new AppUpdateService(
                new AppVersionInfo("1.3.0"),
                upToDateClient,
                AppUpdateService.DefaultManifestUrl,
                updatesDir,
                allowDevManifest: false);

            var upToDateStatus = await upToDateSvc.CheckAndDownloadUpdateAsync();
            Assert.Equal(AppUpdateStage.UpToDate, upToDateStatus.Stage);
            Assert.False(downloadedBinary);

            using var offlineClient = new HttpClient(new StubHttpMessageHandler(_ =>
                throw new HttpRequestException("Offline")));

            var offlineSvc = new AppUpdateService(
                new AppVersionInfo("1.3.0"),
                offlineClient,
                AppUpdateService.DefaultManifestUrl,
                updatesDir,
                allowDevManifest: false);

            var offlineStatus = await offlineSvc.CheckAndDownloadUpdateAsync();
            Assert.Equal(AppUpdateStage.Error, offlineStatus.Stage);
        }
        finally
        {
            if (Directory.Exists(updatesDir))
            {
                Directory.Delete(updatesDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CheckAndDownloadUpdateAsync_RejectsCorruptShaWrongSizeAndNonPePayload()
    {
        string updatesDir = Path.Combine(Path.GetTempPath(), "flama-audio-badbin-" + Guid.NewGuid().ToString("N"));
        try
        {
            byte[] peBytes = MakePePayload("good-pe");
            string wrongShaManifest = MakeManifestJson("1.3.1", new string('f', 64), peBytes.Length);
            using var badShaClient = new HttpClient(new StubHttpMessageHandler(req =>
            {
                if (req.RequestUri!.AbsoluteUri.EndsWith("/latest.json", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(wrongShaManifest, Encoding.UTF8, "application/json")
                    };
                }
                var c = new ByteArrayContent(peBytes);
                c.Headers.ContentLength = peBytes.Length;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = c };
            }));

            var svc1 = new AppUpdateService(new AppVersionInfo("1.3.0"), badShaClient, AppUpdateService.DefaultManifestUrl, updatesDir, false);
            var st1 = await svc1.CheckAndDownloadUpdateAsync();
            Assert.Equal(AppUpdateStage.Error, st1.Stage);
            Assert.False(File.Exists(svc1.GetStagedExecutablePath("1.3.1")));
            Assert.False(File.Exists(svc1.GetStagedExecutablePath("1.3.1") + ".part"));

            byte[] nonPeBytes = Encoding.UTF8.GetBytes("NOT-AN-EXE-HEADER-" + new string('x', 120));
            string nonPeManifest = MakeManifestJson("1.3.2", Sha256Hex(nonPeBytes), nonPeBytes.Length);
            using var nonPeClient = new HttpClient(new StubHttpMessageHandler(req =>
            {
                if (req.RequestUri!.AbsoluteUri.EndsWith("/latest.json", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(nonPeManifest, Encoding.UTF8, "application/json")
                    };
                }
                var c = new ByteArrayContent(nonPeBytes);
                c.Headers.ContentLength = nonPeBytes.Length;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = c };
            }));

            var svc2 = new AppUpdateService(new AppVersionInfo("1.3.0"), nonPeClient, AppUpdateService.DefaultManifestUrl, updatesDir, false);
            var st2 = await svc2.CheckAndDownloadUpdateAsync();
            Assert.Equal(AppUpdateStage.Error, st2.Stage);
            Assert.False(File.Exists(svc2.GetStagedExecutablePath("1.3.2")));

            string sizeMismatchManifest = MakeManifestJson("1.3.3", Sha256Hex(peBytes), peBytes.Length + 99);
            using var badSizeClient = new HttpClient(new StubHttpMessageHandler(req =>
            {
                if (req.RequestUri!.AbsoluteUri.EndsWith("/latest.json", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(sizeMismatchManifest, Encoding.UTF8, "application/json")
                    };
                }
                var c = new ByteArrayContent(peBytes);
                c.Headers.ContentLength = peBytes.Length;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = c };
            }));

            var svc3 = new AppUpdateService(new AppVersionInfo("1.3.0"), badSizeClient, AppUpdateService.DefaultManifestUrl, updatesDir, false);
            var st3 = await svc3.CheckAndDownloadUpdateAsync();
            Assert.Equal(AppUpdateStage.Error, st3.Stage);
            Assert.False(File.Exists(svc3.GetStagedExecutablePath("1.3.3")));
        }
        finally
        {
            if (Directory.Exists(updatesDir))
            {
                Directory.Delete(updatesDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SelfUpdateApplier_ValidatesPathsSwapsAtomicallyAndCleansUpSafely()
    {
        Assert.False(SelfUpdateApplier.CanSelfReplaceExecutable(null, out _));
        Assert.False(SelfUpdateApplier.CanSelfReplaceExecutable(@"\\server\share\FlamaAudio.exe", out _));
        Assert.False(SelfUpdateApplier.CanSelfReplaceExecutable(@"C:\Program Files\dotnet\dotnet.exe", out _));
        Assert.False(SelfUpdateApplier.CanSelfReplaceExecutable(@"C:\Tools\Flama.Audio.App.dll", out _));
        Assert.True(SelfUpdateApplier.CanSelfReplaceExecutable(@"C:\Users\Học Viên\FlamaAudio-Portable.exe", out _));

        string tempRoot = Path.Combine(Path.GetTempPath(), "flama-audio-selfupdate-" + Guid.NewGuid().ToString("N"));
        string updatesDir = Path.Combine(tempRoot, "updates");
        string outsideFile = Path.Combine(tempRoot, "keep-me.txt");
        Directory.CreateDirectory(updatesDir);

        try
        {
            await File.WriteAllTextAsync(outsideFile, "do-not-delete");

            string targetExe = Path.Combine(tempRoot, "Thư mục tiếng Việt", "FlamaAudio-Portable.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(targetExe)!);
            byte[] oldBytes = MakePePayload("v1.3.0-old");
            byte[] newBytes = MakePePayload("v1.3.1-new");
            await File.WriteAllBytesAsync(targetExe, oldBytes);

            string stagedExe = Path.Combine(updatesDir, "FlamaAudio-Portable-v1.3.1.exe");
            await File.WriteAllBytesAsync(stagedExe, newBytes);

            var psi = SelfUpdateApplier.BuildApplyHelperStartInfo(stagedExe, targetExe, 999999);
            Assert.Equal(new[] { SelfUpdateApplier.ApplyUpdateFlag, SelfUpdateApplier.TargetArg, targetExe, SelfUpdateApplier.PidArg, "999999" }, psi.ArgumentList);

            string? launchedTarget = null;
            string? launchedUpdatedFrom = null;
            string? launchedOldExe = null;

            int exitCode = SelfUpdateApplier.RunApplyMode(
                psi.ArgumentList.ToArray(),
                selfExePathOverride: stagedExe,
                launchUpdatedProcess: (target, updatedFrom, oldExe) =>
                {
                    launchedTarget = target;
                    launchedUpdatedFrom = updatedFrom;
                    launchedOldExe = oldExe;
                    return true;
                });

            Assert.Equal(0, exitCode);
            Assert.Equal(targetExe, launchedTarget);
            Assert.Equal(stagedExe, launchedUpdatedFrom);
            Assert.Equal(targetExe + ".old", launchedOldExe);
            Assert.Equal(newBytes, await File.ReadAllBytesAsync(targetExe));
            Assert.Equal(oldBytes, await File.ReadAllBytesAsync(launchedOldExe!));

            await SelfUpdateApplier.CleanupAfterUpdateAsync(
                new[] { SelfUpdateApplier.UpdatedFromArg, stagedExe, SelfUpdateApplier.OldExeArg, launchedOldExe! },
                updatesDir,
                currentProcessPath: targetExe,
                initialDelayMs: 0);

            Assert.False(File.Exists(launchedOldExe));
            Assert.False(File.Exists(stagedExe));

            // Refuses to delete files outside updatesDir or non-.old backups
            await File.WriteAllTextAsync(targetExe + ".keep", "preserve");
            await SelfUpdateApplier.CleanupAfterUpdateAsync(
                new[] { SelfUpdateApplier.UpdatedFromArg, outsideFile, SelfUpdateApplier.OldExeArg, targetExe + ".keep" },
                updatesDir,
                currentProcessPath: targetExe,
                initialDelayMs: 0);

            Assert.True(File.Exists(outsideFile));
            Assert.True(File.Exists(targetExe + ".keep"));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_handler(request));
        }
    }
}
