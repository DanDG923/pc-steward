using PCSteward.Domain;

namespace PCSteward.Application;

/// <summary>
/// FR-AIV-02 (ADR-038 rule 3): one app's own update and about addresses, as its uninstall entry gives them. Unchecked: the source
/// policy decides whether either may be fetched.
/// </summary>
public sealed record AiVersionDeclaredUrls(string StableProductKey, string? UpdateInfoUrl, string? AboutUrl);

/// <summary>FR-AIV-01: one app no update source knows ("No update source"), as the latest scan listed it.</summary>
public sealed record AiVersionCandidateApp(string StableProductKey, string DisplayName, string? Publisher, string? InstalledVersion);

/// <summary>
/// Outside review question (b): of the apps no update source knows, how many have a page PC Steward may fetch, and where it comes
/// from. <see cref="DeclaredUsable"/> counts the apps whose own addresses pass the source policy, whether or not the owner also saved
/// one, which is the share the review asked about.
/// </summary>
public sealed record AiVersionSourceCoverage(int Apps, int OwnerSaved, int UpdateInfo, int AboutOnly, int DeclaredUsable)
{
    public int WithPage => OwnerSaved + UpdateInfo + AboutOnly;

    public int WithoutPage => Apps - WithPage;
}

/// <summary>
/// FR-AIV-01–02: builds the AI check's app list. Only apps no update source knows are given; each gets its candidate pages in the
/// policy's order (a URL the owner saved, the app's <c>URLUpdateInfo</c>, its <c>URLInfoAbout</c>). Nothing is fetched here.
/// </summary>
public static class AiVersionLookupApps
{
    public static IReadOnlyList<AiVersionLookupApp> Build(IEnumerable<AiVersionCandidateApp> apps, IEnumerable<AiVersionDeclaredUrls> declared, IReadOnlyDictionary<string, string> ownerSaved)
    {
        ArgumentNullException.ThrowIfNull(apps);
        ArgumentNullException.ThrowIfNull(declared);
        ArgumentNullException.ThrowIfNull(ownerSaved);
        Dictionary<string, AiVersionDeclaredUrls> byKey = new(StringComparer.Ordinal);
        foreach (AiVersionDeclaredUrls urls in declared) byKey.TryAdd(urls.StableProductKey, urls);

        List<AiVersionLookupApp> result = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (AiVersionCandidateApp app in apps)
        {
            if (string.IsNullOrWhiteSpace(app.StableProductKey) || string.IsNullOrWhiteSpace(app.DisplayName) || !seen.Add(app.StableProductKey)) continue;
            List<AiVersionSourceCandidate> sources = [];
            if (ownerSaved.TryGetValue(app.StableProductKey, out string? saved)) sources.Add(new(saved, AiVersionSourceOrigin.OwnerSaved));
            if (byKey.TryGetValue(app.StableProductKey, out AiVersionDeclaredUrls? own))
            {
                if (own.UpdateInfoUrl is not null) sources.Add(new(own.UpdateInfoUrl, AiVersionSourceOrigin.AppUpdateInfoUrl));
                if (own.AboutUrl is not null) sources.Add(new(own.AboutUrl, AiVersionSourceOrigin.AppInfoAboutUrl));
            }
            result.Add(new(app.StableProductKey, app.DisplayName, app.Publisher, app.InstalledVersion, sources));
        }
        return result;
    }

    /// <summary>Counts, for the preview, which apps have a page that may be fetched and where it comes from.</summary>
    public static AiVersionSourceCoverage Coverage(IReadOnlyCollection<AiVersionLookupApp> apps)
    {
        ArgumentNullException.ThrowIfNull(apps);
        int ownerSaved = 0, updateInfo = 0, aboutOnly = 0, declaredUsable = 0;
        foreach (AiVersionLookupApp app in apps)
        {
            switch (AiVersionSourcePolicy.Choose(app.Sources)?.Origin)
            {
                case AiVersionSourceOrigin.OwnerSaved: ownerSaved++; break;
                case AiVersionSourceOrigin.AppUpdateInfoUrl: updateInfo++; break;
                case AiVersionSourceOrigin.AppInfoAboutUrl: aboutOnly++; break;
            }
            if (AiVersionSourcePolicy.Choose(app.Sources.Where(source => source.Origin != AiVersionSourceOrigin.OwnerSaved)) is not null) declaredUsable++;
        }
        return new(apps.Count, ownerSaved, updateInfo, aboutOnly, declaredUsable);
    }
}
