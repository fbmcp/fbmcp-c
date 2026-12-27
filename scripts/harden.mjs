// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

import { execFileSync } from 'node:child_process';
import { createHash, createPrivateKey, createPublicKey, sign } from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { pathToFileURL } from 'node:url';

const PKCS8_ED25519_PREFIX = Buffer.from('302e020100300506032b657004220420', 'hex');

function parsePrivateKey(raw) {
  const trimmed = raw.trim();
  if (trimmed.includes('BEGIN PRIVATE KEY')) {
    return createPrivateKey({ key: trimmed, format: 'pem', type: 'pkcs8' });
  }
  if (/^[0-9a-fA-F]{64}$/.test(trimmed)) {
    const der = Buffer.concat([PKCS8_ED25519_PREFIX, Buffer.from(trimmed, 'hex')]);
    return createPrivateKey({ key: der, format: 'der', type: 'pkcs8' });
  }
  const buf = Buffer.from(trimmed, 'base64');
  if (buf.length === 32) {
    const der = Buffer.concat([PKCS8_ED25519_PREFIX, buf]);
    return createPrivateKey({ key: der, format: 'der', type: 'pkcs8' });
  }
  return createPrivateKey({ key: buf, format: 'der', type: 'pkcs8' });
}

function derivePublicKeyHex(privateKey) {
  return createPublicKey(privateKey)
    .export({ type: 'spki', format: 'der' })
    .subarray(-32)
    .toString('hex');
}

export function loadIntegritySigningKey(_rootDir) {
  const envKey = process.env.INTEGRITY_SIGNING_KEY?.trim();
  const envKid = process.env.INTEGRITY_KEY_ID?.trim() || 'int-2026-01';
  if (!envKey) {
    throw new Error('INTEGRITY_SIGNING_KEY environment variable is required.');
  }
  const privateKey = parsePrivateKey(envKey);
  return {
    kid: envKid,
    privateKey,
    publicKeyHex: derivePublicKeyHex(privateKey),
  };
}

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

function readProjectVersion(rootDir) {
  const props = fs.readFileSync(path.join(rootDir, 'Directory.Build.props'), 'utf8');
  const m = /<Version>([^<]+)<\/Version>/.exec(props);
  return m ? m[1].trim() : '3.0.0';
}

function runIlHardenTool(rootDir, args) {
  const toolProj = path.join(rootDir, 'tools/IlHardenTool/IlHardenTool.csproj');
  const toolDll = path.join(rootDir, 'tools/IlHardenTool/bin/Release/net10.0/IlHardenTool.dll');
  if (!fs.existsSync(toolDll)) {
    execFileSync(
      'dotnet',
      ['build', toolProj, '-c', 'Release', '--no-restore', '--disable-build-servers', '-m:1'],
      { cwd: rootDir, stdio: 'inherit' },
    );
  }
  return execFileSync('dotnet', [toolDll, ...args], { cwd: rootDir, encoding: 'utf8' });
}

export function hardenPublishDir({ rootDir, publishDir, buildEpoch }) {
  const dir = path.resolve(publishDir);
  if (!fs.existsSync(dir)) {
    throw new Error(`Publish directory not found: ${dir}`);
  }
  const epoch =
    Number.isSafeInteger(buildEpoch) && buildEpoch > 0 ? buildEpoch : Math.floor(Date.now() / 1000);

  // Strip debug symbols from publish output.
  let removedPdbs = 0;
  for (const { full, relPosix } of walkFiles(dir)) {
    if (relPosix.endsWith('.pdb')) {
      fs.unlinkSync(full);
      removedPdbs++;
    }
  }

  if (process.env.SKIP_OBFUSCATION !== '1') {
    const seed = (epoch % 2147483646) + 1;
    runIlHardenTool(rootDir, ['--obfuscate', dir, '--seed', String(seed)]);
  }

  const ilHashesJson = runIlHardenTool(rootDir, ['--il-hashes', dir]);
  const ilHashes = JSON.parse(ilHashesJson);

  const files = {};
  const all = walkFiles(dir).sort((a, b) => a.relPosix.localeCompare(b.relPosix));
  for (const { full, relPosix } of all) {
    if (isExcludedRelPath(relPosix)) continue;
    const buf = fs.readFileSync(full);
    files[relPosix] = {
      sha512: createHash('sha512').update(buf).digest('hex'),
      size: buf.byteLength,
    };
  }

  const signing = loadIntegritySigningKey(rootDir);
  const manifestPayload = {
    v: 1,
    component: 'fbmcp-c',
    version: process.env.VERSION?.trim() || readProjectVersion(rootDir),
    buildEpochUnix: epoch,
    files,
    ilHashes,
  };
  const payload = Buffer.from(JSON.stringify(manifestPayload), 'utf8').toString('base64url');
  const sig = sign(null, Buffer.from(`FBMINT1.${payload}`, 'utf8'), signing.privateKey).toString(
    'base64url',
  );
  const envelope = { v: 1, kid: signing.kid, payload, sig };

  fs.writeFileSync(
    path.join(dir, 'integrity.json'),
    JSON.stringify(envelope, null, 2) + '\n',
    'utf8',
  );
  console.log(
    `Hardened fbmcp-c (${dir}): removedPdbs=${removedPdbs}; ilHashes=${Object.keys(ilHashes).length}; manifest entries=${Object.keys(files).length} (kid=${signing.kid})`,
  );
}

if (process.argv[1] && import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href) {
  const rootDir = path.resolve(path.dirname(new URL(import.meta.url).pathname), '..');
  if (process.argv.includes('--print-pubkey')) {
    const signing = loadIntegritySigningKey(rootDir);
    console.log(JSON.stringify({ kid: signing.kid, publicKeyHex: signing.publicKeyHex }));
    process.exit(0);
  }
  const publishDir = process.argv[2];
  if (!publishDir) {
    console.error('Usage: node scripts/harden.mjs <publishDir> [buildEpoch] | --print-pubkey');
    process.exit(1);
  }
  const buildEpoch = Number(process.argv[3] || process.env.FbmcpBuildEpoch) || undefined;
  hardenPublishDir({ rootDir, publishDir, buildEpoch });
}
