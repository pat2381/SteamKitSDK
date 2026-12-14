using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SteamKitSDK.ContentDelivery.Models.Downloading;

public sealed record DownloadResult(DownloadStage Stage, Exception Error, DownloadStage? InterruptedStage = null)
{
    public bool IsSuccess => Stage == DownloadStage.Completed;

    /// <summary>What verification queued for transfer; null when verification did not finish.</summary>
    public DownloadPlan Plan { get; init; }

    /// <summary>True when the before-transfer hook declined the transfer.</summary>
    public bool TransferDeclined { get; init; }
}

/// <summary>Files that verification queued for transfer and their total size.</summary>
public sealed record DownloadPlan(IReadOnlyList<ManifestFile> Files, ulong TotalBytes)
{
    public int FileCount => Files.Count;
}

public static class DownloadHandlerExtensions
{
    /// <summary>Runs the download lifecycle on a new handler. The caller retains ownership of the handler.</summary>
    public static Task<DownloadResult> RunAsync(
        this IDownloadHandler handler,
        string directory,
        Func<ManifestFile, bool> fileCondition = null,
        IProgress<DownloadProgress> progress = null,
        CancellationToken cancellationToken = default)
        => RunAsync(handler, directory, fileCondition, progress, null, cancellationToken);

    /// <summary>
    /// Runs the download lifecycle on a new handler and calls <paramref name="beforeTransfer"/> between verification and
    /// transfer. Returning false skips the transfer: the result is <see cref="DownloadStage.Cancelled"/> with
    /// <see cref="DownloadResult.TransferDeclined"/> set and local files stay untouched.
    /// </summary>
    public static async Task<DownloadResult> RunAsync(
        this IDownloadHandler handler,
        string directory,
        Func<ManifestFile, bool> fileCondition,
        IProgress<DownloadProgress> progress,
        Func<DownloadPlan, CancellationToken, Task<bool>> beforeTransfer,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var source = handler as IDownloadProgressSource;
        EventHandler<DownloadProgress> forward = (_, update) => Report(update);
        if (source != null) source.ProgressChanged += forward;
        var stage = DownloadStage.Setup;
        DownloadPlan plan = null;
        EventHandler<VerificationCompletedArgs> capture = (_, args) =>
            plan = new(args.QueuedFiles, args.QueuedFiles.Aggregate(0UL, (total, file) => total + file.TotalSize));
        handler.VerificationCompleted += capture;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Report(new(stage, 0));
            await handler.SetupAsync(directory, fileCondition ?? (_ => true), cancellationToken).ConfigureAwait(false);
            stage = DownloadStage.Verification;
            Report(new(stage, 0));
            await handler.VerifyAsync(cancellationToken).ConfigureAwait(false);
            plan ??= new(handler.Files, handler.TotalFileSize);
            if (beforeTransfer != null && !await beforeTransfer(plan, cancellationToken).ConfigureAwait(false))
            {
                Report(new(DownloadStage.Cancelled, 0));
                return new(DownloadStage.Cancelled, null, DownloadStage.Transfer) { Plan = plan, TransferDeclined = true };
            }

            stage = DownloadStage.Transfer;
            Report(new(stage, handler.TotalProgress));
            await handler.DownloadAsync(cancellationToken).ConfigureAwait(false);
            Report(new(DownloadStage.Completed, 1));
            return new(DownloadStage.Completed, null) { Plan = plan };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Report(new(DownloadStage.Cancelled, 0));
            return new(DownloadStage.Cancelled, null, stage) { Plan = plan };
        }
        catch (Exception exception)
        {
            Report(new(DownloadStage.Failed, 0));
            return new(DownloadStage.Failed, exception, stage) { Plan = plan };
        }
        finally
        {
            if (source != null) source.ProgressChanged -= forward;
            handler.VerificationCompleted -= capture;
        }

        void Report(DownloadProgress update)
        {
            try { progress?.Report(update); }
            catch (Exception) { }
        }
    }
}
