namespace PCSteward.Domain;

/// <summary>
/// FR-CE-07: one Windows update that Windows Update's last search found not installed. <see cref="PublishedUtc"/> is the update's
/// <c>LastDeploymentChangeTime</c> (when the server that deploys it last published it); <see cref="Hidden"/> is true when the owner
/// hid it, which never stops it counting.
/// </summary>
public sealed record CeWindowsPendingUpdate(string Title, DateTimeOffset? PublishedUtc, bool Hidden);

/// <summary>A policy that means "nothing waiting" may only mean "nothing offered yet".</summary>
public enum CeWindowsUpdatePolicyKind
{
    /// <summary>Quality (monthly) updates are deferred by policy or setting; <see cref="CeWindowsUpdatePolicy.Days"/> says how long.</summary>
    QualityUpdatesDeferred,
    /// <summary>Updates come from a managed update server (WSUS or similar) set by policy.</summary>
    ManagedUpdateServer
}

public sealed record CeWindowsUpdatePolicy(CeWindowsUpdatePolicyKind Kind, int? Days = null);

/// <summary>
/// FR-CE-07: what Windows Update itself knows about this PC's patch level, read unelevated from its own last search (no new search
/// online): when it last searched successfully, the software updates still waiting (hidden ones included), when the most recent
/// quality update was installed, and any deferral or managed-server policy. Null members weren't read.
/// </summary>
public sealed record CeWindowsPatchFacts(
    DateTimeOffset? LastSearchSuccessUtc,
    IReadOnlyList<CeWindowsPendingUpdate>? Pending,
    DateTimeOffset? LastQualityUpdateUtc,
    IReadOnlyList<CeWindowsUpdatePolicy> Policies);

/// <summary>FR-CE-07: the limits the Windows patch-level check uses.</summary>
public static class CeWindowsPatchRules
{
    /// <summary>A last successful search older than this can't support a pass.</summary>
    public static readonly TimeSpan SearchFreshFor = TimeSpan.FromDays(3);

    /// <summary>
    /// Quality updates ship monthly (the second Tuesday), so a most recent one older than this, with nothing waiting, suggests
    /// Windows Update isn't being offered them.
    /// </summary>
    public static readonly TimeSpan QualityUpdateFreshFor = TimeSpan.FromDays(45);
}
