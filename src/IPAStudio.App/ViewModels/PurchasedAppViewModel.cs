using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Models;

namespace IPAStudio.App.ViewModels;

/// <summary>
/// UI presentation wrapper around <see cref="PurchasedApp"/> for the embedded
/// Purchases side panel in Direct Download.
/// </summary>
public sealed partial class PurchasedAppViewModel : ObservableObject
{
    public PurchasedApp Model { get; }

    public long AppStoreId => Model.AppStoreId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIcon))]
    private ImageSource? _iconImage;

    [ObservableProperty]
    private string? _iconUrl;

    [ObservableProperty]
    private string _name = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Subtitle))]
    private string _bundleId = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Subtitle))]
    private string _developer = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MetaLine))]
    private string _version = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MetaLine))]
    private string _category = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FormattedPrice))]
    [NotifyPropertyChangedFor(nameof(MetaLine))]
    private string? _price;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FormattedDate))]
    [NotifyPropertyChangedFor(nameof(MetaLine))]
    private DateTimeOffset? _purchaseDate;

    [ObservableProperty]
    private bool _isInQueue;

    [ObservableProperty]
    private bool _isSelected;

    public bool HasIcon => IconImage is not null;

    public string AppStoreIdText => AppStoreId > 0 ? $"id{AppStoreId}" : "";

    public string Subtitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Developer)) return Developer;
            if (!string.IsNullOrWhiteSpace(BundleId)) return BundleId;
            return AppStoreIdText;
        }
    }

    public string FormattedPrice
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Price)) return "";
            var trimmed = Price.Trim();
            if (trimmed.Equals("free", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("бесплатно", StringComparison.OrdinalIgnoreCase))
            {
                return Loc.Get("L.Direct.Purchases.Free");
            }

            if (decimal.TryParse(
                    trimmed.TrimStart('$', '€', '£', '₽'),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var num) && num <= 0m)
            {
                return Loc.Get("L.Direct.Purchases.Free");
            }

            return trimmed;
        }
    }

    public string FormattedDate
    {
        get
        {
            if (PurchaseDate is null) return "";
            var local = PurchaseDate.Value.ToLocalTime();
            var today = DateTimeOffset.Now.Date;
            var days = (int)(today - local.Date).TotalDays;
            return days switch
            {
                0 => Loc.Get("L.Direct.Purchases.Today"),
                1 => Loc.Get("L.Direct.Purchases.Yesterday"),
                >= 2 and <= 7 => Loc.Format("L.Direct.Purchases.DaysAgo", days),
                _ => local.ToString("dd.MM.yyyy")
            };
        }
    }

    public string MetaLine
    {
        get
        {
            var parts = new List<string>(4);
            if (!string.IsNullOrWhiteSpace(FormattedDate)) parts.Add(FormattedDate);
            if (!string.IsNullOrWhiteSpace(Version)) parts.Add($"v{Version}");
            if (!string.IsNullOrWhiteSpace(Category)) parts.Add(Category);
            if (!string.IsNullOrWhiteSpace(FormattedPrice)) parts.Add(FormattedPrice);
            return string.Join(" · ", parts);
        }
    }

    public PurchasedAppViewModel(PurchasedApp model)
    {
        Model = model;
        SyncFromModel();
    }

    public void SyncFromModel()
    {
        Name = Model.Name ?? "";
        BundleId = Model.BundleId ?? "";
        Developer = Model.Developer ?? "";
        Version = Model.Version ?? "";
        Category = Model.Category ?? "";
        Price = Model.Price;
        PurchaseDate = Model.PurchaseDate;

        if (!string.Equals(IconUrl, Model.IconUrl, StringComparison.Ordinal))
        {
            IconUrl = Model.IconUrl;
        }

        if (IconImage is null && !string.IsNullOrWhiteSpace(Model.CachedIconPath))
        {
            IconImage = DirectDownloadViewModel.LoadIconFile(Model.CachedIconPath);
        }

        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(FormattedPrice));
        OnPropertyChanged(nameof(FormattedDate));
        OnPropertyChanged(nameof(MetaLine));
    }
}
