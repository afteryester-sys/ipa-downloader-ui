using System;
using System.Collections.Generic;
using System.IO;
using IPAStudio.Core.Models;
using IPAStudio.Core.Services.ICloud;

namespace IPAStudio.Core.Tests;

public static class ICloudEnhancementsTests
{
    public static void RunAll()
    {
        TestStateStoreRoundTripAndDelete();
        TestStateStoreHandlesCorruptAndComplete();
        TestSafeFileNameDeterministicAndIsolated();
        TestFilterContacts();
        TestFilterNotes();
        Console.WriteLine("  [OK] ICloudEnhancementsTests passed.");
    }

    private static void TestStateStoreRoundTripAndDelete()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"IPAStudio_ICloudState_{Guid.NewGuid():N}");
        try
        {
            var store = new ICloudDownloadStateStore(tempDir);
            var state = new ICloudPendingDownloadState
            {
                AccountName = "User@iCloud.com",
                Folder = @"C:\Photos\Trip",
                AlbumName = "Лето 2026",
                AlbumRecordName = "alb-123",
                TotalCount = 3,
                DoneCount = 1,
                FailedCount = 0,
                CurrentIndex = 1,
                IsPaused = true,
                Queue = new List<ICloudAsset>
                {
                    new() { RecordName = "r1", FileName = "IMG_0001.HEIC", DownloadUrl = "https://example.com/1" },
                    new() { RecordName = "r2", FileName = "IMG_0002.HEIC", DownloadUrl = "https://example.com/2" },
                    new() { RecordName = "r3", FileName = "IMG_0003.MOV", DownloadUrl = "https://example.com/3", IsVideo = true },
                }
            };

            store.Save(state);
            var loaded = store.Load("user@icloud.com");
            Assert(loaded is not null, "Expected saved download state to reload case-insensitively.");
            Assert(loaded!.AlbumName == "Лето 2026", "Album name mismatch.");
            Assert(loaded.CurrentIndex == 1 && loaded.RemainingCount == 2, "Remaining count mismatch.");
            Assert(loaded.IsPaused, "Paused flag mismatch.");
            Assert(loaded.Queue.Count == 3 && loaded.Queue[2].IsVideo, "Queue contents mismatch.");
            Assert(loaded.ToAlbum()?.RecordName == "alb-123", "ToAlbum reconstruction mismatch.");

            // Overwrite with updated index
            state.CurrentIndex = 2;
            state.DoneCount = 2;
            state.IsPaused = false;
            store.Save(state);
            var reloaded = store.Load("USER@ICLOUD.COM");
            Assert(reloaded is not null && reloaded.CurrentIndex == 2 && reloaded.RemainingCount == 1, "Overwrite failed.");

            // Delete clears cleanly
            store.Clear("user@icloud.com");
            Assert(store.Load("user@icloud.com") is null, "State should be null after Clear.");
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void TestStateStoreHandlesCorruptAndComplete()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"IPAStudio_ICloudCorrupt_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            var store = new ICloudDownloadStateStore(tempDir);

            // Corrupt JSON should return null without throwing
            var corruptPath = store.GetFilePath("bad@icloud.com");
            File.WriteAllText(corruptPath, "{not valid json");
            Assert(store.Load("bad@icloud.com") is null, "Corrupt JSON should return null.");

            // Completed queue (CurrentIndex >= Queue.Count) should return null
            store.Save(new ICloudPendingDownloadState
            {
                AccountName = "done@icloud.com",
                Folder = @"C:\Photos",
                TotalCount = 1,
                CurrentIndex = 1,
                Queue = new List<ICloudAsset> { new() { RecordName = "r1", FileName = "a.jpg" } }
            });
            Assert(store.Load("done@icloud.com") is null, "Completed queue should return null.");
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void TestSafeFileNameDeterministicAndIsolated()
    {
        var a1 = ICloudDownloadStateStore.ComputeSafeFileName("Alice@iCloud.com");
        var a2 = ICloudDownloadStateStore.ComputeSafeFileName("  alice@icloud.com ");
        var b = ICloudDownloadStateStore.ComputeSafeFileName("bob@icloud.com");

        Assert(a1 == a2, "Safe filename must normalize casing and whitespace.");
        Assert(a1 != b, "Different accounts must map to different files.");
        Assert(a1.EndsWith(".json", StringComparison.Ordinal), "Safe filename must end with .json.");
        Assert(a1.IndexOfAny(Path.GetInvalidFileNameChars()) < 0, "Safe filename contains invalid chars.");
    }

    private static void TestFilterContacts()
    {
        var contacts = new List<ICloudContact>
        {
            new()
            {
                FirstName = "Анна",
                LastName = "Фролова",
                Company = "Apple Service",
                Phones = { new ICloudLabelledValue { Value = "+7 (923) 721-99-13", Label = "mobile" } },
                Emails = { new ICloudLabelledValue { Value = "anna@example.com", Label = "work" } },
            },
            new()
            {
                FirstName = "John",
                LastName = "Doe",
                Company = "Studio",
                Phones = { new ICloudLabelledValue { Value = "+1 555 010 9988" } },
            }
        };

        Assert(ICloudSearch.FilterContacts(contacts, "").Count == 2, "Empty query returns all contacts.");
        Assert(ICloudSearch.FilterContacts(contacts, "фрол").Count == 1, "Cyrillic substring match failed.");
        Assert(ICloudSearch.FilterContacts(contacts, "923721").Count == 1, "Normalized digit phone search failed.");
        Assert(ICloudSearch.FilterContacts(contacts, "EXAMPLE.COM").Count == 1, "Case-insensitive email search failed.");
        Assert(ICloudSearch.FilterContacts(contacts, "studio").Count == 1, "Company search failed.");
        Assert(ICloudSearch.FilterContacts(contacts, "nonexistent").Count == 0, "Expected zero matches.");
    }

    private static void TestFilterNotes()
    {
        var notes = new List<ICloudNote>
        {
            new() { RecordName = "n1", Title = "Покупо4ки на сегодня", Snippet = "сыр и хлеб", Folder = "Личное" },
            new() { RecordName = "n2", Title = "Фильмы:", Snippet = "1. жизнь Чака", Folder = "Разное", Body = "Интерстеллар" },
        };

        Assert(ICloudSearch.FilterNotes(notes, null).Count == 2, "Null query returns all notes.");
        Assert(ICloudSearch.FilterNotes(notes, "сыр").Count == 1, "Snippet search failed.");
        Assert(ICloudSearch.FilterNotes(notes, "личное").Count == 1, "Folder search failed.");
        Assert(ICloudSearch.FilterNotes(notes, "чака").Count == 1, "Cyrillic snippet match failed.");
        Assert(ICloudSearch.FilterNotes(notes, "интерстеллар").Count == 1, "Loaded body search failed.");
        Assert(ICloudSearch.FilterNotes(notes, "missing").Count == 0, "Expected zero note matches.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"ICloudEnhancementsTests: {message}");
    }
}
