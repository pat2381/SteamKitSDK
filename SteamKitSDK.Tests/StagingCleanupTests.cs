using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using SteamKitSDK.ContentDelivery;
using SteamKitSDK.ContentDelivery.Models;
using SteamKitSDK.ContentDelivery.Models.Downloading;
using SteamKitSDK.Core;
using Xunit;

namespace SteamKitSDK.Tests;

public sealed class StagingCleanupTests
{
    [Fact]
    public async Task VerifyAsync_RemovesLeftoverStagingFilesAndKeepsOthers()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var nested = Directory.CreateDirectory(Path.Combine(root.FullName, "Content", "Paks"));
            var leftovers = new[]
            {
                Path.Combine(root.FullName, ".steam-download-0123456789abcdef0123456789abcdef.tmp"),
                Path.Combine(nested.FullName, ".steam-download-fedcba9876543210fedcba9876543210.tmp")
            };
            var kept = new[]
            {
                Path.Combine(root.FullName, "keep.tmp"),
                Path.Combine(nested.FullName, "pakchunk0.steam-download-1.tmp"),
                Path.Combine(nested.FullName, ".steam-download-1.bak")
            };
            foreach (var path in leftovers) await File.WriteAllBytesAsync(path, [1]);
            foreach (var path in kept) await File.WriteAllBytesAsync(path, [1]);

            using var steamClient = new SteamClient();
            await using var contentClient = new SteamContentClient(steamClient);
            var empty = new ManifestFile("empty.bin", [], default, 0, SHA1.HashData([]));
            await using var handler = new DefaultDownloadHandler(contentClient,
                new Manifest([empty], 480, 1, DateTime.UtcNow, 0, 0), 480, 480);

            await handler.SetupAsync(root.FullName, _ => true);
            await handler.VerifyAsync();

            Assert.All(leftovers, path => Assert.False(File.Exists(path)));
            Assert.All(kept, path => Assert.True(File.Exists(path)));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void RemoveLeftoverStagingFiles_DoesNotFollowDirectoryLinks()
    {
        var root = Directory.CreateTempSubdirectory();
        var outside = Directory.CreateTempSubdirectory();
        var link = Path.Combine(root.FullName, "linked");
        try
        {
            var foreign = Path.Combine(outside.FullName, ".steam-download-00000000000000000000000000000000.tmp");
            File.WriteAllBytes(foreign, [1]);
            CreateDirectoryLink(link, outside.FullName);
            Assert.True(File.Exists(Path.Combine(link, Path.GetFileName(foreign))));

            var removed = DownloadPathResolver.RemoveLeftoverStagingFiles(root.FullName, null);

            Assert.Equal(0, removed);
            Assert.True(File.Exists(foreign));
        }
        finally
        {
            Directory.Delete(link);
            root.Delete(recursive: true);
            outside.Delete(recursive: true);
        }
    }

    [Fact]
    public void RemoveLeftoverStagingFiles_IgnoresMissingDirectory()
    {
        Assert.Equal(0, DownloadPathResolver.RemoveLeftoverStagingFiles(
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), null));
    }

    private static void CreateDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        using var junction = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true
        })!;
        junction.WaitForExit();
        Assert.Equal(0, junction.ExitCode);
    }
}
