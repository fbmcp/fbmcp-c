// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Api.Core.Homes;

/// <summary>A listing with the days it was first and last online.</summary>
internal sealed record HomeAdvert(long Number, string Source, DateOnly First, DateOnly Last);

/// <summary>What is known about two listings. <see cref="Rule"/>: the matching has called them the same, now or before.</summary>
internal sealed record HomeLink(long A, long B, bool Rule, double Bits, string? Answer);

/// <summary>
/// Puts listings of one home together (docs/features/homes.md). A home's number is the smallest number of its listings,
/// so the same links always give the same homes and taking a link away gives the old ones back.
/// </summary>
internal static class HomeGroups
{
    public const string Same = "same", Different = "different", Unsure = "unsure";

    /// <summary>
    /// The home of every listing in a link, and the links that could not be followed. A person's answers come first, then
    /// the matching's links, the surest first. Two homes become one only when no answer keeps any of their listings
    /// apart, no agency has two of them online at the same time, and, for a link of the matching, every listing
    /// of one was at least possible with every listing of the other. One link that breaks a rule is refused, not the home.
    /// </summary>
    public static (Dictionary<long, long> Homes, List<(long A, long B)> Refused) Of(IReadOnlyDictionary<long, HomeAdvert> adverts, IEnumerable<HomeLink> links)
    {
        Dictionary<(long, long), HomeLink> known = links.ToDictionary(l => Key(l.A, l.B));
        var members = adverts.Keys.ToDictionary(n => n, n => new List<long> { n });
        var refused = new List<(long, long)>();
        IEnumerable<HomeLink> order = known.Values.Where(l => l.Answer == Same).OrderBy(l => l.A).ThenBy(l => l.B)
            .Concat(known.Values.Where(l => l.Rule && l.Answer is null).OrderByDescending(l => l.Bits).ThenBy(l => l.A).ThenBy(l => l.B));
        foreach (HomeLink link in order)
        {
            if (!members.TryGetValue(link.A, out List<long>? a) || !members.TryGetValue(link.B, out List<long>? b) || ReferenceEquals(a, b)) continue;
            bool byPerson = link.Answer == Same;
            if (a.Exists(x => b.Exists(y => !Fits(x, y, byPerson))))
            {
                refused.Add((link.A, link.B));
                continue;
            }
            a.AddRange(b);
            foreach (long n in b) members[n] = a;
        }
        return (members.ToDictionary(m => m.Key, m => m.Value.Min()), refused);

        bool Fits(long x, long y, bool byPerson)
        {
            HomeLink? pair = known.GetValueOrDefault(Key(x, y));
            if (pair?.Answer == Same) return true;
            if (pair?.Answer == Different) return false;
            HomeAdvert p = adverts[x], q = adverts[y];
            if (p.Source == q.Source && p.First <= q.Last && q.First <= p.Last) return false;
            return byPerson || (pair is not null && pair.Answer is null);
        }
    }

    private static (long, long) Key(long a, long b) => a < b ? (a, b) : (b, a);
}
