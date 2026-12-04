// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Fbmcp.Api.Core.Licensing;

namespace Fbmcp.Api.Tests;

/// <summary>fbmcp-l's golden vectors (tests/TestData/licenses) give the same state here as in every other module.</summary>
public class LicenseVerifierTests
{
    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (string product in LicenseProducts.All)
        {
            using JsonDocument doc = Load(product);
            foreach (JsonElement c in doc.RootElement.GetProperty("cases").EnumerateArray())
            {
                data.Add(product, c.GetProperty("name").GetString()!);
            }
        }
        return data;
    }

    private static JsonDocument Load(string product) =>
        JsonDocument.Parse(File.ReadAllText(TestData.Path($"licenses/{product}.vectors.json")));

    /// <summary>The test key that signs <paramref name="product"/>'s vectors, read from the vectors file. Never in the product.</summary>
    private static Dictionary<string, byte[]> TestKeys(string product)
    {
        using JsonDocument doc = Load(product);
        return new(StringComparer.Ordinal)
        {
            [doc.RootElement.GetProperty("testKid").GetString()!] = Convert.FromHexString(doc.RootElement.GetProperty("testPublicKeyHex").GetString()!),
        };
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Golden_vectors_give_the_expected_state(string product, string name)
    {
        using JsonDocument doc = Load(product);
        JsonElement root = doc.RootElement;
        JsonElement c = root.GetProperty("cases").EnumerateArray().Single(x => x.GetProperty("name").GetString() == name);
        var revoked = root.GetProperty("revokedJtis").EnumerateArray().Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal);

        LicenseVerificationResult r = LicenseVerifier.Verify(
            c.GetProperty("token").GetString(),
            product,
            c.TryGetProperty("currentMajorOverride", out JsonElement major) ? major.GetInt32() : root.GetProperty("currentMajor").GetInt32(),
            TestKeys(product),
            c.TryGetProperty("nowUnixOverride", out JsonElement now) ? now.GetInt64() : root.GetProperty("nowUnix").GetInt64(),
            root.GetProperty("buildEpochUnix").GetInt64(),
            revoked);

        Assert.Equal(c.GetProperty("expectedState").GetString(), r.State.ToString());
        Assert.Equal(r.State is LicenseState.Valid or LicenseState.ExpiringSoon or LicenseState.GracePeriod, r.IsUsable);
    }

    [Theory]
    [InlineData("fbmcp-c")]
    [InlineData("daph")]
    public void The_server_trusts_only_real_keys(string product)
    {
        using JsonDocument doc = Load(product);
        IReadOnlyDictionary<string, byte[]> keys = LicenseKeys.Production.For(product);
        Assert.NotEmpty(keys);
        Assert.DoesNotContain(doc.RootElement.GetProperty("testKid").GetString()!, keys.Keys);
        string testHex = doc.RootElement.GetProperty("testPublicKeyHex").GetString()!;
        Assert.DoesNotContain(testHex, keys.Values.Select(Convert.ToHexStringLower));
    }

    [Fact]
    public void A_test_signed_license_is_an_unknown_key_for_the_server()
    {
        using JsonDocument doc = Load("fbmcp-c");
        string token = doc.RootElement.GetProperty("cases").EnumerateArray()
            .Single(x => x.GetProperty("name").GetString() == "valid_perpetual").GetProperty("token").GetString()!;
        long now = doc.RootElement.GetProperty("nowUnix").GetInt64();

        Assert.Equal(LicenseState.UnknownKey, LicenseVerifier.Verify(token, "fbmcp-c", 0, LicenseKeys.Production.For("fbmcp-c"), now).State);
    }

    [Fact]
    public void A_clock_more_than_a_day_behind_the_high_water_mark_is_clock_skew()
    {
        using JsonDocument doc = Load("fbmcp-c");
        string token = doc.RootElement.GetProperty("cases").EnumerateArray()
            .Single(x => x.GetProperty("name").GetString() == "valid_perpetual").GetProperty("token").GetString()!;
        long now = doc.RootElement.GetProperty("nowUnix").GetInt64();
        Dictionary<string, byte[]> keys = TestKeys("fbmcp-c");

        Assert.Equal(LicenseState.Valid, LicenseVerifier.Verify(token, "fbmcp-c", 0, keys, now, highWaterUnix: now + 3600).State);
        Assert.Equal(LicenseState.ClockSkew, LicenseVerifier.Verify(token, "fbmcp-c", 0, keys, now, highWaterUnix: now + (2 * 86_400)).State);
    }
}
