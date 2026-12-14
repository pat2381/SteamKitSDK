using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using SteamKitSDK.ContentDelivery.Exceptions;
using SteamKitSDK.ContentDelivery.Models;
using SteamKitSDK.ContentDelivery.Models.Downloading;
using SteamKitSDK.Core;
using SteamKitSDK.Core.Enumerations;
using SteamKitSDK.Core.Structs;
using Nito.AsyncEx;
using SteamKit2.CDN;
using SteamKit2.Internal;
using SteamKit = SteamKit2;

namespace SteamKitSDK.ContentDelivery;

public class SteamContentClient : IAsyncDisposable
{
    // Cache
    private readonly ConcurrentDictionary<AppId, ulong> _appAccessTokens = new();

    // Cache
    private readonly ConcurrentDictionary<uint, SteamKit.SteamApps.PICSProductInfoCallback.PICSProductInfo>
        _appProductInfos = new();

    private readonly CancellationTokenSource _cancellationTokenSource;
    private int _disposed;

    // Cache
    private readonly ConcurrentDictionary<DepotId, byte[]> _depotKeys = new();

    // Cache
    private readonly ConcurrentDictionary<ManifestId, (DateTimeOffset, ulong)> _manifestRequestCodes = new();

    // Cache
    private readonly ConcurrentDictionary<uint, ulong> _packageAccessTokens = new();

    // Cache
    private readonly ConcurrentDictionary<uint, SteamKit.SteamApps.PICSProductInfoCallback.PICSProductInfo>
        _packageProductInfos = new();

    // Shared server pools
    private readonly ConcurrentDictionary<AppId, SteamCdnServerPool> _serverPools = new();

    private readonly AsyncLock _serverPoolsLock = new();

    public CancellationToken CancellationToken { get; }
    public SteamClient SteamClient { get; }
    /// <summary>Additional trusted HTTPS hosts for Steam Workshop legacy downloads.</summary>
    public Func<Uri, bool> IsAdditionalLegacyWorkshopHostAllowed { get; set; }

    private DownloadRetryOptions _retryOptions = new();

    /// <summary>Retry behaviour for manifest and chunk requests. Read when a request or download starts.</summary>
    public DownloadRetryOptions RetryOptions
    {
        get => _retryOptions;
        set => _retryOptions = (value ?? throw new ArgumentNullException(nameof(value))).Validated();
    }

    /// <summary>Raised for each failed manifest or chunk request, including the last one before giving up.</summary>
    public event EventHandler<DownloadAttemptFailure> DownloadAttemptFailed;

    internal void PublishAttemptFailure(DownloadAttemptFailure failure)
        => DownloadNotifications.Publish(this, DownloadAttemptFailed, failure);

    internal PublishedFile PublishedFileService { get; }
    internal SteamKit.SteamUser SteamUser { get; }
    internal SteamKit.SteamApps SteamApps { get; }
    internal SteamKit.SteamUnifiedMessages SteamUnifiedMessagesService { get; }
    // internal ConcurrentDictionary<string, SteamKit.SteamApps.CDNAuthTokenCallback> CdnAuthenticationTokens { get; }
    internal int MaxConcurrentDownloadsPerTask { get; }

    public SteamContentClient(SteamClient steamClient, int maxConcurrentDownloadsPerTask = 10)
    {
        ArgumentNullException.ThrowIfNull(steamClient);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrentDownloadsPerTask, 1);

        SteamClient = steamClient;
        SteamUnifiedMessagesService = SteamClient.InternalClient.GetHandler<SteamKit.SteamUnifiedMessages>()
            ?? throw new InvalidOperationException("SteamKit did not provide a SteamUnifiedMessages handler.");
        PublishedFileService = SteamUnifiedMessagesService.CreateService<PublishedFile>();
        // CdnAuthenticationTokens = new ConcurrentDictionary<string, SteamKit.SteamApps.CDNAuthTokenCallback>();
        MaxConcurrentDownloadsPerTask = maxConcurrentDownloadsPerTask;
        SteamApps = SteamClient.InternalClient.GetHandler<SteamKit.SteamApps>()
            ?? throw new InvalidOperationException("SteamKit did not provide a SteamApps handler.");
        SteamUser = SteamClient.InternalClient.GetHandler<SteamKit.SteamUser>()
            ?? throw new InvalidOperationException("SteamKit did not provide a SteamUser handler.");

        _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(SteamClient.CancellationToken);
        CancellationToken = _cancellationTokenSource.Token;
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return default;
        _cancellationTokenSource.Cancel();

        foreach (var pool in _serverPools)
        {
            try
            {
                pool.Value.Dispose();
            }
            catch
            {
                // ignore
            }
        }

        _cancellationTokenSource.Dispose();

