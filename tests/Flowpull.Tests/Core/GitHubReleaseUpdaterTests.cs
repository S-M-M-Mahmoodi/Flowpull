using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Flowpull.Core.Models;
using Flowpull.Core.Persistence;
using Flowpull.Core.Updates;

namespace Flowpull.Tests.Core;

public sealed class GitHubReleaseUpdaterTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    [Fact]
    public void ParseVersion_And_IsNewerVersion_CompareSemVerAccurately()
    {
        Assert.Equal([1, 2, 3], GitHubReleaseUpdater.ParseVersion("v1.2.3"));
        Assert.Equal([0, 2, 0], GitHubReleaseUpdater.ParseVersion("0.2.0"));
        Assert.True(GitHubReleaseUpdater.IsNewerVersion("v0.3.0", "0.2.0"));
        Assert.True(GitHubReleaseUpdater.IsNewerVersion("v0.2.1", "0.2.0"));
        Assert.True(GitHubReleaseUpdater.IsNewerVersion("v1.0", "0.9.9"));
        Assert.False(GitHubReleaseUpdater.IsNewerVersion("v0.2.0", "0.2.0"));
        Assert.False(GitHubReleaseUpdater.IsNewerVersion("v0.1.9", "0.2.0"));
    }

    [Fact]
    public void IsSafeDownloadUrl_AllowsOnlyOfficialGitHubRepoAndRejectsHttpProxiesAndPrivateIps()
    {
        Assert.True(GitHubReleaseUpdater.IsSafeDownloadUrl(
            "https://github.com/S-M-M-Mahmoodi/Flowpull/releases/download/v0.3.0/Flowpull-v0.3.0-win-x64.zip", out _));
        Assert.True(GitHubReleaseUpdater.IsSafeDownloadUrl(
            "https://release-assets.githubusercontent.com/abc/def.zip", out _));
        Assert.True(GitHubReleaseUpdater.IsSafeDownloadUrl(
            "https://objects.githubusercontent.com/abc/def.exe", out _));

        Assert.False(GitHubReleaseUpdater.IsSafeDownloadUrl(
            "http://github.com/S-M-M-Mahmoodi/Flowpull/releases/download/v0.3.0/a.zip", out _));
        Assert.False(GitHubReleaseUpdater.IsSafeDownloadUrl(
            "https://gh-proxy.org/https://github.com/S-M-M-Mahmoodi/Flowpull/releases/download/v0.3.0/a.zip", out _));
        Assert.False(GitHubReleaseUpdater.IsSafeDownloadUrl(
            "https://github.com/evil-user/Flowpull/releases/download/v0.3.0/a.zip", out _));
        Assert.False(GitHubReleaseUpdater.IsSafeDownloadUrl("https://127.0.0.1/update.zip", out _));
        Assert.False(GitHubReleaseUpdater.IsSafeDownloadUrl("https://192.168.1.10/setup.exe", out _));
    }

    [Fact]
    public void DetectFlavorAndSelectReleaseAsset_HandlePortableAndInstallerModes()
    {
        var assets = new ReleaseAssetInfo[]
        {
            new("Flowpull-v0.3.0-win-x64-Setup.exe", "https://github.com/S-M-M-Mahmoodi/Flowpull/releases/download/v0.3.0/sa-setup.exe", 55_000_000, null),
            new("Flowpull-v0.3.0-win-x64-FrameworkDependent-Setup.exe", "https://github.com/S-M-M-Mahmoodi/Flowpull/releases/download/v0.3.0/fd-setup.exe", 3_600_000, null),
            new("Flowpull-v0.3.0-win-x64-standalone.zip", "https://github.com/S-M-M-Mahmoodi/Flowpull/releases/download/v0.3.0/sa.zip", 105_000_000, null),
            new("Flowpull-v0.3.0-win-x64.zip", "https://github.com/S-M-M-Mahmoodi/Flowpull/releases/download/v0.3.0/fd.zip", 2_100_000, null)
        };

        // Portable ZIP selection
        var (saZip, saZipKind) = GitHubReleaseUpdater.SelectReleaseAsset(assets, FlowpullInstallFlavor.Standalone, preferInstaller: false);
        Assert.Equal(UpdatePackageKind.Zip, saZipKind);
        Assert.Equal("Flowpull-v0.3.0-win-x64-standalone.zip", saZip?.Name);

        var (fdZip, fdZipKind) = GitHubReleaseUpdater.SelectReleaseAsset(assets, FlowpullInstallFlavor.FrameworkDependent, preferInstaller: false);
        Assert.Equal(UpdatePackageKind.Zip, fdZipKind);
        Assert.Equal("Flowpull-v0.3.0-win-x64.zip", fdZip?.Name);

        // Installer EXE selection (new symmetric naming)
        var symmetricAssets = new ReleaseAssetInfo[]
        {
            new("Flowpull-v0.3.0-win-x64-standalone-setup.exe", "https://github.com/S-M-M-Mahmoodi/Flowpull/releases/download/v0.3.0/sa-setup.exe", 55_000_000, null),
            new("Flowpull-v0.3.0-win-x64-setup.exe", "https://github.com/S-M-M-Mahmoodi/Flowpull/releases/download/v0.3.0/fd-setup.exe", 3_600_000, null),
            new("Flowpull-v0.3.0-win-x64-standalone-portable.zip", "https://github.com/S-M-M-Mahmoodi/Flowpull/releases/download/v0.3.0/sa.zip", 105_000_000, null),
            new("Flowpull-v0.3.0-win-x64-portable.zip", "https://github.com/S-M-M-Mahmoodi/Flowpull/releases/download/v0.3.0/fd.zip", 2_100_000, null)
        };
        var (saSym, saSymKind) = GitHubReleaseUpdater.SelectReleaseAsset(symmetricAssets, FlowpullInstallFlavor.Standalone, preferInstaller: true);
        Assert.Equal(UpdatePackageKind.InstallerExe, saSymKind);
        Assert.Equal("Flowpull-v0.3.0-win-x64-standalone-setup.exe", saSym?.Name);

        var (fdSym, fdSymKind) = GitHubReleaseUpdater.SelectReleaseAsset(symmetricAssets, FlowpullInstallFlavor.FrameworkDependent, preferInstaller: true);
        Assert.Equal(UpdatePackageKind.InstallerExe, fdSymKind);
        Assert.Equal("Flowpull-v0.3.0-win-x64-setup.exe", fdSym?.Name);

        // Installer EXE selection (legacy naming)
        var (saInst, saInstKind) = GitHubReleaseUpdater.SelectReleaseAsset(assets, FlowpullInstallFlavor.Standalone, preferInstaller: true);
        Assert.Equal(UpdatePackageKind.InstallerExe, saInstKind);
        Assert.Equal("Flowpull-v0.3.0-win-x64-Setup.exe", saInst?.Name);

        var (fdInst, fdInstKind) = GitHubReleaseUpdater.SelectReleaseAsset(assets, FlowpullInstallFlavor.FrameworkDependent, preferInstaller: true);
        Assert.Equal(UpdatePackageKind.InstallerExe, fdInstKind);
        Assert.Equal("Flowpull-v0.3.0-win-x64-FrameworkDependent-Setup.exe", fdInst?.Name);

        // Directory detection (shared-runtime standalone vs framework-dependent vs single-file)
        string dir = Path.Combine(Path.GetTempPath(), $"fp_flavor_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(dir);
            Assert.Equal(FlowpullInstallFlavor.Standalone, GitHubReleaseUpdater.DetectFlavorStatic(dir));
            Assert.False(GitHubReleaseUpdater.IsInstallerManagedDirectory(dir));

            File.WriteAllText(Path.Combine(dir, "Flowpull.dll"), "dll");
            File.WriteAllText(Path.Combine(dir, "unins000.exe"), "unins");
            Assert.Equal(FlowpullInstallFlavor.FrameworkDependent, GitHubReleaseUpdater.DetectFlavorStatic(dir));
            Assert.True(GitHubReleaseUpdater.IsInstallerManagedDirectory(dir));

            File.WriteAllText(Path.Combine(dir, "coreclr.dll"), "clr");
            Assert.Equal(FlowpullInstallFlavor.Standalone, GitHubReleaseUpdater.DetectFlavorStatic(dir));
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadAndStageUpdateAsync_ZipVerifiesSha256RejectsZipSlipSkipsProtectedAndBuildsRollbackScript()
    {
        string installDir = Path.Combine(Path.GetTempPath(), $"fp_upd_zip_{Guid.NewGuid():N}");
        Directory.CreateDirectory(installDir);
        string? stageRoot = null;

        try
        {
            File.WriteAllText(Path.Combine(installDir, "Flowpull.dll"), "old-dll");
            byte[] validZip = CreateZipBytes([
                ("Flowpull.exe", "new-exe"),
                ("Flowpull.dll", "new-dll"),
                ("LICENSE", "MIT"),
                ("extension/manifest.json", "{}"),
                ("extension/dist/background.js", "console.log(1);"),
                ("flowpull.db", "must-never-overwrite"),
                ("partial.flowpart", "must-never-overwrite")
            ]);
            string validDigest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(validZip));

            // 1. SHA-256 mismatch aborts safely
            using (var badHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(validZip)
            }))
            using (var updater = new GitHubReleaseUpdater(badHandler, currentVersion: "0.2.0"))
            {
                var res = await updater.DownloadAndStageUpdateAsync(
                    MakeUpdate("https://github.com/S-M-M-Mahmoodi/Flowpull/releases/download/v0.3.0/Flowpull-v0.3.0-win-x64.zip",
                        "Flowpull-v0.3.0-win-x64.zip", validZip.Length, "sha256:0000000000000000", UpdatePackageKind.Zip),
                    installDir, 1234);
                Assert.False(res.Success);
                Assert.Contains("SHA-256", res.Message, StringComparison.Ordinal);
            }

            // 2. Zip Slip rejected
            byte[] slipZip = CreateZipBytes([("Flowpull.exe", "exe"), ("../../evil.dll", "bad")]);
            using (var slipHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(slipZip)
            }))
            using (var updater = new GitHubReleaseUpdater(slipHandler, currentVersion: "0.2.0"))
            {
                var res = await updater.DownloadAndStageUpdateAsync(
                    MakeUpdate("https://github.com/S-M-M-Mahmoodi/Flowpull/releases/download/v0.3.0/Flowpull-v0.3.0-win-x64.zip",
                        "Flowpull-v0.3.0-win-x64.zip", slipZip.Length, null, UpdatePackageKind.Zip),
                    installDir, 1234);
                Assert.False(res.Success);
                Assert.Contains("Security violation", res.Message, StringComparison.Ordinal);
            }

            // 3. Valid package stages cleanly, skips protected DB/flowpart files, writes rollback script
            using (var okHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(validZip)
            }))
            using (var updater = new GitHubReleaseUpdater(okHandler, currentVersion: "0.2.0"))
            {
                var res = await updater.DownloadAndStageUpdateAsync(
                    MakeUpdate("https://github.com/S-M-M-Mahmoodi/Flowpull/releases/download/v0.3.0/Flowpull-v0.3.0-win-x64.zip",
                        "Flowpull-v0.3.0-win-x64.zip", validZip.Length, validDigest, UpdatePackageKind.Zip),
                    installDir, 54321);
                Assert.True(res.Success, res.Message);
                Assert.NotNull(res.StagingDirectory);
                Assert.NotNull(res.ApplyScriptPath);
                stageRoot = Directory.GetParent(res.StagingDirectory)?.FullName;

                Assert.Contains("Flowpull.exe", res.StagedFiles);
                Assert.Contains("LICENSE", res.StagedFiles);
                Assert.DoesNotContain(res.StagedFiles, f => f.EndsWith(".db", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(res.StagedFiles, f => f.EndsWith(".flowpart", StringComparison.OrdinalIgnoreCase));

                string script = await File.ReadAllTextAsync(res.ApplyScriptPath);
                Assert.Contains("$parentPid = 54321", script, StringComparison.Ordinal);
                Assert.Contains("_backup_updates", script, StringComparison.Ordinal);
                Assert.Contains("update_error.log", script, StringComparison.Ordinal);
                Assert.Contains("Start-Process", script, StringComparison.Ordinal);
            }
        }
        finally
        {
            try { if (stageRoot is not null && Directory.Exists(stageRoot)) Directory.Delete(stageRoot, true); } catch { }
            try { if (Directory.Exists(installDir)) Directory.Delete(installDir, true); } catch { }
        }
    }

    [Fact]
    public async Task DownloadAndStageUpdateAsync_InstallerExeVerifiesSha256AndWritesSilentLaunchScript()
    {
        string installDir = Path.Combine(Path.GetTempPath(), $"fp_upd_exe_{Guid.NewGuid():N}");
        Directory.CreateDirectory(installDir);
        string? stageRoot = null;

        try
        {
            byte[] fakeInstaller = Encoding.UTF8.GetBytes("MZ-fake-setup-binary");
            string validDigest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(fakeInstaller));

            using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(fakeInstaller)
            });
            using var updater = new GitHubReleaseUpdater(handler, currentVersion: "0.2.0");

            var res = await updater.DownloadAndStageUpdateAsync(
                MakeUpdate("https://github.com/S-M-M-Mahmoodi/Flowpull/releases/download/v0.3.0/Flowpull-v0.3.0-win-x64-FrameworkDependent-Setup.exe",
                    "Flowpull-v0.3.0-win-x64-FrameworkDependent-Setup.exe", fakeInstaller.Length, validDigest, UpdatePackageKind.InstallerExe),
                installDir, 7777);

            Assert.True(res.Success, res.Message);
            Assert.Equal(UpdatePackageKind.InstallerExe, res.PackageKind);
            Assert.NotNull(res.StagingDirectory);
            Assert.NotNull(res.ApplyScriptPath);
            stageRoot = res.StagingDirectory;

            string script = await File.ReadAllTextAsync(res.ApplyScriptPath);
            Assert.Contains("$parentPid = 7777", script, StringComparison.Ordinal);
            Assert.Contains("/SILENT", script, StringComparison.Ordinal);
            Assert.Contains("/CLOSEAPPLICATIONS", script, StringComparison.Ordinal);
            Assert.Contains("/DIR=", script, StringComparison.Ordinal);
        }
        finally
        {
            try { if (stageRoot is not null && Directory.Exists(stageRoot)) Directory.Delete(stageRoot, true); } catch { }
            try { if (Directory.Exists(installDir)) Directory.Delete(installDir, true); } catch { }
        }
    }

    [Fact]
    public async Task CheckForUpdateAsync_ParsesGitHubReleaseJsonAndHandles404()
    {
        string installDir = Path.Combine(Path.GetTempPath(), $"fp_upd_api_{Guid.NewGuid():N}");
        Directory.CreateDirectory(installDir);
        try
        {
            File.WriteAllText(Path.Combine(installDir, "Flowpull.dll"), "dll");
            File.WriteAllText(Path.Combine(installDir, "unins000.exe"), "unins");

            const string json = """
                {
                  "tag_name": "v0.3.0",
                  "name": "Flowpull v0.3.0",
                  "body": "Added auto-update support.",
                  "published_at": "2027-01-01T00:00:00Z",
                  "html_url": "https://github.com/S-M-M-Mahmoodi/Flowpull/releases/tag/v0.3.0",
                  "assets": [
                    {
                      "name": "Flowpull-v0.3.0-win-x64-FrameworkDependent-Setup.exe",
                      "browser_download_url": "https://github.com/S-M-M-Mahmoodi/Flowpull/releases/download/v0.3.0/Flowpull-v0.3.0-win-x64-FrameworkDependent-Setup.exe",
                      "size": 3600000,
                      "digest": "sha256:cccc"
                    },
                    {
                      "name": "Flowpull-v0.3.0-win-x64.zip",
                      "browser_download_url": "https://github.com/S-M-M-Mahmoodi/Flowpull/releases/download/v0.3.0/Flowpull-v0.3.0-win-x64.zip",
                      "size": 2100000,
                      "digest": "sha256:dddd"
                    }
                  ]
                }
                """;

            using (var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            }))
            using (var updater = new GitHubReleaseUpdater(handler, currentVersion: "0.2.0"))
            {
                var res = await updater.CheckForUpdateAsync(installDir);
                Assert.True(res.Success);
                Assert.True(res.HasUpdate);
                Assert.Equal("0.3.0", res.LatestVersion);
                Assert.Equal(FlowpullInstallFlavor.FrameworkDependent, res.DetectedFlavor);
                Assert.Equal(UpdatePackageKind.InstallerExe, res.PackageKind);
                Assert.Equal("Flowpull-v0.3.0-win-x64-FrameworkDependent-Setup.exe", res.AssetName);
                Assert.Equal("sha256:cccc", res.ExpectedSha256);
            }

            using (var handler404 = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)))
            using (var updater = new GitHubReleaseUpdater(handler404, currentVersion: "0.2.0"))
            {
                var res = await updater.CheckForUpdateAsync(installDir);
                Assert.True(res.Success);
                Assert.False(res.HasUpdate);
                Assert.Contains("No published releases", res.Message, StringComparison.Ordinal);
            }
        }
        finally
        {
            try { if (Directory.Exists(installDir)) Directory.Delete(installDir, true); } catch { }
        }
    }

    [Fact]
    public async Task AppSettings_CheckUpdatesOnStartup_DefaultsTrueAndRoundTrips()
    {
        Assert.True(new AppSettings().CheckUpdatesOnStartup);

        var legacy = JsonSerializer.Deserialize<AppSettings>(
            """{"defaultDownloadDirectory":"C:\\Downloads"}""",
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.NotNull(legacy);
        Assert.True(legacy!.CheckUpdatesOnStartup);

        string tempDir = Path.Combine(Path.GetTempPath(), $"fp_upd_cfg_{Guid.NewGuid():N}");
        string dbPath = Path.Combine(tempDir, "flowpull.db");
        try
        {
            Directory.CreateDirectory(tempDir);
            await using (var store = new FlowpullDbStore(dbPath, tempDir))
            {
                await store.InitializeAsync();
                var s = await store.GetSettingsAsync();
                Assert.True(s.CheckUpdatesOnStartup);
                await store.SaveSettingsAsync(s with { CheckUpdatesOnStartup = false });
            }

            await using (var reopened = new FlowpullDbStore(dbPath, tempDir))
            {
                await reopened.InitializeAsync();
                var s = await reopened.GetSettingsAsync();
                Assert.False(s.CheckUpdatesOnStartup);
            }
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static UpdateCheckResult MakeUpdate(
        string url,
        string assetName,
        long size,
        string? digest,
        UpdatePackageKind kind) => new(
        Success: true,
        HasUpdate: true,
        CurrentVersion: "0.2.0",
        LatestVersion: "0.3.0",
        TagName: "v0.3.0",
        ReleaseName: "Flowpull v0.3.0",
        ReleaseNotes: "Notes",
        PublishedAt: "2027-01-01T00:00:00Z",
        HtmlUrl: GitHubReleaseUpdater.ReleasesPageUrl,
        DownloadUrl: url,
        AssetName: assetName,
        AssetSizeBytes: size,
        ExpectedSha256: digest,
        DetectedFlavor: FlowpullInstallFlavor.FrameworkDependent,
        PackageKind: kind,
        Message: "Update available");

    private static byte[] CreateZipBytes(IEnumerable<(string EntryPath, string Content)> entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in entries)
            {
                var entry = archive.CreateEntry(path);
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write(content);
            }
        }

        return ms.ToArray();
    }
}
