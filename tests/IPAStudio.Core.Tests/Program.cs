namespace IPAStudio.Core.Tests;

using System;

public static class Program
{
    public static int Main(string[] args)
    {
        Console.WriteLine("=== Running Core Unit Tests ===");
        try
        {
            Console.WriteLine("\n--- AirTrafficPhotoSyncTests ---");
            AirTrafficPhotoSyncTests.RunAll();

            Console.WriteLine("\n--- DialogNotificationUpdateTests ---");
            DialogNotificationUpdateTests.RunAll();

            Console.WriteLine("\n--- QuickTransferTests ---");
            QuickTransferTests.RunAll();

            Console.WriteLine("\n--- MediaExportAndIconTests ---");
            MediaExportAndIconTests.RunAll();

            Console.WriteLine("\n--- BugReportTests ---");
            BugReportTests.RunAll();

            Console.WriteLine("\n--- MediaConverterTests ---");
            MediaConverterTests.RunAll();

            Console.WriteLine("\n--- PurchasesAndDeviceToolsTests ---");
            PurchasesAndDeviceToolsTests.RunAll();

            Console.WriteLine("\n--- DeviceDetectionAndSessionTests ---");
            DeviceDetectionAndSessionTests.RunAll();

            Console.WriteLine("\n--- PhotoSafetyScannerTests ---");
            PhotoSafetyScannerTests.RunAll();

            Console.WriteLine("\n--- DataTransferTests ---");
            DataTransferTests.RunAll();

            Console.WriteLine("\n--- InstallAndCacheTests ---");
            InstallAndCacheTests.RunAll();

            Console.WriteLine("\n--- CloudAppRecoveryTests ---");
            CloudAppRecoveryTests.RunAll();

            Console.WriteLine("\n--- NativePathHelperTests ---");
            NativePathHelperTests.RunAll();

            Console.WriteLine("\n--- RingtoneServiceTests ---");
            RingtoneServiceTests.RunAll();

            Console.WriteLine("\n--- FairPlaySyncServiceTests ---");
            FairPlaySyncServiceTests.RunAll();

            Console.WriteLine("\n--- ICloudEnhancementsTests ---");
            ICloudEnhancementsTests.RunAll();

            Console.WriteLine("\n--- SessionAndPurchaseRecoveryTests ---");
            SessionAndPurchaseRecoveryTests.RunAll();

            Console.WriteLine("\n--- DependencyServiceTests ---");
            DependencyServiceTests.RunAll();

            Console.WriteLine("\n--- FirmwareTests ---");
            FirmwareTests.RunAll();

            Console.WriteLine("\n--- V18160EnhancementsTests ---");
            V18160EnhancementsTests.RunAll();

            RemoteControlTests.RunAll();

            Console.WriteLine("\n--- AppearanceSettingsTests ---");
            AppearanceSettingsTests.RunAll();

            Console.WriteLine("\n[ALL C# TESTS PASSED SUCCESSFULLY]");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"\nTEST FAILED: {ex.Message}\n{ex.StackTrace}");
            return 1;
        }
    }
}
