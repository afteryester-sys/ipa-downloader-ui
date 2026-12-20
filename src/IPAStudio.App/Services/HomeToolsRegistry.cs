using IPAStudio.App.ViewModels;
using IPAStudio.Core.Services;

namespace IPAStudio.App.Services;

/// <summary>
/// Descriptor for a top-level tool available from the Home Screen toolbar ("Primary" + "More" popover)
/// and the 2-layer Radial Tool Wheel.
/// </summary>
public sealed record HomeToolDefinition(
    string Id,
    Page TargetPage,
    string TitleKey,
    string ShortTitleKey,
    string DescriptionKey,
    string Glyph,
    bool IsNew = false);

/// <summary>
/// Single source of truth for splitting tools between the primary 5-slot Home bar / Wheel Layer 1
/// and the secondary "More" menu / Wheel Layer 2, persisted in <see cref="AppSettings.PinnedHomeTools"/>.
/// </summary>
public static class HomeToolsRegistry
{
    public const int PrimarySlotCount = 5;

    public static readonly IReadOnlyList<HomeToolDefinition> AllTools =
    [
        new("DirectDownload", Page.DirectDownload, "L.Tools.DownloadIpa",    "L.ToolWheel.Short.Direct",      "L.Tools.Desc.DownloadIpa",    "\uE896"),
        new("Firmware",       Page.Firmware,       "L.Tools.Firmware",       "L.ToolWheel.Short.Firmware",    "L.Tools.Desc.Firmware",       "\uE8EA"),
        new("ICloud",         Page.ICloud,         "L.Tools.ICloud",         "L.ToolWheel.Short.ICloud",      "L.Tools.Desc.ICloud",         "\uE753"),
        new("MediaExport",    Page.MediaExport,    "L.Tools.MediaExport",    "L.ToolWheel.Short.MediaExport", "L.Tools.Desc.MediaExport",    "\uEB9F"),
        new("DataTransfer",   Page.DataTransfer,   "L.Tools.DataTransfer",   "L.ToolWheel.Short.Transfer",    "L.Tools.Desc.DataTransfer",   "\uE8AB"),
        new("Ringtones",      Page.Ringtones,      "L.Tools.Ringtones",      "L.ToolWheel.Short.Ringtones",   "L.Tools.Desc.Ringtones",      "\uE8D6"),
        new("FairPlay",       Page.FairPlay,       "L.Tools.FairPlay",       "L.ToolWheel.Short.FairPlay",    "L.Tools.Desc.FairPlay",       "\uE72E", IsNew: true),
        new("MediaConverter", Page.MediaConverter, "L.Tools.MediaConverter", "L.ToolWheel.Short.Converter",   "L.Tools.Desc.MediaConverter", "\uE768"),
        new("Statistics",     Page.Statistics,     "L.Tools.Statistics",     "L.ToolWheel.Short.Stats",       "L.Tools.Desc.Statistics",     "\uE9D9"),
        new("IpaCatalogs",    Page.IpaCatalogs,    "L.Tools.IpaCatalogs",    "L.ToolWheel.Short.Catalog",     "L.Tools.Desc.IpaCatalogs",    "\uE8B7"),
    ];

    public static readonly string[] DefaultPrimaryIds =
    [
        "DirectDownload",
        "Firmware",
        "ICloud",
        "MediaExport",
        "DataTransfer",
    ];

    public static (IReadOnlyList<HomeToolDefinition> Primary, IReadOnlyList<HomeToolDefinition> Secondary) ResolveSplit(
        IReadOnlyList<string>? savedPrimaryIds)
    {
        var byId = AllTools.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);
        var primary = new List<HomeToolDefinition>(PrimarySlotCount);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (savedPrimaryIds is { Count: > 0 })
        {
            foreach (var id in savedPrimaryIds)
            {
                if (primary.Count >= PrimarySlotCount) break;
                if (string.IsNullOrWhiteSpace(id)) continue;
                if (byId.TryGetValue(id.Trim(), out var def) && seen.Add(def.Id))
                    primary.Add(def);
            }
        }

        // Fill any missing slots from the default primary list.
        foreach (var id in DefaultPrimaryIds)
        {
            if (primary.Count >= PrimarySlotCount) break;
            if (byId.TryGetValue(id, out var def) && seen.Add(def.Id))
                primary.Add(def);
        }

        var secondary = AllTools.Where(t => !seen.Contains(t.Id)).ToList();
        return (primary, secondary);
    }

    public static List<string> PinToolToPrimary(IReadOnlyList<string>? currentSavedIds, string toolIdToPin)
    {
        var (primary, _) = ResolveSplit(currentSavedIds);
        var ids = primary.Select(t => t.Id).ToList();

        if (ids.Any(id => string.Equals(id, toolIdToPin, StringComparison.OrdinalIgnoreCase)))
            return ids;

        if (!AllTools.Any(t => string.Equals(t.Id, toolIdToPin, StringComparison.OrdinalIgnoreCase)))
            return ids;

        if (ids.Count >= PrimarySlotCount)
            ids[^1] = toolIdToPin;
        else
            ids.Add(toolIdToPin);

        return ids;
    }
}
