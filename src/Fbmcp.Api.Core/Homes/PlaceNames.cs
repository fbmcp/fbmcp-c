// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;

namespace Fbmcp.Api.Core.Homes;

/// <summary>
/// One form for all the ways to write a place's name. Two names are the same place only when their forms are equal:
/// names that are merely alike (Ano Toumpa, Kato Toumpa) are not.
/// </summary>
internal static class PlaceNames
{
    public const string Greek = "greek", Arabic = "arabic";

    private static readonly Dictionary<char, string> Letters = new()
    {
        ['α'] = "a",
        ['β'] = "v",
        ['γ'] = "g",
        ['δ'] = "d",
        ['ε'] = "e",
        ['ζ'] = "z",
        ['η'] = "i",
        ['θ'] = "th",
        ['ι'] = "i",
        ['κ'] = "k",
        ['λ'] = "l",
        ['μ'] = "m",
        ['ν'] = "n",
        ['ξ'] = "x",
        ['ο'] = "o",
        ['π'] = "p",
        ['ρ'] = "r",
        ['σ'] = "s",
        ['ς'] = "s",
        ['τ'] = "t",
        ['υ'] = "y",
        ['φ'] = "f",
        ['χ'] = "ch",
        ['ψ'] = "ps",
        ['ω'] = "o",
    };

    /// <summary>The ways to write one Greek sound in Latin letters, in this order: Pagkrati and Pangrati, Peyki and Pefki, Evkarpia and Efkarpia.</summary>
    private static readonly (string From, string To)[] GreekSounds =
    [
        ("ch", "h"), ("kh", "h"), ("ph", "f"), ("gh", "g"), ("dh", "d"), ("ks", "x"), ("ck", "k"), ("c", "k"), ("w", "v"),
        ("ou", "u"), ("oy", "u"), ("ey", "ev"), ("eu", "ev"), ("ay", "av"), ("au", "av"), ("ef", "ev"), ("af", "av"),
        ("mp", "b"), ("mb", "b"), ("nt", "d"), ("nd", "d"), ("gk", "g"), ("ng", "g"), ("gg", "g"),
        ("ai", "e"), ("ae", "e"), ("ei", "i"), ("oi", "i"), ("yi", "i"), ("y", "i"),
    ];

    private static readonly (string From, string To)[] ArabicSounds = [("ee", "i"), ("oo", "u"), ("ou", "u"), ("ei", "ai")];

    private static readonly Dictionary<string, string> ArabicWords = new(StringComparer.Ordinal)
    {
        ["al"] = "",
        ["the"] = "",
        ["first"] = "1",
        ["second"] = "2",
        ["third"] = "3",
        ["fourth"] = "4",
        ["fifth"] = "5",
        ["sixth"] = "6",
        ["seventh"] = "7",
        ["eighth"] = "8",
        ["jabal"] = "jebel",
        ["nadd"] = "nad",
        ["centre"] = "center",
    };

    public static string Fold(string name, string? spelling)
    {
        var all = new StringBuilder();
        foreach (string word in Words(name))
        {
            string w = word;
            if (spelling == Greek) w = Sounds(w, GreekSounds);
            if (spelling == Arabic) w = Sounds(ArabicWords.GetValueOrDefault(w, w), ArabicSounds);
            foreach (char c in w)
            {
                if (spelling is null || all.Length == 0 || all[^1] != c || char.IsDigit(c)) all.Append(c);
            }
        }
        return all.ToString();
    }

    private static string Sounds(string word, (string From, string To)[] sounds)
    {
        foreach ((string from, string to) in sounds) word = word.Replace(from, to, StringComparison.Ordinal);
        return word;
    }

    /// <summary>The words in small Latin letters without accents and signs. A digit starts a word of its own.</summary>
    private static List<string> Words(string name)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        void End()
        {
            if (word.Length > 0) words.Add(word.ToString());
            word.Clear();
        }
        foreach (char raw in name.Normalize(NormalizationForm.FormD))
        {
            char c = char.ToLowerInvariant(raw);
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark || c is '\'' or '’' or '`') continue;
            if (!char.IsLetterOrDigit(c))
            {
                End();
                continue;
            }
            if (word.Length > 0 && char.IsDigit(word[^1]) != char.IsDigit(c)) End();
            word.Append(Letters.GetValueOrDefault(c, c.ToString()));
        }
        End();
        return words;
    }

    /// <summary>A Greek name in Latin letters, for a place whose map entry has no English name.</summary>
    public static string Latin(string name)
    {
        if (!name.Any(c => c is >= 'Ͱ' and <= 'Ͽ' or >= 'ἀ' and <= '῿')) return name.Trim();
        string[] words = [.. Words(name).Select(w =>
        {
            w = w.Replace("oy", "ou", StringComparison.Ordinal).Replace("gg", "ng", StringComparison.Ordinal);
            for (int i = 1; i < w.Length; i++)
            {
                // Elefsina, but Evosmos.
                if (w[i] == 'y' && w[i - 1] is ('a' or 'e')) w = w[..i] + (i + 1 == w.Length || "tkxpsfc".Contains(w[i + 1]) ? 'f' : 'v') + w[(i + 1)..];
            }
            return char.ToUpperInvariant(w[0]) + w[1..];
        })];
        return string.Join(' ', words);
    }
}
