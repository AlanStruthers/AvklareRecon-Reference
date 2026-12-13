import { generateSeed, deriveKeypair, deriveAddress } from 'ripple-keypairs';

try {
  const seed = generateSeed({ algorithm: 'ed25519' });
  const address = deriveAddress(deriveKeypair(seed).publicKey);
  process.stdout.write(`${address}\n${seed}\n`);
} catch {
  process.exitCode = 1;
}
