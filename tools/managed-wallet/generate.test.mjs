import { strict as assert } from 'node:assert';
import { execFileSync, spawnSync } from 'node:child_process';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { deriveAddress, deriveKeypair } from 'ripple-keypairs';

test('the bounded helper generates fresh Ed25519 seeds and matching classic addresses offline', () => {
  const helper = fileURLToPath(new URL('./generate.mjs', import.meta.url));
  const verifier = fileURLToPath(new URL('./verify-address.mjs', import.meta.url));
  const addresses = new Set();
  for (let i = 0; i < 2; i++) {
    const output = execFileSync(process.execPath, [helper], {
      env: {},
      timeout: 8000,
      maxBuffer: 128,
      stdio: ['ignore', 'pipe', 'ignore'],
    });
    try {
      const [address, seed, end] = output.toString('ascii').split('\n');
      assert.ok(seed?.startsWith('sEd'), 'Ed25519 seed format is required');
      assert.ok(address === deriveAddress(deriveKeypair(seed).publicKey), 'generated address must match the key');
      const verified = spawnSync(process.execPath, [verifier], { input: seed, env: {}, timeout: 8000, maxBuffer: 128 });
      assert.ok(verified.status === 0 && verified.stdout.toString('ascii') === address && verified.stderr.length === 0,
        'verifier must emit only the derived public address');
      assert.ok(end === '', 'unexpected generator output');
      addresses.add(address);
    } finally {
      output.fill(0);
    }
  }
  assert.equal(addresses.size, 2);
});

test('verifier refuses malformed or oversized secrets without echoing input', () => {
  const verifier = fileURLToPath(new URL('./verify-address.mjs', import.meta.url));
  for (const input of ['not-a-seed', 'sEd' + 'x'.repeat(64)]) {
    const result = spawnSync(process.execPath, [verifier], { input, env: {}, timeout: 8000, maxBuffer: 128 });
    assert.ok(result.status === 1 && result.stdout.length === 0 && result.stderr.length === 0,
      'invalid verifier input must produce no output');
  }
});
