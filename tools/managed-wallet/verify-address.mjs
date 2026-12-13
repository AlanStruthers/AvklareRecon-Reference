import { decodeSeed, deriveAddress, deriveKeypair } from 'ripple-keypairs';

const input = Buffer.alloc(64);
try {
  let length = 0;
  for await (const chunk of process.stdin) {
    try {
      if (length + chunk.length > input.length) throw new Error();
      chunk.copy(input, length);
      length += chunk.length;
    } finally {
      chunk.fill(0);
    }
  }
  const seed = input.toString('latin1', 0, length);
  if (!/^sEd[1-9A-HJ-NP-Za-km-z]+$/.test(seed) || decodeSeed(seed).type !== 'ed25519') throw new Error();
  process.stdout.write(deriveAddress(deriveKeypair(seed).publicKey));
} catch {
  process.exitCode = 1;
} finally {
  input.fill(0);
}
