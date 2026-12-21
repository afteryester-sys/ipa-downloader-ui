using IPAStudio.Core.Models;

namespace IPAStudio.Core.Services.ICloud;

/// <summary>Pure filtering helpers for iCloud contacts and notes search boxes.</summary>
public static class ICloudSearch
{
    /// <summary>
    /// Filters contacts by name, company, notes, phones (including normalized digit match), or emails.
    /// Case-insensitive across Latin and Cyrillic.
    /// </summary>
    public static List<ICloudContact> FilterContacts(IEnumerable<ICloudContact> contacts, string? query)
    {
        if (contacts is null) return new();
        var trimmed = query?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return contacts.ToList();

        var queryDigits = ExtractDigits(trimmed);

        return contacts.Where(c => MatchesContact(c, trimmed, queryDigits)).ToList();
    }

    /// <summary>
    /// Filters notes by title, snippet, folder, or body (when already loaded).
    /// Case-insensitive across Latin and Cyrillic.
    /// </summary>
    public static List<ICloudNote> FilterNotes(IEnumerable<ICloudNote> notes, string? query)
    {
        if (notes is null) return new();
        var trimmed = query?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return notes.ToList();

        return notes.Where(n => MatchesNote(n, trimmed)).ToList();
    }

    private static bool MatchesContact(ICloudContact c, string query, string queryDigits)
    {
        if (Contains(c.FirstName, query)) return true;
        if (Contains(c.LastName, query)) return true;
        if (Contains(c.DisplayName, query)) return true;
        if (Contains(c.Company, query)) return true;
        if (Contains(c.Notes, query)) return true;

        if (c.Phones is not null)
        {
            foreach (var p in c.Phones)
            {
                if (Contains(p.Value, query)) return true;
                if (queryDigits.Length >= 3 && ExtractDigits(p.Value).Contains(queryDigits, StringComparison.Ordinal))
                    return true;
            }
        }

        if (c.Emails is not null)
        {
            foreach (var e in c.Emails)
            {
                if (Contains(e.Value, query)) return true;
            }
        }

        return false;
    }

    private static bool MatchesNote(ICloudNote n, string query)
    {
        if (Contains(n.Title, query)) return true;
        if (Contains(n.Snippet, query)) return true;
        if (Contains(n.Folder, query)) return true;
        if (Contains(n.Body, query)) return true;
        return false;
    }

    private static bool Contains(string? source, string value)
        => !string.IsNullOrEmpty(source) && source.Contains(value, StringComparison.OrdinalIgnoreCase);

    private static string ExtractDigits(string? input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        Span<char> buf = input.Length <= 64 ? stackalloc char[input.Length] : new char[input.Length];
        var idx = 0;
        foreach (var ch in input)
        {
            if (char.IsAsciiDigit(ch)) buf[idx++] = ch;
        }
        return idx == 0 ? "" : new string(buf[..idx]);
    }
}
