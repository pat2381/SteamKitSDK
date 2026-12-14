using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using SteamKitSDK.ContentDelivery;
using SteamKitSDK.ContentDelivery.Models;
using SteamKitSDK.ContentDelivery.Models.Downloading;
using SteamKitSDK.Core;
using SteamKitSDK.Core.Exceptions;
using Xunit;

namespace SteamKitSDK.Tests;

public sealed class MetadataProgressTests
{
    [Fact]
    public async Task VerifyAsync_ReportsHashProgressForLargeExistingFiles()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var content = new byte[DefaultDownloadHandler.VerificationReportInterval + 1024];
            Random.Shared.NextBytes(content);
            await File.WriteAllBytesAsync(Path.Combine(directory.FullName, "big.pak"), content);
            using var steamClient = new SteamClient();
            await using var contentClient = new SteamContentClient(steamClient);
            var file = new ManifestFile("big.pak", [], default, (ulong)content.Length, SHA1.HashData(content));
            await using var handler = new DefaultDownloadHandler(contentClient, new Manifest([file], 480, 1, DateTime.UtcNow, 0, 0), 480, 480);
            var updates = new ConcurrentQueue<DownloadProgress>();
            handler.ProgressChanged += (_, update) => updates.Enqueue(update);

            await handler.SetupAsync(directory.FullName, _ => true);
            await handler.VerifyAsync();

            var partial = Assert.Single(updates, update => update.FileBytesChecked != null);
            Assert.Equal(DownloadStage.Verification, partial.Stage);
            Assert.Equal((ulong)DefaultDownloadHandler.VerificationReportInterval, partial.FileBytesChecked);
            Assert.Equal("big.pak", partial.FileName);
            Assert.InRange(partial.Fraction, 0.9, 1);
            Assert.False(updates.Last().RequiresDownload);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task GetManifestAsync_ReportsManifestRequestBeforeWaitingForSteam()
    {
        using var steamClient = new SteamClient();
        await using var contentClient = new SteamContentClient(steamClient);
        var update = new TaskCompletionSource<SteamConnectionProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        steamClient.ConnectionProgressChanged += (_, progress) => update.TrySetResult(progress);

        await Assert.ThrowsAsync<SteamClientNotReadyException>(() => contentClient.GetManifestAsync(480, 481, 7));

        var progress = await update.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SteamConnectionStage.ManifestRequested, progress.Stage);
        Assert.Equal(480u, (uint)progress.AppId!.Value);
        Assert.Equal(481u, (uint)progress.DepotId!.Value);
        Assert.Equal(7ul, (ulong)progress.ManifestId!.Value);
    }

    [Fact]
    public async Task GetDepotKeyAsync_ReportsDepotKeyRequestBeforeWaitingForSteam()
    {
        using var steamClient = new SteamClient();
        await using var contentClient = new SteamContentClient(steamClient);
        var update = new TaskCompletionSource<SteamConnectionProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        steamClient.ConnectionProgressChanged += (_, progress) => update.TrySetResult(progress);

        await Assert.ThrowsAsync<SteamClientNotReadyException>(() => contentClient.GetDepotKeyAsync(481, 480));

        var progress = await update.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SteamConnectionStage.DepotKeyRequested, progress.Stage);
        Assert.Equal(481u, (uint)progress.DepotId!.Value);
    }
}
