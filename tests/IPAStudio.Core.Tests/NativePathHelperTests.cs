namespace IPAStudio.Core.Tests;

using System;
using IPAStudio.Core.Tools;

public static class NativePathHelperTests
{
    public static void RunAll()
    {
        TestOneDriveDetection();
        TestOneDriveOutputStagesLocally();
        TestLocalAsciiOutputStaysDirect();
        Console.WriteLine("NativePathHelperTests passed.");
    }

    private static void TestOneDriveDetection()
    {
        if (!NativePathHelper.IsOneDrivePath(@"C:\Users\after\OneDrive\Рабочий стол\Чеки\Teens.ipa"))
            throw new Exception("Expected OneDrive path to be detected.");

        if (!NativePathHelper.IsOneDrivePath(@"D:\OneDrive - Company\Apps\App.ipa"))
            throw new Exception("Expected OneDrive for Business path to be detected.");

        if (NativePathHelper.IsOneDrivePath(@"C:\IPAStudio\Downloads\App.ipa"))
            throw new Exception("Expected non-OneDrive local path not to be flagged as OneDrive.");
    }

    private static void TestOneDriveOutputStagesLocally()
    {
        var oneDriveOut = @"C:\Users\after\OneDrive\Desktop\Teens_6836433658.ipa";
        var target = NativePathHelper.ResolveSafeNativeOutputPath(oneDriveOut, 6836433658, out var stagedToMove);

        if (stagedToMove is null)
            throw new Exception("Expected OneDrive output path to stage locally and set stagedToMove.");

        if (!string.Equals(target, stagedToMove, StringComparison.OrdinalIgnoreCase))
            throw new Exception("Expected ipatoolTarget to match stagedToMove.");

        if (NativePathHelper.IsOneDrivePath(target))
            throw new Exception($"Expected staged path '{target}' to be outside OneDrive.");

        if (!NativePathHelper.IsPureAscii(target))
            throw new Exception($"Expected staged path '{target}' to be pure ASCII.");
    }

    private static void TestLocalAsciiOutputStaysDirect()
    {
        var localOut = @"C:\IPAStudio\Downloads\Teens_6836433658.ipa";
        var target = NativePathHelper.ResolveSafeNativeOutputPath(localOut, 6836433658, out var stagedToMove);

        if (stagedToMove is not null)
            throw new Exception("Expected pure ASCII local path not to require stagedToMove.");

        if (!string.Equals(target, localOut, StringComparison.OrdinalIgnoreCase))
            throw new Exception($"Expected direct path '{localOut}', got '{target}'.");
    }
}
