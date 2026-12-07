// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Api.Core.Runtime;

/// <summary>
/// Per-request capability gate linking license enforcement middleware to core execution services.
/// </summary>
internal sealed class ExecutionContextGate
{
    private readonly Dictionary<string, LicenseProof> _proofs = new(StringComparer.Ordinal);

    public void Stamp(LicenseProof proof)
    {
        if (!RuntimeSeal.VerifyProof(proof, proof.Product))
        {
            throw new InvalidOperationException("Execution proof verification failed.");
        }
        _proofs[proof.Product] = proof;
    }

    public uint RequireExecutionTag(string product)
    {
        if (!RuntimeSeal.VerifySelf())
        {
            throw new InvalidOperationException("Runtime integrity check failed.");
        }
        if (!_proofs.TryGetValue(product, out LicenseProof proof) || !RuntimeSeal.VerifyProof(proof, product))
        {
            throw new InvalidOperationException($"Execution integrity check failed for '{product}'.");
        }
        return proof.ExecutionTag;
    }
}
