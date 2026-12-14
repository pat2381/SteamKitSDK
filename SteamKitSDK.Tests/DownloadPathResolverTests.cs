using System;
using System.IO;
using SteamKitSDK.ContentDelivery.Models.Downloading;
using Xunit;

namespace SteamKitSDK.Tests;

public sealed class DownloadPathResolverTests
{
    [Theory]
    [InlineData("COM1.txt")]
    [InlineData("Content/COM¹.pak")]
    [InlineData("LPT²")]
    [InlineData("lpt³.log")]
    [InlineData("NUL.txt")]
    public void ResolveFilePath_OnWindows_RejectsDeviceNames(string fileName)
    {
        if (!OperatingSystem.IsWindows()) return;

        Assert.Throws<ArgumentException>(() => DownloadPathResolver.ResolveFilePath(Path.GetTempPath(), fileName));
    }

    [Fact]
    public void ResolveFilePath_AcceptsOrdinaryNames()
    {
        var path = DownloadPathResolver.ResolveFilePath(Path.GetTempPath(), "Content/COM10.pak");

        Assert.EndsWith("COM10.pak", path);
    }
}
