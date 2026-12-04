<!-- Copyright (c) 2026 Ioannis Brant-Ioannidis -->
<!-- SPDX-License-Identifier: MIT -->

# License test data

- `fbmcp-c.vectors.json` and `daph.vectors.json`: copies of fbmcp-l's golden vectors
  (`fbmcp-l/<product>/vectors/vectors.json`), signed with fbmcp-l's test keys. No build trusts those keys:
  the verifier's unit tests read the test key from these files. Copy them again after `fbmcp-l gen-vectors`.
- `fbmcp-c.expired.lic` and `daph.expired.lic`: real licenses (customer "fbmcp CI expired") that expired on
  2026-01-31. Safe to commit, since no build accepts them.

The usable licenses come from `FBMCP_C_LICENSE` / `DAPH_LICENSE`, else `../fbmcp-l/<product>/issued/fbmcp-ci.lic`
(see `docs/features/licensing.md`).
