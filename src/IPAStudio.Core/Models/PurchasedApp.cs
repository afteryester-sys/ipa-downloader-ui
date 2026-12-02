namespace IPAStudio.Core.Models;

/// <summary>Time window for filtering the user's App Store purchase history.</summary>
public enum PurchaseTimeFilter
{
    Day = 0,
    NinetyDays = 1,
    All = 2,
}

/// <summary>
/// An application present in the signed-in Apple ID's App Store purchase history.
/// </summary>
public sealed class PurchasedApp
{
    public required long AppStoreId { get; init; }
    public required string Name { get; init; }

    public string? BundleId { get; set; }
    public string? Developer { get; set; }
    public string? Version { get; set; }
    public string? Category { get; set; }
    public string? IconUrl { get; set; }
    public string? CachedIconPath { get; set; }
    public string? Price { get; set; }
    public string? Kind { get; set; }
    public DateTimeOffset? PurchaseDate { get; init; }
    public long? FileSizeBytes { get; set; }

    /// <summary>
    /// Converts this purchase record into an <see cref="AppEntry"/> suitable for
    /// <c>DownloadService.DownloadAsync</c>.
    /// </summary>
    public AppEntry ToAppEntry() => new()
    {
        Name = Name,
        AppStoreId = AppStoreId,
        BundleId = BundleId,
        IconUrl = IconUrl,
        CachedIconPath = CachedIconPath,
        Developer = Developer,
        LatestVersion = Version,
        Category = Category,
        FileSizeBytes = FileSizeBytes,
        License = LicenseState.Owned,
        IsProvisional = string.IsNullOrWhiteSpace(BundleId),
        HasLocalMetadata = true,
    };

    /// <summary>
    /// Filters purchases by time window (24h, 90 days, all) and optional search query.
    /// </summary>
    public static IReadOnlyList<PurchasedApp> FilterList(
        IEnumerable<PurchasedApp> items,
        PurchaseTimeFilter filter,
        string? searchQuery,
        DateTimeOffset? utcNow = null)
    {
        var now = utcNow ?? DateTimeOffset.UtcNow;
        var needle = searchQuery?.Trim() ?? "";

        return items.Where(p =>
        {
            if (filter == PurchaseTimeFilter.Day)
            {
                if (p.PurchaseDate is null || (now - p.PurchaseDate.Value) > TimeSpan.FromHours(24))
                    return false;
            }
            else if (filter == PurchaseTimeFilter.NinetyDays)
            {
                if (p.PurchaseDate is null || (now - p.PurchaseDate.Value) > TimeSpan.FromDays(90))
                    return false;
            }

            if (needle.Length > 0)
            {
                var matches = p.Name.Contains(needle, StringComparison.CurrentCultureIgnoreCase)
                    || (p.Developer?.Contains(needle, StringComparison.CurrentCultureIgnoreCase) ?? false)
                    || (p.BundleId?.Contains(needle, StringComparison.OrdinalIgnoreCase) ?? false)
                    || p.AppStoreId.ToString().Contains(needle, StringComparison.OrdinalIgnoreCase);
                if (!matches) return false;
            }

            return true;
        }).ToList();
    }
}
