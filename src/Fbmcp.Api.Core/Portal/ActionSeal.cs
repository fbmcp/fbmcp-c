// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Fbmcp.Api.Core.Json;
using Fbmcp.Api.Data;

namespace Fbmcp.Api.Core.Portal;

public sealed class ActivityOptions
{
    public const string Section = "Activity";

    /// <summary>Seals the record of what users changed. The database does not have it.</summary>
    public string SealKey { get; set; } = "";

    public bool IsValid => SealKey.Length >= 32;
}

/// <summary>
/// The seal of one entry holds the seal of the entry before, so an entry that is changed, taken out or put in between shows.
/// Who did it, and the details, are in the seal as salted fingerprints only: when a person leaves, their name goes out of the
/// entry together with the salt. The seal still fits, and nobody can find out the name by trying.
/// </summary>
internal sealed class ActionSeal(ActivityOptions options)
{
    private readonly byte[] _key = Encoding.UTF8.GetBytes(options.SealKey);

    /// <param name="action">With its text as the database gives it back.</param>
    /// <param name="previous">The seal of the entry before.</param>
    public void Put(PortalAction action, string previous)
    {
        action.Previous = previous;
        action.WhoSalt = NewSalt();
        action.WhoHash = Who(action);
        action.DataSalt = NewSalt();
        action.DataHash = Details(action);
        action.Seal = Of(action);
    }

    /// <summary>Null when the entry is as it was written, or what is wrong.</summary>
    public string? Problem(PortalAction action)
    {
        if (action.Seal is null || !Same(action.Seal, Of(action)))
        {
            return "its seal does not fit";
        }
        if (action.WhoSalt is null ? action.UserId != "deleted" : Who(action) != action.WhoHash)
        {
            return "somebody else stands in it";
        }
        // The name of someone who left is taken out of the boards that were shared with them, and out of nothing else.
        if (action.DataSalt is null ? action.Action != "dashboard.shared" : Details(action) != action.DataHash)
        {
            return "its details were changed";
        }
        return null;
    }

    /// <summary>Says that the entries up to this one were deleted because they were old.</summary>
    public string Deleted(long through) => Mac(string.Create(CultureInfo.InvariantCulture, $"deleted\n{through}"));

    private string Of(PortalAction a) => Mac(string.Join('\n', "entry", a.Previous,
        a.Seq?.ToString(CultureInfo.InvariantCulture), (a.Time.UtcTicks / TimeSpan.TicksPerMicrosecond).ToString(CultureInfo.InvariantCulture),
        a.Action, a.TargetType, CanonicalJson.Sha256Hex(a.TargetId), a.WhoHash, a.DataHash));

    private static string Who(PortalAction a) => CanonicalJson.Sha256Hex($"{a.WhoSalt}\n{a.UserId}\n{a.UserName}");

    private static string Details(PortalAction a) => CanonicalJson.Sha256Hex($"{a.DataSalt}\n{a.Data}");

    private string Mac(string text) => Convert.ToHexStringLower(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(text)));

    public static bool Same(string? a, string b) => a is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static string NewSalt() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
}
