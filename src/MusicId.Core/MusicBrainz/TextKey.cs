using System.Globalization;
using System.Text;

namespace Strongthium.MusicId.MusicBrainz;

/// <summary>
/// The keys a text search compares: titles, albums and artists as a person would match them, so that "The Beatles"
/// finds "Beatles", "Beyoncé" finds "Beyonce", and "Song (Remastered 2011)" finds "Song".
/// <list type="bullet">
/// <item><see cref="Normalize"/>: case folded, accents removed, punctuation made spaces, "&amp;" read as "and", the
/// word "the" dropped, spaces collapsed;</item>
/// <item><see cref="Base"/>: the same, without what's in brackets and without a " - " suffix, which is where
/// "(Live)", "[Remastered]" and "- Radio Edit" go.</item>
/// </list>
/// The index is keyed by hashes of base keys; a search then scores candidates on the whole keys.
/// </summary>
public static class TextKey
{
    /// <summary>The key of a text: lower case, no accents, letters and digits only, words split by single spaces,
    /// without "the". Text that has no letters or digits keys on what it has, so "!!!" is still findable.</summary>
    public static string Normalize(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var decomposed = text.Normalize(NormalizationForm.FormKD);
        var key = new StringBuilder(decomposed.Length);
        var word = new StringBuilder();
        void EndWord()
        {
            if (word.Length == 0) return;
            if (!word.Equals("the".AsSpan()))
            {
                if (key.Length > 0) key.Append(' ');
                key.Append(word);
            }
            word.Clear();
        }
        foreach (var c in decomposed)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark) continue;
            if (char.IsLetterOrDigit(c)) word.Append(char.ToLowerInvariant(c));
            else
            {
                EndWord();
                if (c == '&')
                {
                    word.Append("and");
                    EndWord();
                }
            }
        }
        EndWord();
        if (key.Length == 0)
        {
            // Only punctuation (or only "the"): the text itself, lower case and trimmed, is all there is to go by.
            return string.Join(' ', text.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }
        return key.ToString();
    }

    /// <summary>The key without what's in brackets, or after " - ": the part a title is found by. When that leaves
    /// nothing, the whole key.</summary>
    public static string Base(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var kept = new StringBuilder(text.Length);
        var depth = 0;
        foreach (var c in text)
        {
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}') depth = Math.Max(0, depth - 1);
            else if (depth == 0) kept.Append(c);
        }
        var plain = kept.ToString();
        foreach (var dash in (string[])[" - ", " – ", " — "])
        {
            var at = plain.IndexOf(dash, StringComparison.Ordinal);
            if (at > 0) plain = plain[..at];
        }
        var key = Normalize(plain);
        return key.Length > 0 ? key : Normalize(text);
    }

    private static readonly string[] Separators = [" feat ", " ft ", " featuring ", " and ", " with ", " vs ", " x ", " presents "];

    /// <summary>The artist keys a query's artist is tried as: all of it, and its first name when it names more than one
    /// ("Ada Band feat. Bea Singer" is also tried as "ada band").</summary>
    public static IReadOnlyList<string> ArtistKeys(string artist)
    {
        var key = Normalize(artist);
        if (key.Length == 0) return [];
        var keys = new List<string> { key };
        var padded = " " + key + " ";
        var first = padded.Length;
        foreach (var separator in Separators)
        {
            var at = padded.IndexOf(separator, 1, StringComparison.Ordinal);
            if (at > 0 && at < first) first = at;
        }
        // A comma or slash also separates names: "Ada Band, Bea Singer" and "Ada Band / Bea Singer".
        foreach (var mark in (char[])[',', '/', ';'])
        {
            var at = artist.IndexOf(mark);
            if (at > 0)
            {
                var head = Normalize(artist[..at]);
                if (head.Length > 0 && head.Length < key.Length && !keys.Contains(head)) keys.Add(head);
            }
        }
        if (first < padded.Length)
        {
            var head = padded[1..first].Trim();
            if (head.Length > 0 && !keys.Contains(head)) keys.Add(head);
        }
        return keys;
    }

    /// <summary>A 64-bit hash of a key (FNV-1a over its UTF-16 code units), the same on every machine and run.</summary>
    public static ulong Hash(string key)
    {
        var hash = 14695981039346656037UL;
        foreach (var c in key)
        {
            hash = (hash ^ (byte)c) * 1099511628211UL;
            hash = (hash ^ (byte)(c >> 8)) * 1099511628211UL;
        }
        return Mix(hash);
    }

    /// <summary>The hash of two keys together, such as a title and an artist.</summary>
    public static ulong Hash(ulong first, ulong second) => Mix(first ^ Mix(second + 0x9E3779B97F4A7C15UL));

    // A finalizer that spreads every input bit over the output (from SplitMix64), so the top bits sort evenly.
    private static ulong Mix(ulong x)
    {
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
        return x ^ (x >> 31);
    }

    /// <summary>How alike two keys are, from 0 to 1: 1 less the edits between them over the longer one's length.</summary>
    public static float Similarity(string a, string b)
    {
        if (a == b) return 1;
        if (a.Length == 0 || b.Length == 0) return 0;
        // Long texts are compared on their first 200 characters: enough to tell them apart, and the cost stays small.
        var x = a.AsSpan(0, Math.Min(a.Length, 200));
        var y = b.AsSpan(0, Math.Min(b.Length, 200));
        Span<int> row = stackalloc int[y.Length + 1];
        for (var j = 0; j <= y.Length; j++) row[j] = j;
        for (var i = 1; i <= x.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= y.Length; j++)
            {
                var above = row[j];
                row[j] = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), diagonal + (x[i - 1] == y[j - 1] ? 0 : 1));
                diagonal = above;
            }
        }
        return 1f - (float)row[y.Length] / Math.Max(x.Length, y.Length);
    }
}
