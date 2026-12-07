// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Security.Cryptography;
using Fbmcp.Api.Core.Licensing;
using Fbmcp.Api.Core.Runtime;

namespace Fbmcp.Api.Tests;

public class IntegrityTests
{
    [Fact]
    public void MaskedKeyVault_matches_generated_production_keys()
    {
        Assert.True(MaskedKeyVault.VerifyKeyCommitments());

        IReadOnlyDictionary<string, byte[]> cKeys = MaskedKeyVault.GetLicenseKeys(LicenseProducts.FbmcpC);
        Assert.Equal(ProductionLicensePublicKeys.Keys.Count, cKeys.Count);
        foreach ((string kid, byte[] expected) in ProductionLicensePublicKeys.Keys)
        {
            Assert.True(cKeys.TryGetValue(kid, out byte[]? actual));
            Assert.Equal(expected, actual);
        }

        IReadOnlyDictionary<string, byte[]> dKeys = MaskedKeyVault.GetLicenseKeys(LicenseProducts.Daph);
        Assert.Equal(DaphProductionLicensePublicKeys.Keys.Count, dKeys.Count);
        foreach ((string kid, byte[] expected) in DaphProductionLicensePublicKeys.Keys)
        {
            Assert.True(dKeys.TryGetValue(kid, out byte[]? actual));
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void RuntimeSeal_self_checks_pass_and_couple_proof_to_gate()
    {
        Assert.True(RuntimeSeal.VerifySelf());

        var gate = new ExecutionContextGate();
        Assert.Throws<InvalidOperationException>(() => gate.RequireExecutionTag(LicenseProducts.FbmcpC));

        var fakeProof = new LicenseProof(LicenseProducts.FbmcpC, "jti-fake", 123u, new byte[32]);
        Assert.False(RuntimeSeal.VerifyProof(fakeProof, LicenseProducts.FbmcpC));
        Assert.Throws<InvalidOperationException>(() => gate.Stamp(fakeProof));

        var valid = new ProductLicense(
            LicenseProducts.FbmcpC,
            new LicenseVerificationResult(LicenseState.Valid, true, new LicensePayload { Jti = "jti-ok" }, "ok"),
            LicenseSources.File,
            null);
        LicenseProof minted = RuntimeSeal.MintProof(valid);
        Assert.True(RuntimeSeal.VerifyProof(minted, LicenseProducts.FbmcpC));
        Assert.False(RuntimeSeal.VerifyProof(minted, LicenseProducts.Daph));

        gate.Stamp(minted);
        Assert.Equal(minted.ExecutionTag, gate.RequireExecutionTag(LicenseProducts.FbmcpC));
    }

    [Fact]
    public void RuntimeSeal_verifies_method_il_hashes()
    {
        MethodInfo verifyMethod = typeof(LicenseVerifier).GetMethod(
            nameof(LicenseVerifier.Verify),
            BindingFlags.Public | BindingFlags.Static)!;
        byte[] il = verifyMethod.GetMethodBody()!.GetILAsByteArray()!;
        string digest = Convert.ToHexStringLower(SHA512.HashData(il));

        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Fbmcp.Api.Core.Licensing.LicenseVerifier::Verify"] = digest,
        };
        Assert.True(RuntimeSeal.VerifyMethodIlHashes(expected, typeof(LicenseVerifier).Assembly));

        expected["Fbmcp.Api.Core.Licensing.LicenseVerifier::Verify"] = new string('0', 128);
        Assert.False(RuntimeSeal.VerifyMethodIlHashes(expected, typeof(LicenseVerifier).Assembly));
    }

    [Fact]
    public void EntitlementPolicy_evaluates_feature_flags()
    {
        var policy = new EntitlementPolicy(TimeProvider.System);
        Assert.Equal(EntitlementTier.Enterprise, policy.GetActiveTier());
        Assert.True(policy.EvaluateFeature("export.bulk"));
        policy.RequireEntitlement("export.bulk");
        policy.RequireTier(EntitlementTier.Standard);
        policy.ReloadPolicy(EntitlementTier.Community);
        Assert.False(policy.EvaluateFeature("export.bulk"));
        Assert.True(policy.EvaluateFeature("stream.sse"));
        Assert.Throws<EntitlementViolationException>(() => policy.RequireEntitlement("export.bulk"));
        Assert.Throws<EntitlementViolationException>(() => policy.RequireTier(EntitlementTier.Standard));
    }
}
