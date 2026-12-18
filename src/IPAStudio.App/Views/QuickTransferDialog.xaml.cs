using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using IPAStudio.App.Services;
using IPAStudio.App.ViewModels;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Models;
using IPAStudio.Core.Services;
using Microsoft.Win32;

namespace IPAStudio.App.Views;

/// <summary>
/// Routes files intelligently to their native iOS destinations or app sandboxes (iMazing-style):
/// - IPAs -> direct Home Screen installation via installd
/// - Photos & Videos -> direct Camera Roll import via PhotoService into native Photos
/// - Contacts -> vCard parsing and direct transfer for 1-tap phone book import
/// - Books -> Apple Books or reader
/// - Other media & docs -> specialized player or file manager via Apple File Sharing (house_arrest)
/// </summary>
public partial class QuickTransferDialog : Window
{
    private sealed record DestinationOption(
        string Label,
        FileSharingApp? App,
        bool IsRecommended,
        string MatchReason,
        bool IsAuto);

    private readonly Device _device;
    private readonly FileSharingService _sharing;
    private readonly OperationService _operations;
    private readonly PhotoService? _photos;
    private QuickTransferService? _quickTransfer;
    private readonly CancellationTokenSource _cts = new();

    private List<string> _rawFilePaths = new();
    private IReadOnlyList<FileSharingApp> _availableApps = Array.Empty<FileSharingApp>();
    private FileSharingApp? _userSelectedApp;
    private bool _forceSelectedApp;
    private bool _isBusy;
    private bool _isRefreshing;
    private bool _isClosed;
    private int _activeAsyncOps;

