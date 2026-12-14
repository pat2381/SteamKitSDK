using SteamKit2;
using SteamKitSDK.Core.Structs;

namespace SteamKitSDK.Core;

public enum SteamConnectionStage
{
    Connecting,
    Connected,
    LogonResponse,
    LicenseResponse,
    Disconnected,
    LogoffResponse,
    DepotKeyRequested,
    DepotKeyReceived,
    ManifestRequested,
    ManifestReceived
}

public sealed record SteamConnectionProgress(
    SteamConnectionStage Stage,
    EResult? Result = null,
    uint? CellId = null,
    int? LicenseCount = null,
    int? ReconnectAttempt = null,
    bool? UserInitiated = null)
{
    public AppId? AppId { get; init; }
    public DepotId? DepotId { get; init; }
    public ManifestId? ManifestId { get; init; }

    /// <summary>Number of files in a received manifest.</summary>
    public int? FileCount { get; init; }
}
