using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using SteamKitSDK.ContentDelivery;
using SteamKitSDK.ContentDelivery.Models.Downloading;
using SteamKitSDK.Core;
using Xunit;

namespace SteamKitSDK.Tests;

public sealed class DownloadRetryTests
{
    private static readonly DownloadRetryOptions Fast = new()
    {
        MaximumAttempts = 3, InitialBackoff = TimeSpan.Zero, MaximumBackoff = TimeSpan.Zero,
        NetworkLossGracePeriod = TimeSpan.Zero
    };

    [Fact]
    public async Task RunAsync_RetriesFailuresAndReportsReasonAndAttempt()
    {
        var failures = new List<DownloadAttemptFailure>();
        var calls = 0;

        var result = await DownloadRetry.RunAsync(Fast, (attempt, _) =>
                ++calls < 3 ? throw new InvalidOperationException($"fail {attempt}") : Task.FromResult(attempt),
            _ => false, failures.Add, e => e, CancellationToken.None);

        Assert.Equal(3, result);
        Assert.Equal([1, 2], failures.ConvertAll(f => f.Attempt));
        Assert.Equal("fail 1", failures[0].Reason.Message);
        Assert.All(failures, f => Assert.True(f.WillRetry));
    }

    [Fact]
    public async Task RunAsync_AfterMaximumAttempts_ThrowsExhaustedException()
    {
        var failures = new List<DownloadAttemptFailure>();

        var error = await Assert.ThrowsAsync<ApplicationException>(() => DownloadRetry.RunAsync<int>(Fast,
            (_, _) => throw new InvalidOperationException(), _ => false, failures.Add,
            e => new ApplicationException("exhausted", e), CancellationToken.None));

        Assert.IsType<InvalidOperationException>(error.InnerException);
        Assert.Equal(3, failures.Count);
        Assert.False(failures[^1].WillRetry);
        Assert.Equal(3, failures[^1].MaximumAttempts);
    }

    [Fact]
    public async Task RunAsync_FatalFailure_IsRethrownWithoutRetry()
    {
        var failures = new List<DownloadAttemptFailure>();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => DownloadRetry.RunAsync<int>(Fast,
            (_, _) => throw new UnauthorizedAccessException(), e => e is UnauthorizedAccessException, failures.Add, e => e,
            CancellationToken.None));

        Assert.Empty(failures);
    }

    [Fact]
    public async Task RunAsync_NetworkLossWithinGracePeriod_DoesNotUseUpAttempts()
    {
        var options = Fast with { MaximumAttempts = 1, NetworkLossGracePeriod = TimeSpan.FromHours(1) };
        var failures = new List<DownloadAttemptFailure>();
        var calls = 0;

        var result = await DownloadRetry.RunAsync(options, (attempt, _) =>
                ++calls <= 4 ? throw new HttpRequestException(HttpRequestError.ConnectionError) : Task.FromResult(attempt),
            _ => false, failures.Add, e => e, CancellationToken.None);

        Assert.Equal(1, result);
        Assert.Equal(4, failures.Count);
        Assert.All(failures, f => Assert.True(f.IsNetworkLoss && f.WillRetry && f.Attempt == 1));
    }

    [Fact]
    public async Task RunAsync_NetworkLossWithoutGracePeriod_UsesUpAttempts()
    {
        var failures = new List<DownloadAttemptFailure>();

        await Assert.ThrowsAsync<SocketException>(() => DownloadRetry.RunAsync<int>(Fast,
            (_, _) => throw new SocketException(), _ => false, failures.Add, e => e, CancellationToken.None));

        Assert.Equal([1, 2, 3], failures.ConvertAll(f => f.Attempt));
    }

    [Fact]
    public async Task RunAsync_SlowAttempt_FailsWithTimeout()
    {
        var options = Fast with { MaximumAttempts = 1, RequestTimeout = TimeSpan.FromMilliseconds(20) };
        var failures = new List<DownloadAttemptFailure>();

        await Assert.ThrowsAsync<TimeoutException>(() => DownloadRetry.RunAsync(options,
            async (_, token) => { await Task.Delay(Timeout.Infinite, token); return 0; },
            _ => false, failures.Add, e => e, CancellationToken.None));

        Assert.IsType<TimeoutException>(Assert.Single(failures).Reason);
    }

    [Fact]
    public async Task RunAsync_CallerCancellation_IsNotReportedAsFailure()
    {
        using var cancellation = new CancellationTokenSource();
        var failures = new List<DownloadAttemptFailure>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DownloadRetry.RunAsync<int>(Fast,
            (_, _) => { cancellation.Cancel(); throw new OperationCanceledException(cancellation.Token); },
            _ => false, failures.Add, e => e, cancellation.Token));

        Assert.Empty(failures);
    }

    [Fact]
    public void Backoff_DoublesUpToMaximum()
    {
        var options = new DownloadRetryOptions
        {
            InitialBackoff = TimeSpan.FromSeconds(1), MaximumBackoff = TimeSpan.FromSeconds(5)
        };

        Assert.Equal(TimeSpan.FromSeconds(1), DownloadRetry.Backoff(options, 1));
        Assert.Equal(TimeSpan.FromSeconds(4), DownloadRetry.Backoff(options, 3));
        Assert.Equal(TimeSpan.FromSeconds(5), DownloadRetry.Backoff(options, 60));
    }

    [Fact]
    public void IsNetworkLoss_RecognisesConnectionFailuresOnly()
    {
        Assert.True(DownloadRetry.IsNetworkLoss(new IOException("wrapped", new SocketException())));
        Assert.True(DownloadRetry.IsNetworkLoss(new HttpRequestException(HttpRequestError.NameResolutionError)));
        Assert.False(DownloadRetry.IsNetworkLoss(new HttpRequestException("404")));
        Assert.False(DownloadRetry.IsNetworkLoss(new TimeoutException()));
    }

    [Fact]
    public async Task RetryOptions_RejectsInvalidValues()
    {
        using var steamClient = new SteamClient();
        await using var contentClient = new SteamContentClient(steamClient);

        Assert.Throws<ArgumentOutOfRangeException>(() => contentClient.RetryOptions = new() { MaximumAttempts = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => contentClient.RetryOptions = new() { RequestTimeout = TimeSpan.Zero });
        Assert.Throws<ArgumentOutOfRangeException>(() => contentClient.RetryOptions = new()
        {
            InitialBackoff = TimeSpan.FromSeconds(10), MaximumBackoff = TimeSpan.FromSeconds(1)
        });
        Assert.Throws<ArgumentNullException>(() => contentClient.RetryOptions = null!);

        contentClient.RetryOptions = new() { MaximumAttempts = 8, RequestTimeout = Timeout.InfiniteTimeSpan };
        Assert.Equal(8, contentClient.RetryOptions.MaximumAttempts);
    }
}