    public QuickTransferDialog(
        Device device,
        FileSharingService sharing,
        OperationService operations,
        PhotoService? photos = null,
        QuickTransferService? quickTransfer = null,
        IEnumerable<string>? initialFiles = null)
    {
        InitializeComponent();
        _device = device;
        _sharing = sharing;
        _operations = operations;
        _photos = photos ?? App.Services?.GetService(typeof(PhotoService)) as PhotoService;
        _quickTransfer = quickTransfer ?? App.Services?.GetService(typeof(QuickTransferService)) as QuickTransferService;
        DeviceLine.Text = Loc.Format("L.QuickTransfer.Device", device.Name);
        if (initialFiles != null)
        {
            SetFiles(initialFiles);
        }
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        DestinationPicker.IsEnabled = false;
        DestinationHint.Text = Loc.Get("L.QuickTransfer.ScanningApps");
        _activeAsyncOps++;
        try
        {
            var scan = await _sharing.GetAvailableAppsAsync(_device.Udid, _cts.Token);
            if (_isClosed) return;
            _availableApps = scan.Apps;

            DestinationPicker.IsEnabled = true;
            RefreshState();

            if (_availableApps.Count == 0)
            {
                DestinationHint.Text = scan.HasInfrastructureErrors
                    ? Loc.Format("L.QuickTransfer.ScanFailed", FirstScanError(scan))
                    : Loc.Get("L.QuickTransfer.NoFileSharingApps");
            }
            else if (scan.HasInfrastructureErrors)
            {
                DestinationHint.Text = Loc.Format("L.QuickTransfer.ScanPartial", _availableApps.Count,
                    scan.CheckedApps, FirstScanError(scan));
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            if (!_isClosed) DestinationHint.Text = Loc.Format("L.QuickTransfer.ScanFailed", ex.Message);
        }
        finally
        {
            ReleaseAsyncOp();
        }
    }

    private static string FirstScanError(FileSharingScanResult scan)
    {
        const int maxLength = 180;
        var error = scan.InfrastructureErrors.FirstOrDefault() ?? Loc.Get("L.QuickTransfer.UnknownScanError");
        return error.Length <= maxLength ? error : error[..maxLength] + "…";
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        var accepted = !_isBusy && e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = accepted ? DragDropEffects.Copy : DragDropEffects.None;
        DropZone.BorderBrush = accepted ? (Brush)FindResource("Brush.Accent") : (Brush)FindResource("Brush.Border");
        e.Handled = true;
    }

    private void OnDragLeave(object sender, DragEventArgs e) =>
        DropZone.BorderBrush = (Brush)FindResource("Brush.Border");

    private void OnDrop(object sender, DragEventArgs e)
    {
        DropZone.BorderBrush = (Brush)FindResource("Brush.Border");
        e.Handled = true;
        if (!_isBusy && e.Data.GetData(DataFormats.FileDrop) is string[] paths)
        {
            SetFiles(paths);
        }
    }

    private void OnBrowseClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var dialog = new OpenFileDialog
        {
            Title = Loc.Get("L.QuickTransfer.Browse"),
            Multiselect = true,
            Filter = Loc.Get("L.QuickTransfer.FilterAll"),
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) == true)
        {
            SetFiles(dialog.FileNames);
        }
    }

    private void OnClearClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        _rawFilePaths.Clear();
        _userSelectedApp = null;
        _forceSelectedApp = false;
        RefreshState();
    }

    private void SetFiles(IEnumerable<string> paths)
    {
        _rawFilePaths = paths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        _userSelectedApp = null;
        _forceSelectedApp = false;
        RefreshState();
    }

    private void OnDestinationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isRefreshing) return;
        if (DestinationPicker.SelectedItem is DestinationOption option)
        {
            if (option.IsAuto || option.App == null)
            {
                _userSelectedApp = null;
                _forceSelectedApp = false;
            }
            else
            {
                _userSelectedApp = option.App;
                _forceSelectedApp = true;
            }
            RefreshState();
        }
    }

    private void RefreshState()
    {
        if (FilesList is null || DestinationPicker is null) return;
        _isRefreshing = true;

        try
        {
            var expanded = QuickTransferService.ExpandPathsWithRelativeFolders(_rawFilePaths)
                .Select(x => x.FullPath)
                .ToList();

            var preliminary = expanded
                .Select(p => FileClassifier.Describe(p, _userSelectedApp?.Name))
                .ToList();

            var ranked = AppRecommendationEngine.RankApps(preliminary, _availableApps);

            var options = new List<DestinationOption>
            {
                new("Автоматически (умный выбор по типу файла)", null, false,
                    "Фото, рингтоны и IPA идут в системные разделы; документы, книги и аудио — в лучшее приложение «Файлы».",
                    IsAuto: true)
            };

            foreach (var score in ranked)
            {
                options.Add(new DestinationOption(
                    $"Файлы → {score.DisplayName}",
                    score.App,
                    score.IsRecommended,
                    score.MatchReason,
                    IsAuto: false));
            }

            FileSharingApp? activeApp = _forceSelectedApp && _userSelectedApp != null
                ? _availableApps.FirstOrDefault(a =>
                    string.Equals(a.BundleId, _userSelectedApp.BundleId, StringComparison.OrdinalIgnoreCase))
                  ?? _userSelectedApp
                : (ranked.Count > 0 ? ranked[0].App : null);

            var finalPayloads = QuickTransferService.ClassifyPayloads(
                _rawFilePaths,
                _forceSelectedApp ? _userSelectedApp : null,
                _availableApps,
                forceSelectedApp: _forceSelectedApp);

            FilesList.ItemsSource = finalPayloads;
            DestinationPicker.ItemsSource = options;

            if (_forceSelectedApp && _userSelectedApp != null)
            {
                var matchingOption = options.FirstOrDefault(o =>
                    !o.IsAuto && o.App != null &&
                    string.Equals(o.App.BundleId, _userSelectedApp.BundleId, StringComparison.OrdinalIgnoreCase));
                DestinationPicker.SelectedItem = matchingOption ?? options[0];
            }
            else
            {
                DestinationPicker.SelectedIndex = 0;
            }

            // Update destination hint text
            var hasOnlyCameraRoll = finalPayloads.Count > 0 && finalPayloads.All(p => FileClassifier.IsCameraRollMedia(p.FullPath));
            var hasOnlyIpa = finalPayloads.Count > 0 && finalPayloads.All(p => p.Category == FileCategory.App);
            var hasOnlyRingtones = finalPayloads.Count > 0 && finalPayloads.All(p => QuickTransferService.IsRingtoneFile(p.FullPath));
            var hasOnlyContacts = finalPayloads.Count > 0 && finalPayloads.All(p => p.Category == FileCategory.Contact);

            if (_forceSelectedApp && _userSelectedApp != null)
            {
                DestinationHint.Text = $"Все выбранные файлы (кроме IPA) будут сохранены в «Файлы» → На моём iPhone → {_userSelectedApp.Name}.";
            }
            else if (hasOnlyIpa)
            {
                DestinationHint.Text = Loc.Get("L.QuickTransfer.TargetInstall") + " — " + Loc.Get("L.QuickTransfer.Supported");
            }
            else if (hasOnlyRingtones)
            {
                DestinationHint.Text = "Рингтоны .m4r установятся прямо в Настройки → Звуки и тактильные сигналы → Рингтон.";
            }
            else if (hasOnlyCameraRoll)
            {
                DestinationHint.Text = activeApp != null
                    ? $"Импорт в «Фото». Если на iPhone включена «Медиатека iCloud», файлы также появятся в «Файлы» → На моём iPhone → {activeApp.Name} → IPA Studio Photos."
                    : Loc.Get("L.QuickTransfer.TargetPhotos") + " — " + Loc.Get("L.QuickTransfer.Supported");
            }
            else if (hasOnlyContacts)
            {
                DestinationHint.Text = activeApp != null
                    ? $"Контакты .vcf сохранятся в «Файлы» → На моём iPhone → {activeApp.Name} (нажмите для импорта в 1 тап)."
                    : Loc.Get("L.QuickTransfer.TargetContacts") + " — " + Loc.Get("L.QuickTransfer.ContactImportHint");
            }
            else if (activeApp != null)
            {
                DestinationHint.Text = $"Файлы будут записаны и проверены в «Файлы» → На моём iPhone → {activeApp.Name}.";
            }
            else if (_availableApps.Count == 0)
            {
                DestinationHint.Text = Loc.Get("L.QuickTransfer.NoFileSharingApps");
            }
            else
            {
                DestinationHint.Text = Loc.Get("L.QuickTransfer.FileSharingHint");
            }

            SummaryLine.Text = Loc.Format("L.QuickTransfer.Summary", finalPayloads.Count);
            EmptyState.Visibility = finalPayloads.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ResultState.Visibility = finalPayloads.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

            TransferButton.IsEnabled = !_isBusy && finalPayloads.Count > 0;
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private async void OnTransferClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _isClosed) return;
        _isBusy = true;
        _activeAsyncOps++;
        TransferButton.IsEnabled = false;
        DestinationPicker.IsEnabled = false;
        ResultState.Visibility = Visibility.Collapsed;
        ProgressState.Visibility = Visibility.Visible;

        var op = _operations.Start(new Operation(
            OperationKind.Transfer,
            ViewModels.Page.Devices,
            "Быстрый перенос",
            _device.Name,
            _device,
            cancel: () => { try { _cts.Cancel(); } catch (ObjectDisposedException) { } }));

        try
        {
            var destination = _forceSelectedApp ? _userSelectedApp : null;
            var quickTransfer = _quickTransfer ??= new QuickTransferService(
                _sharing,
                _photos,
                App.Services?.GetService(typeof(AirTrafficPhotoSyncService)) as AirTrafficPhotoSyncService,
                App.Services?.GetService(typeof(RingtoneService)) as RingtoneService);

            var transferProgress = new Progress<QuickTransferProgress>(p =>
            {
                if (_isClosed) return;
                ProgressBarControl.Value = p.Percent;
                op.Progress = p.Percent;
                var currentNum = Math.Min(p.CompletedCount + 1, Math.Max(1, p.TotalCount));
                if (!string.IsNullOrWhiteSpace(p.StatusDetail))
                {
                    ProgressLabel.Text = p.StatusDetail;
                    ProgressSpeedLabel.Text = p.SpeedText;
                    op.Detail = p.StatusDetail;
                }
                else if (!string.IsNullOrWhiteSpace(p.SpeedText))
                {
                    var line = Loc.Format("L.QuickTransfer.CopyingFile", currentNum, p.TotalCount, p.CurrentFile, destination?.Name ?? Loc.Get("L.QuickTransfer.DeviceDownloads"));
                    ProgressLabel.Text = line;
                    ProgressSpeedLabel.Text = p.SpeedText;
                    op.Detail = line;
                }
                else
                {
                    var line = Loc.Format("L.QuickTransfer.ImportingFile", currentNum, p.TotalCount);
                    ProgressLabel.Text = line;
                    ProgressSpeedLabel.Text = p.CurrentFile;
                    op.Detail = line;
                }
            });

            var result = await quickTransfer.TransferAsync(
                _device.Udid,
                _rawFilePaths,
                destination,
                transferProgress,
                _cts.Token,
                forceSelectedApp: _forceSelectedApp);

            if (_isClosed)
            {
                if (result.Success) op.Finish(OperationState.Done);
                else op.Finish(OperationState.Failed, result.ErrorMessage);
                return;
            }

            if (result.IpaFiles.Count > 0)
            {
                _operations.StartQueueOperation(OperationKind.Install, ViewModels.Page.Devices,
                    Loc.Get("L.Ops.Kind.Install"), _device.Name, _device,
                    q => q.BuildFromIpaFiles(result.IpaFiles, _device));
            }

            if (!result.Success && !string.IsNullOrWhiteSpace(result.ErrorMessage))
            {
                op.Finish(OperationState.Failed, result.ErrorMessage);
                ProgressBarControl.Value = 0;
                ProgressSpeedLabel.Text = string.Empty;
                ProgressLabel.Text = Loc.Format("L.QuickTransfer.TransferFailed", result.ErrorMessage);
                CancelButton.Content = Loc.Get("L.QuickTransfer.CloseAfterError");
                CancelButton.IsEnabled = true;
                return;
            }

            op.Finish(OperationState.Done);
            ProgressBarControl.Value = 100;
            ProgressSpeedLabel.Text = string.Empty;

            var summaryParts = new List<string>();
            if (result.PhotosCopied > 0) summaryParts.Add($"фото/видео: {result.PhotosCopied}");
            if (result.RingtonesInstalled > 0) summaryParts.Add($"рингтонов: {result.RingtonesInstalled}");
            if (result.ContactsCopied > 0) summaryParts.Add($"контактов: {result.ContactsCopied}");
            if (result.AppFilesCopied > 0) summaryParts.Add($"файлов: {result.AppFilesCopied}");
            if (result.IpaFiles.Count > 0) summaryParts.Add($"IPA в очереди: {result.IpaFiles.Count}");

            var summary = summaryParts.Count > 0
                ? $"Готово ({string.Join(", ", summaryParts)})."
                : Loc.Format("L.QuickTransfer.VerifiedAllFull",
                    result.PhotosCopied,
                    result.ContactsCopied,
                    result.AppFilesCopied,
                    result.IpaFiles.Count);

            if (result.DestinationLocations != null && result.DestinationLocations.Count > 0)
            {
                summary += "\n\nГде искать на iPhone:\n• " + string.Join("\n• ", result.DestinationLocations);
            }
            if (result.ICloudPhotosDetected && result.PhotosCopied > 0)
            {
                summary += "\n\nНа iPhone включена «Медиатека iCloud» — откройте файлы в приложении «Файлы» и при желании нажмите «Сохранить изображение / видео».";
            }

            ProgressLabel.Text = summary;
            CancelButton.Content = Loc.Get("L.QuickTransfer.CloseAfterError");
            CancelButton.IsEnabled = true;

            if (App.Services?.GetService(typeof(ViewModels.ShellViewModel)) is ViewModels.ShellViewModel shell)
            {
                shell.ShowToast(Loc.Get("L.QuickTransfer.Title"), summaryParts.Count > 0 ? $"Готово: {string.Join(", ", summaryParts)}" : summary, "✓");
            }
        }
        catch (OperationCanceledException)
        {
            op.Finish(OperationState.Cancelled);
            if (!_isClosed) Close();
        }
        catch (ObjectDisposedException)
        {
            op.Finish(OperationState.Cancelled);
            if (!_isClosed) Close();
        }
        catch (Exception ex)
        {
            op.Finish(OperationState.Failed, ex.Message);
            IPAStudio.Core.Diagnostics.AppLog.Warn($"QuickTransfer dialog error: {ex.Message}");
            if (!_isClosed)
            {
                ProgressBarControl.Value = 0;
                ProgressSpeedLabel.Text = string.Empty;
                ProgressLabel.Text = Loc.Format("L.QuickTransfer.TransferFailed", ex.Message);
                CancelButton.Content = Loc.Get("L.QuickTransfer.CloseAfterError");
                CancelButton.IsEnabled = true;
            }
        }
        finally
        {
            _isBusy = false;
            ReleaseAsyncOp();
        }
    }

    private static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec >= 1_048_576) return $"{bytesPerSec / 1_048_576.0:0.0} MB/s";
        if (bytesPerSec >= 1024) return $"{bytesPerSec / 1024.0:0.0} KB/s";
        return $"{bytesPerSec:0} B/s";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1_073_741_824) return $"{bytes / 1_073_741_824.0:0.0} GB";
        if (bytes >= 1_048_576) return $"{bytes / 1_048_576.0:0.0} MB";
        if (bytes >= 1024) return $"{bytes / 1024.0:0.0} KB";
        return $"{bytes} B";
    }

    private void OnCancelClicked(object sender, RoutedEventArgs e)
    {
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        if (_activeAsyncOps <= 0)
        {
            _cts.Dispose();
        }
        base.OnClosed(e);
    }

    private void ReleaseAsyncOp()
    {
        if (_activeAsyncOps > 0) _activeAsyncOps--;
        if (_isClosed && _activeAsyncOps <= 0)
        {
            try { _cts.Dispose(); } catch (ObjectDisposedException) { }
        }
    }
}
