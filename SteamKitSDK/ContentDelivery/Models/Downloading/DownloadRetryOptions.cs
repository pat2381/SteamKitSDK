using System;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using SteamKitSDK.Core.Structs;

namespace SteamKitSDK.ContentDelivery.Models.Downloading;

/// <summary>Retry behaviour for manifest and chunk requests to the Steam CDN.</summary>
public sealed record DownloadRetryOptions
{
    /// <summary>Attempts per request, including the first one.</summary>
    public int MaximumAttempts { get; init; } = 5;

    /// <summary>Delay after the first failed attempt; it doubles with each further failure.</summary>
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan MaximumBackoff { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Time limit for a single chunk or manifest request.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>
    /// How long connection failures are retried without using up attempts, measured from the first failure of an outage.
    /// </summary>
    public TimeSpan NetworkLossGracePeriod { get; init; } = TimeSpan.FromMinutes(1);

    internal DownloadRetryOptions Validated()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumAttempts, 1, nameof(MaximumAttempts));
        ArgumentOutOfRangeException.ThrowIfLessThan(InitialBackoff, TimeSpan.Zero, nameof(InitialBackoff));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumBackoff, InitialBackoff, nameof(MaximumBackoff));
        ArgumentOutOfRangeException.ThrowIfLessThan(NetworkLossGracePeriod, TimeSpan.Zero, nameof(NetworkLossGracePeriod));
        if (RequestTimeout <= TimeSpan.Zero && RequestTimeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(RequestTimeout), "The request timeout must be positive or infinite.");
        }

        return this;
    }
}

/// <summary>A failed manifest or chunk request.</summary>
public sealed record DownloadAttemptFailure(
    Exception Reason,
    int Attempt,
    int MaximumAttempts,
    bool WillRetry,
    TimeSpan RetryDelay,
    bool IsNetworkLoss)
{
    public AppId? AppId { get; init; }
    public DepotId? DepotId { get; init; }
    public ManifestId? ManifestId { get; init; }
    public string FileName { get; init; }
    public ulong? ChunkOffset { get; init; }
    public string ContentServer { get; init; }
}

internal static class DownloadRetry
{
    internal static async Task<T> RunAsync<T>(
        DownloadRetryOptions options,
        Func<int, CancellationToken, Task<T>> attempt,
        Func<Exception, bool> isFatal,
        Action<DownloadAttemptFailure> failed,
        Func<Exception, Exception> exhausted,
        CancellationToken cancellationToken)
    {
        var number = 1;
        var failures = 0;
        long? outageStart = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Exception error;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(options.RequestTimeout);
                try
                {
                    return await attempt(number, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException exception) when (timeout.IsCancellationRequested)
                {
                    error = new TimeoutException($"The request did not finish within {options.RequestTimeout}.", exception);
                }
                catch (Exception exception) when (!isFatal(exception))
                {
                    error = exception;
                }
            }

            failures++;
            var networkLoss = IsNetworkLoss(error);
            outageStart = networkLoss ? outageStart ?? Environment.TickCount64 : null;
            var withinGrace = networkLoss
                && TimeSpan.FromMilliseconds(Environment.TickCount64 - outageStart!.Value) < options.NetworkLossGracePeriod;
            var willRetry = withinGrace || number < options.MaximumAttempts;
            var delay = willRetry ? Backoff(options, failures) : TimeSpan.Zero;
            failed?.Invoke(new(error, number, options.MaximumAttempts, willRetry, delay, networkLoss));
            if (!willRetry) throw exhausted(error);
            if (!withinGrace) number++;
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static TimeSpan Backoff(DownloadRetryOptions options, int failures)
        => TimeSpan.FromTicks((long)Math.Min(options.MaximumBackoff.Ticks,
            options.InitialBackoff.Ticks * Math.Pow(2, failures - 1)));

    internal static bool IsNetworkLoss(Exception exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is SocketException or HttpRequestException
                {
                    HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError
                })
            {
                return true;
            }
        }

        return false;
    }
}
