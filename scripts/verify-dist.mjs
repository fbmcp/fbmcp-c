// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

import assert from 'node:assert/strict';
import { createHash, createPublicKey, verify } from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { loadIntegritySigningKey } from './harden.mjs';

const SPKI_ED25519_PREFIX = Buffer.from('302a300506032b6570032100', 'hex');

function isExcludedRelPath(relPosix) {
  if (relPosix === 'integrity.json') return true;
  if (relPosix.startsWith('appsettings') && relPosix.endsWith('.json')) return true;
  if (relPosix === 'licenses' || relPosix.startsWith('licenses/')) return true;
  if (relPosix === 'fbmcp-w' || relPosix.startsWith('fbmcp-w/')) return true;
  return false;
}

function walkFiles(dir, baseDir = dir) {
  const out = [];
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      out.push(...walkFiles(full, baseDir));
    } else if (entry.isFile()) {
      const relPosix = path.relative(baseDir, full).split(path.sep).join('/');
      out.push({ full, relPosix });
    }
  }
  return out;
}

function extractKeysFromFile(filePath) {
  const src = fs.readFileSync(filePath, 'utf8');
  const keys = [];
  const re = /Convert\.FromHexString\("([0-9a-fA-F]{64})"\)/g;
  let m;
  while ((m = re.exec(src)) !== null) {
    keys.push(m[1].toLowerCase());
  }
  return keys;
}

function verifyEnvelope(envelope, pubKeyHex) {
  assert.equal(envelope.v, 1);
  assert.ok(typeof envelope.payload === 'string' && envelope.payload.length > 0);
  assert.ok(typeof envelope.sig === 'string' && envelope.sig.length > 0);
  const spki = Buffer.concat([SPKI_ED25519_PREFIX, Buffer.from(pubKeyHex, 'hex')]);
  const pubKey = createPublicKey({ key: spki, format: 'der', type: 'spki' });
  const ok = verify(
    null,
    Buffer.from(`FBMINT1.${envelope.payload}`, 'utf8'),
    pubKey,
    Buffer.from(envelope.sig, 'base64url'),
  );
  assert.ok(ok, 'integrity.json Ed25519 signature verification failed');
}

function verifyDir(rootDir, dir, pubKeyHex, checkBinaryLiterals = true) {
  assert.ok(fs.existsSync(dir), `Missing publish directory: ${dir}`);

  const all = walkFiles(dir);
  const pdbs = all.filter((f) => f.relPosix.endsWith('.pdb'));
  assert.equal(
    pdbs.length,
    0,
    `Found unstripped PDB files: ${pdbs.map((p) => p.relPosix).join(', ')}`,
  );

  if (checkBinaryLiterals) {
    const forbiddenKeys = [
      ...extractKeysFromFile(
        path.join(rootDir, 'src/Fbmcp.Api.Core/Licensing/PubKeys.Generated.cs'),
      ),
      ...extractKeysFromFile(path.join(rootDir, 'src/Fbmcp.Api.Core/Licensing/DaphPubKeys.cs')),
    ];
    const forbidden = [...forbiddenKeys, 'Ed25519 signature verification failed'];

    for (const dllName of ['Fbmcp.Api.Core.dll', 'Fbmcp.Api.dll']) {
      const buf = fs.readFileSync(path.join(dir, dllName));
      for (const lit of forbidden) {
        assert.equal(
          buf.indexOf(Buffer.from(lit, 'utf8')),
          -1,
          `Plaintext UTF-8 '${lit}' found in ${dllName}`,
        );
        assert.equal(
          buf.indexOf(Buffer.from(lit, 'utf16le')),
          -1,
          `Plaintext UTF-16LE '${lit}' found in ${dllName}`,
        );
      }
    }
  }

  const envelope = JSON.parse(fs.readFileSync(path.join(dir, 'integrity.json'), 'utf8'));
  verifyEnvelope(envelope, pubKeyHex);

  const manifest = JSON.parse(Buffer.from(envelope.payload, 'base64url').toString('utf8'));
  assert.equal(manifest.v, 1);
  assert.equal(manifest.component, 'fbmcp-c');
  assert.ok(manifest.buildEpochUnix > 0);
  assert.equal(
    Object.keys(manifest.ilHashes ?? {}).length,
    5,
    'Expected 5 critical method IL hashes',
  );

  const onDisk = all.filter((f) => !isExcludedRelPath(f.relPosix));
  assert.equal(Object.keys(manifest.files).length, onDisk.length, 'Manifest file count mismatch');
  for (const { full, relPosix } of onDisk) {
    const entry = manifest.files[relPosix];
    assert.ok(entry, `Missing from manifest: ${relPosix}`);
    const buf = fs.readFileSync(full);
    assert.equal(buf.byteLength, entry.size, `Size mismatch for ${relPosix}`);
    assert.equal(
      createHash('sha512').update(buf).digest('hex'),
      entry.sha512,
      `SHA-512 mismatch for ${relPosix}`,
    );
  }
}

const rootDir = path.resolve(path.dirname(new URL(import.meta.url).pathname), '..');
const publishDir = path.resolve(process.argv[2] || '');
if (!process.argv[2]) {
  console.error('Usage: node scripts/verify-dist.mjs <publishDir>');
  process.exit(1);
}

const signing = loadIntegritySigningKey(rootDir);
verifyDir(rootDir, publishDir, signing.publicKeyHex, true);

const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'fbmcpc-verify-'));
try {
  fs.cpSync(publishDir, tmp, { recursive: true });
  const coreDll = path.join(tmp, 'Fbmcp.Api.Core.dll');
  const bytes = fs.readFileSync(coreDll);
  bytes[bytes.length - 1] ^= 0x01;
  fs.writeFileSync(coreDll, bytes);
  assert.throws(() => verifyDir(rootDir, tmp, signing.publicKeyHex, false), /mismatch/i);

  fs.copyFileSync(path.join(publishDir, 'Fbmcp.Api.Core.dll'), coreDll);
  const intPath = path.join(tmp, 'integrity.json');
  const env = JSON.parse(fs.readFileSync(intPath, 'utf8'));
  const sig = Buffer.from(env.sig, 'base64url');
  sig[0] ^= 0x01;
  env.sig = sig.toString('base64url');
  fs.writeFileSync(intPath, JSON.stringify(env));
  assert.throws(() => verifyDir(rootDir, tmp, signing.publicKeyHex, false), /signature/i);
} finally {
  fs.rmSync(tmp, { recursive: true, force: true });
}

console.log(
  `Verified fbmcp-c publish (${publishDir}): PDB-free, string/key-hardened, signed manifest & IL hashes OK.`,
);
