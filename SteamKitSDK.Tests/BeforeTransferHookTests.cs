using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using SteamKitSDK.ContentDelivery;
using SteamKitSDK.ContentDelivery.Models;
using SteamKitSDK.ContentDelivery.Models.Downloading;
using SteamKitSDK.Core;
using Xunit;

namespace SteamKitSDK.Tests;

public sealed class BeforeTransferHookTests
{
    [Fact]
    public async Task RunAsync_HookSeesPlanAndCanDeclineTransfer()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var steamClient = new SteamClient();
            await using var contentClient = new SteamContentClient(steamClient);
            var current = new ManifestFile("current.bin", [new([1], 0, 0, 4, 4)], default, 4, SHA1.HashData([1, 2, 3, 4]));
            var missing = new ManifestFile("missing.bin", [new([2], 0, 0, 6, 6)], default, 6, new byte[20]);
            await File.WriteAllBytesAsync(Path.Combine(directory.FullName, current.FileName), [1, 2, 3, 4]);
            await using var handler = new DefaultDownloadHandler(contentClient,
                new Manifest([current, missing], 480, 1, DateTime.UtcNow, 0, 0), 480, 480);
            DownloadPlan? seen = null;

            var result = await handler.RunAsync(directory.FullName, null, null, (plan, _) =>
            {
                seen = plan;
                return Task.FromResult(false);
            });

            Assert.NotNull(seen);
            Assert.Equal(1, seen!.FileCount);
            Assert.Equal(6UL, seen.TotalBytes);
            Assert.Same(missing, Assert.Single(seen.Files));
            Assert.Equal(DownloadStage.Cancelled, result.Stage);
            Assert.True(result.TransferDeclined);
            Assert.Same(seen, result.Plan);
            Assert.Equal(DownloadHandlerStateEnum.Verified, handler.State);
            Assert.False(File.Exists(Path.Combine(directory.FullName, missing.FileName)));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task RunAsync_HookApproval_ContinuesWithTransfer()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var steamClient = new SteamClient();
            await using var contentClient = new SteamContentClient(steamClient);
            var empty = new ManifestFile("empty.bin", [], default, 0, SHA1.HashData([]));
            await using var handler = new DefaultDownloadHandler(contentClient,
                new Manifest([empty], 480, 1, DateTime.UtcNow, 0, 0), 480, 480);
            var calls = 0;

            var result = await handler.RunAsync(directory.FullName, null, null, (_, _) =>
            {
                calls++;
                return Task.FromResult(true);
            });

            Assert.True(result.IsSuccess, result.Error?.ToString());
            Assert.False(result.TransferDeclined);
            Assert.Equal(1, calls);
            Assert.Equal(1, result.Plan!.FileCount);
            Assert.True(File.Exists(Path.Combine(directory.FullName, empty.FileName)));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task RunAsync_FailingHook_ReturnsFailureBeforeTransfer()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var steamClient = new SteamClient();
            await using var contentClient = new SteamContentClient(steamClient);
            var empty = new ManifestFile("empty.bin", [], default, 0, SHA1.HashData([]));
            await using var handler = new DefaultDownloadHandler(contentClient,
                new Manifest([empty], 480, 1, DateTime.UtcNow, 0, 0), 480, 480);

            var result = await handler.RunAsync(directory.FullName, null, null,
                (_, _) => throw new InvalidOperationException("disk full"));

            Assert.Equal(DownloadStage.Failed, result.Stage);
            Assert.Equal(DownloadStage.Verification, result.InterruptedStage);
            Assert.IsType<InvalidOperationException>(result.Error);
            Assert.False(File.Exists(Path.Combine(directory.FullName, empty.FileName)));
        }
        finally { directory.Delete(recursive: true); }
    }
}