        return default;
    }

    public async Task<Manifest> GetManifestAsync(
        AppId appId,
        DepotId depotId,
        ManifestId manifestId,
        CancellationToken cancellationToken = default)
    {
        SteamClient.PublishConnection(new(SteamConnectionStage.ManifestRequested)
        {
            AppId = appId, DepotId = depotId, ManifestId = manifestId
        });
        await SteamClient.AwaitReadyAsync(cancellationToken);

        var pool = await GetSteamCdnServerPoolAsync(appId, cancellationToken);

        if (manifestId == default)
        {
            throw new SteamManifestDownloadException($"Manifest with id = {manifestId} cannot be downloaded.");
        }

        var options = RetryOptions;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, CancellationToken);
        string contentServer = null;
        Manifest result = await DownloadRetry.RunAsync(options, async (_, token) =>
            {
                var server = await pool.GetServerAsync(lifetime.Token).ConfigureAwait(false);
                contentServer = server.Host;
                try
                {
                    var depotKey = await GetDepotKeyAsync(depotId, appId, token).ConfigureAwait(false);
                    var manifestCode = await SteamClient._steamContentHandler
                        .GetManifestRequestCode(depotId, appId, manifestId).WaitAsync(token).ConfigureAwait(false);
                    var manifest = await pool.CdnClient.DownloadManifestAsync(depotId, manifestId, manifestCode, server, depotKey)
                        .WaitAsync(token).ConfigureAwait(false);

                    if (manifest.FilenamesEncrypted && !manifest.DecryptFilenames(depotKey))
                    {
                        throw new SteamManifestDownloadException(
                            $"Steam could not decrypt filenames in manifest {manifestId} for depot {depotId} of app {appId}.");
                    }

                    pool.ReturnServer(server, false);
                    return manifest;
                }
                catch (Exception exception)
                {
                    pool.ReturnServer(server, !DownloadRetry.IsNetworkLoss(exception));
                    throw;
                }
            },
            exception => exception is SteamNoContentServerFoundException or SteamManifestDownloadException
                or SteamAccessDeniedException,
            failure => PublishAttemptFailure(failure with
            {
                AppId = appId, DepotId = depotId, ManifestId = manifestId, ContentServer = contentServer
            }),
            exception => new SteamManifestDownloadException(
                $"Could not download Steam manifest {manifestId} for depot {depotId} of app {appId} after {options.MaximumAttempts} attempts.",
                exception),
            lifetime.Token).ConfigureAwait(false);
        SteamClient.PublishConnection(new(SteamConnectionStage.ManifestReceived)
        {
            AppId = appId, DepotId = depotId, ManifestId = manifestId, FileCount = result.Files.Count
        });
        return result;
    }

    private async Task<SteamCdnServerPool> GetSteamCdnServerPoolAsync(
        AppId appId,
        CancellationToken cancellationToken = default)
    {
        using var lk = await _serverPoolsLock.LockAsync(cancellationToken);
        CancellationToken.ThrowIfCancellationRequested();

        if (_serverPools.TryGetValue(appId, out var serverPool))
        {
            if (!serverPool.IsExhausted) return serverPool;
            _serverPools.TryRemove(appId, out _);
            serverPool.Dispose();
        }

        serverPool = new SteamCdnServerPool(this, appId);

        _serverPools.TryAdd(appId, serverPool);
        if (CancellationToken.IsCancellationRequested)
        {
            _serverPools.TryRemove(appId, out _);
            serverPool.Dispose();
            CancellationToken.ThrowIfCancellationRequested();
        }

        return serverPool;
    }

    public Task<byte[]> GetDepotKeyAsync(DepotId depotId, AppId appId)
        => GetDepotKeyAsync(depotId, appId, default);

    public async Task<byte[]> GetDepotKeyAsync(DepotId depotId, AppId appId, CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, CancellationToken);
        lifetime.Token.ThrowIfCancellationRequested();
        if (_depotKeys.TryGetValue(depotId, out var cachedKey))
        {
            return (byte[])cachedKey.Clone();
        }

        SteamClient.PublishConnection(new(SteamConnectionStage.DepotKeyRequested) { AppId = appId, DepotId = depotId });
        await SteamClient.AwaitReadyAsync(lifetime.Token).ConfigureAwait(false);
        var result = await SteamApps.GetDepotDecryptionKey(depotId, appId).ToTask()
            .WaitAsync(lifetime.Token).ConfigureAwait(false);
        SteamClient.PublishConnection(new(SteamConnectionStage.DepotKeyReceived, result.Result)
        {
            AppId = appId, DepotId = depotId
        });

        if (result.Result != SteamKit.EResult.OK)
        {
            if (result.Result == SteamKit.EResult.AccessDenied)
            {
                throw new SteamDepotAccessDeniedException(depotId);
            }

            throw new SteamDepotKeyNotRetrievableException(depotId, result.Result);
        }

        return (byte[])_depotKeys.GetOrAdd(depotId, result.DepotKey).Clone();
    }

    public async Task<PublishedFileDetails> GetPublishedFileDetailsAsync(
        PublishedFileId publishedFileId,
        CancellationToken cancellationToken = default)
    {
        var data = (await GetPublishedFileDetailsAsync(new[] { publishedFileId }, cancellationToken))
            .FirstOrDefault();

        if (data == null)
        {
            throw new SteamPublishedFileDetailsFetchException();
        }

        return data;
    }

    public async Task<IReadOnlyList<PublishedFileDetails>> GetPublishedFileDetailsAsync(
        IEnumerable<PublishedFileId> publishedFileIds,
        CancellationToken cancellationToken = default)
    {
        var request = new CPublishedFile_GetDetails_Request();

        publishedFileIds.ToList().ForEach(x => request.publishedfileids.Add(x));

        var result = await PublishedFileService.GetDetails(request)
            .ToTask()
            .WaitAsync(cancellationToken);

        if (result.Result != SteamKit.EResult.OK)
        {
            throw new SteamPublishedFileDetailsFetchException(result.Result);
        }

        var details = result.Body.publishedfiledetails;

        return details;
    }

    public async Task<IList<PublishedFileDetails>> GetPublishedFilesForAppIdRawAsync(
        AppId appId,
        CancellationToken cancellationToken = default)
    {
        return await GetPublishedFilesForAppIdRawAsync(appId, int.MaxValue, cancellationToken);
    }

    /// <summary>
    /// Gets at most <paramref name="maximumResults"/> workshop entries for an application.
    /// Use this overload for large workshop catalogs to keep the in-memory result bounded.
    /// </summary>
    public async Task<IList<PublishedFileDetails>> GetPublishedFilesForAppIdRawAsync(
        AppId appId,
        int maximumResults,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumResults, 1);

        var paginationCursor = "*";
        var items = new List<PublishedFileDetails>();
        var visitedCursors = new HashSet<string>(StringComparer.Ordinal);

        while (items.Count < maximumResults)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!visitedCursors.Add(paginationCursor))
            {
                throw new InvalidOperationException("Steam returned a repeated workshop pagination cursor.");
            }

            var requestDetails = new CPublishedFile_QueryFiles_Request
            {
                query_type = (uint) SteamKit.EPublishedFileQueryType.RankedByPublicationDate,
                cursor = paginationCursor,
                creator_appid = appId,
                appid = appId,
                numperpage = (uint)Math.Min(100, maximumResults - items.Count),

                return_vote_data = true,
                return_children = true,
                return_for_sale_data = true,
                return_kv_tags = true,
                return_metadata = true,
                return_tags = true,
                return_previews = true,
                return_details = true,
                return_short_description = true
            };

            var methodResponse = await PublishedFileService.QueryFiles(requestDetails)
                .ToTask()
                .WaitAsync(cancellationToken);

            if (methodResponse.Result != SteamKit.EResult.OK)
            {
                throw new SteamPublishedFileDetailsFetchException(methodResponse.Result);
            }

            var returnedItems = methodResponse.Body;

            items.AddRange(returnedItems.publishedfiledetails.Take(maximumResults - items.Count));
            paginationCursor = returnedItems.next_cursor;

            if (returnedItems.publishedfiledetails.Count == 0 || string.IsNullOrEmpty(paginationCursor))
            {
                break;
            }
        }

        return items;
    }

    public async Task<IDownloadHandler> GetPublishedFileDataAsync(
        PublishedFileId publishedFileId,
        ManifestId? manifestId = default,
        CancellationToken cancellationToken = default)
    {
        var publishedFileDetails = await GetPublishedFileDetailsAsync(publishedFileId, cancellationToken);

        if (publishedFileDetails.consumer_appid == 0)
        {
            throw new SteamPublishedFileNotFoundException(publishedFileId);
        }

        if (publishedFileDetails.file_type != (uint) SteamKit.EWorkshopFileType.Community)
        {
            throw new SteamPublishedFileIsNotDownloadableException(
                publishedFileId,
                (SteamKit.EWorkshopFileType) publishedFileDetails.file_type);
        }

        if (!string.IsNullOrEmpty(publishedFileDetails.file_url))
        {
            return LegacyDownloadHandler.FromSteamWorkshop(publishedFileDetails.file_url, publishedFileDetails.filename,
                uri => uri.IdnHost.Equals("steamusercontent.com", StringComparison.OrdinalIgnoreCase)
                    || uri.IdnHost.EndsWith(".steamusercontent.com", StringComparison.OrdinalIgnoreCase)
                    || uri.IdnHost.Equals("steamusercontent-a.akamaihd.net", StringComparison.OrdinalIgnoreCase)
                    || IsAdditionalLegacyWorkshopHostAllowed?.Invoke(uri) == true);
        }

        manifestId ??= publishedFileDetails.hcontent_file;

        if (!manifestId.HasValue || manifestId.Value == 0)
        {
            throw new SteamAccessDeniedException(
                "Cannot download workshop item because no manifest id was found (Maybe you don't have access to this workshop).");
        }

        return await GetAppDataInternalAsync(
            publishedFileDetails.consumer_appid,
            publishedFileDetails.consumer_appid,
            manifestId.Value,
            true,
            cancellationToken);
    }

    public async Task<IDownloadHandler> GetAppDataAsync(
        AppId appId,
        string branch = "public",
        string branchPassword = default,
        bool skipInaccessibleDepots = true,
        Func<Depot, bool> depotIdCondition = default,
        CancellationToken cancellationToken = default)
    {
        // Get all depots that are part of the branch
        var depots = await GetDepotsAsync(appId, branch, true, cancellationToken);

        // If the user specified a more detailed list of depots to download, filter for them
        depotIdCondition ??= x => true;
        depots = depots.Where(x => depotIdCondition.Invoke(x)).ToList();

        if (depots.Count == 0)
        {
            throw new SteamDownloadCriteriaHaveNoResultException(
                "No depot to download found that matches the criteria.");
        }

        var multipleFilesHandlers = new List<IDownloadHandler>();

        // For each depot, create an individual download handler that will download that depot
        foreach (var depot in depots)
        {
            try
            {
                await EnsureDepotAccessAsync(appId, depot.Id, cancellationToken);
                
                if (depot.Manifests.Any())
                {
                    var manifest = await GetManifestAsync(
                        appId,
                        depot.Id,
                        depot.Manifests.First().ManifestId,
                        cancellationToken);

                    multipleFilesHandlers.Add(new DefaultDownloadHandler(this, manifest, appId, depot.Id));
                }

                if (depot.EncryptedManifests.Any())
                {
                    if (branchPassword == null)
                    {
                        throw new SteamInvalidBranchPasswordException(appId, depot.Id, branch, branchPassword);
                    }


                    var decryptedManifestMeta = await DecryptDepotManifestAsync(
                        depot.EncryptedManifests.First(),
                        branchPassword);

                    var manifest = await GetManifestAsync(
                        appId,
                        depot.Id,
                        decryptedManifestMeta.ManifestId,
                        cancellationToken);

                    multipleFilesHandlers.Add(new DefaultDownloadHandler(this, manifest, appId, depot.Id));
                }
            }
            catch (SteamAccessDeniedException)
            {
                if (skipInaccessibleDepots)
                {
                    continue;
                }

                throw;
            }
        }

        if (multipleFilesHandlers.Count == 0)
        {
            throw new SteamDownloadCriteriaHaveNoResultException(
                $"No accessible depot with a downloadable manifest matched app {appId}, branch '{branch}'.");
        }
        return new MultiDepotDownloadHandler(multipleFilesHandlers);
    }

    public async Task<IDownloadHandler> GetAppDataAsync(
        AppId appId,
        DepotId depotId,
        string branch = "public",
        string branchPassword = default,
        bool skipInaccessibleDepots = true,
        CancellationToken cancellationToken = default)
    {
        return await GetAppDataAsync(
            appId,
            branch,
            branchPassword,
            skipInaccessibleDepots,
            x => x.Id == depotId,
            cancellationToken);
    }

    public async Task<IDownloadHandler> GetAppDataAsync(
        AppId appId,
        DepotId depotId,
        ManifestId manifestId,
        CancellationToken cancellationToken = default)
    {
        return await GetAppDataInternalAsync(
            appId,
            depotId,
            manifestId,
            false,
            cancellationToken);
    }

    public async Task<IReadOnlyList<Depot>> GetDepotsAsync(
        AppId appId,
        string branch = default,
        bool resolveSharedDepots = true,
        CancellationToken cancellationToken = default)
    {
        if (branch != null)
        {
            // Check if the branch exists.
            if ((await GetBranchesAsync(appId, cancellationToken)).All(
                    b => b.Name.ToLowerInvariant() != branch.ToLowerInvariant()))
            {
                throw new SteamBranchNotFoundException(appId, branch);
            }
        }

        var appInfo = await GetAppInfoAsync(appId, cancellationToken);
        var allDepotData = appInfo.KeyValues.Children.First(x => x.Name == "depots");
        var filteredDepotData = new List<SteamKit.KeyValue>();
        var parsedDepots = new List<Depot>();

        foreach (var depotData in allDepotData.Children)
        {
            if (!uint.TryParse(depotData.Name, out var depotId))
            {
                // This is not a depot but instead meta information.
                // Maybe we'll be interested in it at a later point in development.
                continue;
            }

            var isSharedInstall = depotData["sharedinstall"].AsBoolean();
            AppId? depotFromApp = depotData["depotfromapp"].AsUnsignedInteger();

            if (depotFromApp.Value.Id == default)
            {
                depotFromApp = null;
            }

            // If this is a shared install, fetch the depot data separately, because this "link" to the actual depot
            // will not contain any manifests!
            if (isSharedInstall && resolveSharedDepots)
            {
                var sharedAppInfo = await GetAppInfoAsync(depotFromApp!.Value, cancellationToken);
                var sharedAppInfoDepots = sharedAppInfo.KeyValues.Children.First(x => x.Name == "depots");

                foreach (var sharedAppInfoDepot in sharedAppInfoDepots.Children)
                {
                    if (uint.TryParse(sharedAppInfoDepot.Name, out var sharedAppInfoDepotId) &&
                        sharedAppInfoDepotId == depotId)
                    {
                        filteredDepotData.Add(sharedAppInfoDepot);
                    }
                }
            }
            else
            {
                filteredDepotData.Add(depotData);
            }
        }

        foreach (var depot in filteredDepotData)
        {
            var depotId = uint.Parse(depot.Name!);

            // Collect data
            var name = depot["name"].Value;
            var maxSize = depot["maxsize"].AsUnsignedLong();
            var isSharedInstall = depot["sharedinstall"].AsBoolean();
            var depotFromApp = (AppId?) depot["depotfromapp"].AsUnsignedInteger();

            var operatingSystems = new List<SteamOs>();
            var processorArchitectures = new List<string>();
            var languages = new List<string>();
            var configEntries = new Dictionary<string, string>();

            foreach (var configEntry in depot["config"].Children)
            {
                if (configEntry.Name == "oslist")
                {
                    operatingSystems.AddRange(
                        configEntry
                            .AsString()
                            .Split(',')
                            .Select(identifier => new SteamOs(identifier)));
                }
                else if (configEntry.Name == "osarch")
                {
                    processorArchitectures.AddRange(
                        configEntry
                            .AsString()
                            .Split(','));
                }
                else if (configEntry.Name == "language")
                {
                    languages.AddRange(
                        configEntry
                            .AsString()
                            .Split(','));
                }
                else
                {
                    configEntries.Add(configEntry.Name, configEntry.Value);
                }
            }

            var manifests = depot["manifests"]
                .Children
                .Select(x => new DepotManifest(x.Name, x["gid"].AsUnsignedLong()))
                .ToList();

            var encryptedManifests = depot["encryptedmanifests"]
                .Children
                .Select(
                    manifest =>
                    {
                        if (manifest["encrypted_gid_2"] != SteamKit.KeyValue.Invalid)
                        {
                            return new DepotEncryptedManifest(
                                appId,
                                depotId,
                                manifest.Name,
                                manifest["encrypted_gid_2"].Value,
                                DepotEncryptedManifest.EncryptionVersion.V2);
                        }

                        if (manifest["encrypted_gid"] != SteamKit.KeyValue.Invalid)
                        {
                            return new DepotEncryptedManifest(
                                appId,
                                depotId,
                                manifest.Name,
                                manifest["encrypted_gid"].Value,
                                DepotEncryptedManifest.EncryptionVersion.V1);
                        }

                        return new DepotEncryptedManifest(
                            appId,
                            depotId,
                            manifest.Name,
                            manifest["gid"].Value,
                            DepotEncryptedManifest.EncryptionVersion.V2);
                    })
                .ToList();


            // Optionally filter for a branch
            if (branch != default)
            {
                manifests = manifests
                    .Where(x => x.BranchName.ToLowerInvariant() == branch.ToLowerInvariant())
                    .ToList();

                encryptedManifests = encryptedManifests
                    .Where(x => x.BranchName.ToLowerInvariant() == branch.ToLowerInvariant())
                    .ToList();
            }

            // If this depot has no manifests, skip it
            if (encryptedManifests.Count == 0 && manifests.Count == 0)
            {
                continue;
            }

            //// Filter out depots that do not match the given operating system
            //if (os != default && operatingSystems.All(x => x.Identifier != os.Identifier))
            //{
            //    continue;
            //}

            parsedDepots.Add(
                new Depot(
                    depotId,
                    name,
                    maxSize,
                    operatingSystems,
                    processorArchitectures,
                    languages,
                    manifests,
                    encryptedManifests,
                    configEntries,
                    isSharedInstall,
                    depotFromApp));
        }

        return parsedDepots;
    }

    public async Task<Depot> GetDepotAsync(
        AppId appId,
        DepotId depotId,
        CancellationToken cancellationToken = default)
    {
        var depot = (await GetDepotsAsync(appId, cancellationToken: cancellationToken))
            .FirstOrDefault(x => x.Id == depotId);

        if (depot == null)
        {
            throw new SteamDepotNotFoundException(depotId);
        }

        return depot;
    }

    public async Task ValidateBranchPasswordAsync(IEnumerable<Depot> depots, string branch, string branchPassword)
    {
        await ValidateBranchPasswordAsync(
            depots.SelectMany(
                x => x.EncryptedManifests.Where(
                    m => m.BranchName.ToLowerInvariant() == branch.ToLowerInvariant())),
            branchPassword);
    }

    public async Task ValidateBranchPasswordAsync(
        IEnumerable<DepotEncryptedManifest> manifests,
        string branchPassword)
    {
        foreach (var manifest in manifests)
        {
            if (branchPassword == null)
            {
                throw new ArgumentNullException(nameof(branchPassword));
            }

            await DecryptDepotManifestAsync(manifest, branchPassword);
        }
    }

    public async Task<IReadOnlyList<Branch>> GetBranchesAsync(
        AppId appId,
        CancellationToken cancellationToken = default)
    {
        var appInfo = await GetAppInfoAsync(appId, cancellationToken);
        var depots = appInfo.KeyValues.Children.First(x => x.Name == "depots");
        var branches = depots["branches"];

        var parsedBranches = new List<Branch>();

        foreach (var branch in branches.Children)
        {
            var name = branch.Name;
            var buildid = branch["buildid"].AsUnsignedLong();
            var description = branch["description"].AsString();
            var requiresPassword = branch["pwdrequired"].AsBoolean();
            var timeUpdated = branch["timeupdated"].AsLong();

            parsedBranches.Add(
                new Branch(
                    name,
                    buildid,
                    description,
                    requiresPassword,
                    DateTimeOffset.FromUnixTimeSeconds(timeUpdated)));
        }

        return parsedBranches;
    }

    public async Task<DepotManifest> DecryptDepotManifestAsync(
        DepotEncryptedManifest manifest,
        string branchPassword)
    {
        if (manifest.Version == DepotEncryptedManifest.EncryptionVersion.V1)
        {
            throw new NotSupportedException(
                "V1 encrypted depot manifests are no longer supported by current SteamKit2 versions. " +
                "Use the current Steam branch-password flow to resolve the depot manifest.");
        }
        else
        {
            var result = await SteamApps.CheckAppBetaPassword(manifest.AppId, branchPassword);

            if (result.BetaPasswords.All(x => x.Key != manifest.BranchName))
            {
                throw new SteamInvalidBranchPasswordException(
                    manifest.AppId,
                    manifest.DepotId,
                    manifest.BranchName,
                    branchPassword);
            }

            var encryptedManifestIdBytes = DecodeHexString(manifest.EncryptedManifestId);

            byte[] SymmetricDecryptECB(byte[] input, byte[] key)
            {
                using var aes = Aes.Create();
                aes.BlockSize = 128;
                aes.KeySize = 256;
                aes.Mode = CipherMode.ECB;
                aes.Padding = PaddingMode.PKCS7;

                using var aesTransform = aes.CreateDecryptor(key, null);
                var output = aesTransform.TransformFinalBlock(input, 0, input.Length);

                return output;
            }
            
            try
            {
                var manifestIdBytes = SymmetricDecryptECB(encryptedManifestIdBytes,
                    result.BetaPasswords.Single(x => x.Key == manifest.BranchName).Value);

                return new DepotManifest(manifest.BranchName, BitConverter.ToUInt64(manifestIdBytes));
            }
            catch (Exception ex)
            {
                throw new SteamInvalidBranchPasswordException(
                    manifest.AppId,
                    manifest.DepotId,
                    manifest.BranchName,
                    branchPassword,
                    ex);
            }
        }
    }

    public async Task<ManifestId> GetDepotManifestIdAsync(
        AppId appId,
        DepotId depotId,
        string branch = "public",
        string branchPassword = default,
        CancellationToken cancellationToken = default)
    {
        // Enforce a default branch.
        // We can only return a manifest id if we know what branch to return for.
        branch ??= "public";

        var depots = await GetDepotsAsync(appId, branch, false, cancellationToken);
        var depot = depots.FirstOrDefault(x => x.Id == depotId);

        if (depot == null)
        {
            throw new SteamDownloadCriteriaHaveNoResultException(
                "No manifest could be found that matches all specified criteria.");
        }

        if (depot.IsSharedInstall)
        {
            // Rerun the method with the different app id
            return await GetDepotManifestIdAsync(
                depot.DepotOfAppId!.Value,
                depotId,
                branch,
                branchPassword,
                cancellationToken);
        }

        var manifest = depot.Manifests.FirstOrDefault();
        var encryptedManifest = depot.EncryptedManifests.FirstOrDefault();

        if (manifest != null)
        {
            return manifest.ManifestId;
        }

        if (encryptedManifest != null)
        {
            if (branchPassword == null)
            {
                throw new SteamInvalidBranchPasswordException(appId, depotId, branch, branchPassword);
            }

            manifest = await DecryptDepotManifestAsync(encryptedManifest, branchPassword);

            return manifest.ManifestId;
        }

        throw new ArgumentException(
            $"Combination of app id = {appId}, depot id = {depotId} and branch = {branch} could not be found.");
    }

    internal async Task<IDownloadHandler> GetAppDataInternalAsync(
        AppId appId,
        DepotId depotId,
        ManifestId manifestId,
        bool isUserGeneratedContent = false,
        CancellationToken cancellationToken = default)
    {
        if (isUserGeneratedContent)
        {
            var appInfo = await GetAppInfoAsync(appId, cancellationToken);
            var depotsRaw = appInfo.KeyValues.Children.First(x => x.Name == "depots");

            depotId = depotsRaw["workshopdepot"].AsUnsignedInteger();
        }

        await EnsureAppAccessAsync(appId, depotId, cancellationToken);

        if (isUserGeneratedContent)
        {
            return new DefaultDownloadHandler(
                this,
                await GetManifestAsync(
                    appId,
                    depotId,
                    manifestId,
                    cancellationToken),
                appId,
                depotId);
        }

        var depots = await GetDepotsAsync(appId, cancellationToken: cancellationToken);
        var depot = depots.FirstOrDefault(x => x.Id == depotId);

        if (depot == null)
        {
            throw new SteamDepotNotFoundException(depotId);
        }

        return new DefaultDownloadHandler(
            this,
            await GetManifestAsync(
                appId,
                depotId,
                manifestId,
                cancellationToken),
            appId,
            depotId);
    }

    internal async Task RequestAppAccessTokenIfNecessaryAsync(
        AppId appId,
        CancellationToken cancellationToken = default)
    {
        if (_appAccessTokens.ContainsKey(appId))
        {
            return;
        }

        var accessTokenRequestResult =
            await SteamApps.PICSGetAccessTokens(new List<uint> { appId }, new List<uint>())
                .ToTask()
                .WaitAsync(cancellationToken);

        if (accessTokenRequestResult.AppTokensDenied.Contains(appId))
        {
            throw new SteamAppAccessTokenDeniedException(appId);
        }

        _appAccessTokens.AddOrUpdate(
            appId,
            accessTokenRequestResult.AppTokens[appId],
            (appId, val) => accessTokenRequestResult.AppTokens[appId]);
    }

    internal async Task<IReadOnlyList<uint>> RequestPackageAccessTokenIfNecessaryAsync(
        IEnumerable<uint> packageIds,
        CancellationToken cancellationToken = default)
    {
        packageIds = packageIds.ToList();
        var grantedPackageIds = new List<uint>();

        if (packageIds.All(id => _packageAccessTokens.ContainsKey(id)))
        {
            return packageIds.ToList();
        }

        var accessTokenRequestResult =
            await SteamApps.PICSGetAccessTokens(new List<uint>(), packageIds)
                .ToTask()
                .WaitAsync(cancellationToken);

        foreach (var packageId in packageIds)
        {
            if (accessTokenRequestResult.PackageTokensDenied.Contains(packageId))
            {
                //throw new SteamAccessDeniedException($"Access denied to package id = {packageId}.");
                continue;
            }

            _packageAccessTokens.AddOrUpdate(
                packageId,
                accessTokenRequestResult.PackageTokens[packageId],
                (packageId, val) => accessTokenRequestResult.PackageTokens[packageId]);

            grantedPackageIds.Add(packageId);
        }

        return grantedPackageIds;
    }

    internal async Task<SteamKit.SteamApps.PICSProductInfoCallback.PICSProductInfo> GetAppInfoAsync(
        AppId appId,
        CancellationToken cancellationToken = default)
    {
        var result = await GetAppProductInfoAsync(new List<AppId> { appId }, false, cancellationToken);

        return result.First(x => x.ID == appId);
    }

    internal async Task<List<SteamKit.SteamApps.PICSProductInfoCallback.PICSProductInfo>> GetAppProductInfoAsync(
        List<AppId> appIds,
        bool forceUpdate = true,
        CancellationToken cancellationToken = default)
    {
        var productInfos = new List<SteamKit.SteamApps.PICSProductInfoCallback.PICSProductInfo>();
        var appRequests = new List<SteamKit.SteamApps.PICSRequest>();

        foreach (var appId in appIds)
        {
            // Retrieve from cache if possible
            if (!forceUpdate && _appProductInfos.TryGetValue(appId, out var info))
            {
                productInfos.Add(info);
                continue;
            }

            // Fetch live

            await RequestAppAccessTokenIfNecessaryAsync(appId, cancellationToken);

            appRequests.Add(
                new SteamKit.SteamApps.PICSRequest
                {
                    ID = appId,
                    AccessToken = _appAccessTokens[appId]
                });
        }

        var result = await SteamApps.PICSGetProductInfo(appRequests, new List<SteamKit.SteamApps.PICSRequest>())
            .ToTask()
            .WaitAsync(cancellationToken);

        foreach (var (key, value) in result.Results!.First().Apps)
        {
            _appProductInfos.AddOrUpdate(key, value, (ek, ev) => value);
            productInfos.Add(value);
        }

        return productInfos;
    }

    internal async Task<List<SteamKit.SteamApps.PICSProductInfoCallback.PICSProductInfo>>
        GetPackageProductInfoAsync(
            List<uint> packageIds,
            bool forceUpdate = false,
            CancellationToken cancellationToken = default)
    {
        var productInfos = new List<SteamKit.SteamApps.PICSProductInfoCallback.PICSProductInfo>();
        var packageRequests = new List<SteamKit.SteamApps.PICSRequest>();

        foreach (var packageId in packageIds)
        {
            // Retrieve from cache if possible
            if (!forceUpdate && _packageProductInfos.TryGetValue(packageId, out var info))
            {
                productInfos.Add(info);
            }
        }

        // Fetch live
        var grantedIds = await RequestPackageAccessTokenIfNecessaryAsync(packageIds, cancellationToken);

        foreach (var grantedPackageId in grantedIds)
        {
            packageRequests.Add(
                new SteamKit.SteamApps.PICSRequest
                {
                    ID = grantedPackageId,
                    AccessToken = _packageAccessTokens[grantedPackageId]
                });
        }

        var result = await SteamApps.PICSGetProductInfo(new List<SteamKit.SteamApps.PICSRequest>(), packageRequests)
            .ToTask()
            .WaitAsync(cancellationToken);

        foreach (var (key, value) in result.Results!.First().Packages)
        {
            _packageProductInfos.AddOrUpdate(key, value, (ek, ev) => value);
            productInfos.Add(value);
        }

        return productInfos;
    }

    /// <summary>
    ///     Checks whether the signed in user has access to the given ID. Can be either an app ID or a depot ID.
    /// </summary>
    /// <param name="id">App ID or depot ID.</param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public async Task<bool> GetHasAccessAsync(
        uint id,
        CancellationToken cancellationToken = default)
    {
        List<uint> packageIds = null;

        if (SteamUser.SteamID!.AccountType == SteamKit.EAccountType.AnonUser)
        {
            // 17906 is the package id for downloading anonymous dedicated servers.
            // One package id grants access to many app ids.
            packageIds = new List<uint> { 17906 };
        }
        else
        {
            packageIds = SteamClient.Licenses.Select(x => x.PackageID).ToList();

            if (!packageIds.Contains(17906))
            {
                packageIds.Add(17906);
            }
        }

        var packageInfos = await GetPackageProductInfoAsync(packageIds, false, cancellationToken);

        foreach (var packageId in packageIds)
        {
            var query = packageInfos.Where(x => x.ID == packageId).ToList();

            if (!query.Any())
            {
                continue;
            }

            var packageInfo = query.First();

            if (packageInfo.KeyValues["appids"].Children.Any(x => x.AsUnsignedInteger() == id))
            {
                return true;
            }

            if (packageInfo.KeyValues["depotids"].Children.Any(x => x.AsUnsignedInteger() == id))
            {
                return true;
            }
        }

        return false;
    }

    private async Task EnsureDepotAccessAsync(
        AppId appId,
        DepotId depotId,
        CancellationToken cancellationToken)
    {
        if (SteamClient.Credentials.IsAnonymous)
        {
            // Anonymous accounts do not receive a complete license list. Steam's depot-key response is the
            // authoritative access decision for an anonymous content-download request.
            await GetDepotKeyAsync(depotId, appId, cancellationToken);
            return;
        }

        if (!await GetHasAccessAsync(depotId, cancellationToken))
        {
            throw new SteamDepotAccessDeniedException(depotId);
        }
    }

    private async Task EnsureAppAccessAsync(
        AppId appId,
        DepotId depotId,
        CancellationToken cancellationToken)
    {
        if (SteamClient.Credentials.IsAnonymous)
        {
            // Do not request a free license anonymously: Steam does not provide a callback for that flow.
            // The depot-key response decides whether the requested content can be downloaded.
            await GetDepotKeyAsync(depotId, appId, cancellationToken);
            return;
        }

        if (await GetHasAccessAsync(appId, cancellationToken))
        {
            return;
        }

        var gotFreeLicense = await GetFreeLicenseAsync(appId, cancellationToken);

        if (!gotFreeLicense)
        {
            throw new SteamDepotAccessDeniedException(depotId);
        }
    }

    internal async Task<bool> GetFreeLicenseAsync(AppId appId, CancellationToken cancellationToken = default)
    {
        if (SteamClient.Credentials.IsAnonymous)
        {
            return false;
        }

        var result = await SteamApps.RequestFreeLicense(appId).ToTask().WaitAsync(cancellationToken);

        return result.GrantedApps.Contains(appId);
    }

    private static byte[] DecodeHexString(string hex)
    {
        if (hex == null)
        {
            return null;
        }

        var chars = hex.Length;
        var bytes = new byte[chars / 2];

        for (var i = 0; i < chars; i += 2)
        {
            bytes[i / 2] = Convert.ToByte(hex.Substring(i, 2), 16);
        }

        return bytes;
    }
}
