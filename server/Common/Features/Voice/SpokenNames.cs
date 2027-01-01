using System.Text;

namespace VRCX.Common.Features.Voice;

/// <summary>The rows a spoken name fits, and how: "name" (the whole name), "part" or "similar". Null when none do.</summary>
public sealed record SpokenMatch<T>(IReadOnlyList<T> Rows, string? MatchedOn);

/// <summary>
/// Finds what a name heard by speech recognition means. It has no spelling to go by, so case,
/// accents, spacing, punctuation and the styled letters people put in VRChat names do not count,
/// and a name that is only alike is taken when nothing fits better.
/// </summary>
public static class SpokenNames
{
    /// <summary>How alike a misheard name must be, from 0 to 1.</summary>
    private const double Alike = 0.75;
    private const int ShortestPart = 3;
    /// <summary>Longer than any name; keeps the comparison bounded whatever a caller sends.</summary>
    private const int Longest = 128;

    public static SpokenMatch<T> Find<T>(string said, IReadOnlyList<T> rows, Func<T, string?> name, bool spokenFriend = false)
    {
        var heard = Normalize(said);
        if (heard.Length == 0) return new SpokenMatch<T>([], null);
        var named = rows.Select(r => (Row: r, Name: Normalize(name(r)))).Where(r => r.Name.Length > 0).ToList();

        var whole = named.Where(r => r.Name == heard).Select(r => r.Row).ToList();
        if (whole.Count > 0) return new SpokenMatch<T>(whole, "name");

        if (heard.Length >= ShortestPart)
        {
            // A numeric discriminator is often left out when saying a display name aloud.
            if (char.IsLetter(heard[^1]))
            {
                var numbered = named.Where(r => r.Name.StartsWith(heard, StringComparison.Ordinal)
                    && r.Name.Skip(heard.Length).All(char.IsDigit)).Select(r => r.Row).ToList();
                if (numbered.Count > 0) return new SpokenMatch<T>(numbered, "part");
            }
            if (spokenFriend && char.IsLetter(heard[^1]) && SoundKey(heard) is { } key)
            {
                var alike = named.Where(r => SoundKey(r.Name) == key).Select(r => r.Row).ToList();
                if (alike.Count > 0) return new SpokenMatch<T>(alike, "similar");
            }
            var part = named.Where(r => r.Name.Contains(heard, StringComparison.Ordinal)).Select(r => r.Row).ToList();
            if (part.Count > 0) return new SpokenMatch<T>(part, "part");
        }

        var scored = named.Select(r => (r.Row, Score: Similarity(heard, r.Name))).Where(r => r.Score >= Alike).ToList();
        if (scored.Count == 0) return new SpokenMatch<T>([], null);
        var best = scored.Max(r => r.Score);
        return new SpokenMatch<T>(scored.Where(r => r.Score == best).Select(r => r.Row).ToList(), "similar");
    }

    // Short handles often lose a silent e or acquire a different spelling of a hard k.
    // Preserve the vowel and every other consonant so unrelated short names stay distinct.
    private static string? SoundKey(string value)
    {
        var stem = value.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
        if (stem.Length < ShortestPart || !stem.All(char.IsAsciiLetterLower) || char.IsDigit(value[0])) return null;
        var key = stem.Replace("ck", "k", StringComparison.Ordinal).Replace("ph", "f", StringComparison.Ordinal);
        if (key.EndsWith("ke", StringComparison.Ordinal)) key = key[..^1];
        if (key.EndsWith('c') || key.EndsWith('q')) key = key[..^1] + 'k';
        return key;
    }

    /// <summary>The letters and digits of a name, in lower case, without accents and in plain letters.</summary>
    public static string Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var letters = new StringBuilder(name.Length);
        foreach (var rune in name.EnumerateRunes())
        {
            var plain = Rune.ToLowerInvariant(Plain(rune));
            // A combining accent is neither a letter nor a digit, so it goes with the punctuation.
            if (!Rune.IsLetterOrDigit(plain)) continue;
            var accented = plain.IsBmp ? Accented.IndexOf((char)plain.Value, StringComparison.Ordinal) : -1;
            letters.Append(accented >= 0 ? Unaccented[accented].ToString() : plain.ToString());
        }
        return letters.Length <= Longest ? letters.ToString() : letters.ToString(0, Longest);
    }

    // string.Normalize does this for every script, but not under InvariantGlobalization, which the
    // server is built with. These are the Latin letters names use, each over its plain one.
    private const string Accented = "àáâãäåāăąçćĉċčďđèéêëēĕėęěĝğġģĥħìíîïĩīĭįıĵķĺļľŀłñńņňòóôõöøōŏőŕŗřśŝşšţťŧùúûüũūŭůűųŵýÿŷźżž";
    private const string Unaccented = "aaaaaaaaacccccddeeeeeeeeegggghhiiiiiiiiijklllllnnnnooooooooorrrsssstttuuuuuuuuuuwyyyzzz";

    /// <summary>The plain letter or digit behind a styled one: the mathematical alphabets and the full-width forms.</summary>
    private static Rune Plain(Rune rune) => rune.Value switch
    {
        // Thirteen styles of A to Z and a to z, one after the other, then five of 0 to 9.
        >= 0x1D400 and <= 0x1D6A3 and var c when (c - 0x1D400) % 52 is var at => new Rune(at < 26 ? 'A' + at : 'a' + at - 26),
        >= 0x1D7CE and <= 0x1D7FF and var c => new Rune('0' + (c - 0x1D7CE) % 10),
        >= 0xFF01 and <= 0xFF5E and var c => new Rune(c - 0xFEE0),
        _ => rune,
    };

    /// <summary>1 for the same text, 0 for nothing in common: the edits between them against the longer one's length.</summary>
    private static double Similarity(string a, string b)
    {
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        var current = new int[b.Length + 1];
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
                current[j] = Math.Min(Math.Min(current[j - 1], previous[j]) + 1, previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (previous, current) = (current, previous);
        }
        return 1 - (double)previous[b.Length] / Math.Max(a.Length, b.Length);
    }
}
