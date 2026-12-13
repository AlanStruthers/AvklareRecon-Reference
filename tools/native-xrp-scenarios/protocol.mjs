import { createHash } from 'node:crypto';
import { createRequire } from 'node:module';
import { drops, plan } from './plan.mjs';

const managedRequire = createRequire(new URL('../managed-wallet/package.json', import.meta.url));
const codecRequire = createRequire(new URL('../xrpl-codec/package.json', import.meta.url));
if (managedRequire('./node_modules/ripple-keypairs/package.json').version !== '3.1.0' ||
    managedRequire('./node_modules/ripple-address-codec/package.json').version !== '5.0.1' ||
    codecRequire('./node_modules/ripple-binary-codec/package.json').version !== '2.11.0')
  throw new Error('PinnedDependenciesRequired');
const keypairs = managedRequire('./node_modules/ripple-keypairs');
const { isValidClassicAddress } = managedRequire('./node_modules/ripple-address-codec');
const codec = codecRequire('./node_modules/ripple-binary-codec');
export const checkAddress = (value) => typeof value === 'string' && value.length <= 35 && isValidClassicAddress(value);
const hash = (value) => typeof value === 'string' && /^[0-9A-F]{64}$/.test(value);
const uint32 = (value) => Number.isInteger(value) && value >= 0 && value <= 0xFFFFFFFF;
const sha512Half = (prefix, data) => createHash('sha512').update(prefix).update(data)
  .digest().subarray(0, 32).toString('hex').toUpperCase();

export const checkpointHashes = Object.freeze([
  'A47DD97D9E18CEAF64155FAC0D8EC580E228B1061C3D20FA0534D145302DA662',
  '164E17D06C7BFA0864B2210B6CF1B600A00DC9EC0C8367084FF11F3026D2AB40',
]);

// Same 118-byte LedgerHeader::addRaw layout and LWR prefix as the retained XRPL verifier.
export function headerHash(header) {
  if (!uint32(header.index) || !uint32(header.parentCloseTime) || !uint32(header.closeTime) ||
      !Number.isInteger(header.resolution) || header.resolution < 0 || header.resolution > 255 ||
      !Number.isInteger(header.flags) || header.flags < 0 || header.flags > 255 ||
      ![header.parent, header.txRoot, header.accountRoot].every(hash))
    throw new Error('InvalidHeader');
  const bytes = Buffer.alloc(118);
  bytes.writeUInt32BE(header.index);
  bytes.writeBigUInt64BE(drops(header.totalDrops), 4);
  bytes.write(header.parent, 12, 'hex');
  bytes.write(header.txRoot, 44, 'hex');
  bytes.write(header.accountRoot, 76, 'hex');
  bytes.writeUInt32BE(header.parentCloseTime, 108);
  bytes.writeUInt32BE(header.closeTime, 112);
  bytes[116] = header.resolution;
  bytes[117] = header.flags;
  return sha512Half('LWR\0', bytes);
}

function checkHeader(header) {
  if (header?.validated !== true || header.hash !== headerHash(header)) throw new Error('HeaderConflict');
}

export const ledgerReference = ({ index, hash }) => ({ index, hash });

export function qualify(snapshot) {
  if (snapshot?.networkId !== plan.networkId || snapshot.checkpoints?.length !== 2)
    throw new Error('GenerationUnqualified');
  const [first, second] = snapshot.checkpoints;
  for (const header of [first, second, snapshot.anchor]) checkHeader(header);
  if (first.index !== 80594 || first.hash !== checkpointHashes[0] ||
      second.index !== 80595 || second.hash !== checkpointHashes[1] ||
      second.parent !== first.hash || snapshot.anchor.index <= second.index ||
      snapshot.anchor.closeTime < second.closeTime)
    throw new Error('GenerationUnqualified');
  return snapshot.anchor;
}

export function linkedHead(start, headers, window = plan.ledgerWindow) {
  if (!Array.isArray(headers) || headers.length < 1 || headers.length > window)
    throw new Error('LineageUnavailable');
  let head = start;
  for (const header of headers) {
    checkHeader(header);
    if (header.index !== head.index + 1 || header.parent !== head.hash ||
        header.parentCloseTime !== head.closeTime || header.closeTime < head.closeTime)
      throw new Error('LineageConflict');
    head = header;
  }
  return head;
}

function identity(seed) {
  if (typeof seed !== 'string' || !/^sEd[1-9A-HJ-NP-Za-km-z]+$/.test(seed) ||
      seed.length > 36 || keypairs.decodeSeed(seed).type !== 'ed25519') throw new Error('CustodyRefused');
  const keys = keypairs.deriveKeypair(seed);
  const address = keypairs.deriveAddress(keys.publicKey);
  return {
    address,
    sign(fields) {
      const tx = { ...fields, SigningPubKey: keys.publicKey };
      tx.TxnSignature = keypairs.sign(codec.encodeForSigning(tx), keys.privateKey);
      if (!keypairs.verify(codec.encodeForSigning(tx), tx.TxnSignature, keys.publicKey))
        throw new Error('SignatureVerificationFailed');
      const blob = codec.encode(tx);
      if (codec.encode(codec.decode(blob)) !== blob) throw new Error('NoncanonicalEncoding');
      return { blob, id: sha512Half('TXN\0', Buffer.from(blob, 'hex')) };
    },
  };
}

export function offlineWallets() {
  return scenarioWallets({
    A: keypairs.generateSeed({ algorithm: 'ed25519' }), B: keypairs.generateSeed({ algorithm: 'ed25519' }),
  });
}

export function freshEd25519Seed() {
  return keypairs.generateSeed({ algorithm: 'ed25519' });
}

export function seedAddress(seed) {
  return identity(seed).address;
}

export function scenarioWallets(seeds, approvedAddresses) {
  const wallets = { A: identity(seeds.A), B: identity(seeds.B) };
  const addresses = Object.fromEntries(Object.entries(wallets).map(([role, wallet]) => [role, wallet.address]));
  if (addresses.A === addresses.B || approvedAddresses &&
      (addresses.A !== approvedAddresses.A || addresses.B !== approvedAddresses.B)) throw new Error('CustodyAddressMismatch');
  return {
    addresses,
    prepare(index, sequence, fee, head) {
      const step = plan.steps[index];
      const fields = payment(step, addresses, sequence, fee, head);
      return { fields, ...wallets[step.from].sign(fields) };
    },
  };
}

function payment(step, addresses, sequence, fee, head) {
  const feeValue = drops(fee);
  const lastLedger = head.index + plan.ledgerWindow;
  if (feeValue === 0n || feeValue > drops(plan.maxFeeDrops) ||
      !uint32(sequence) || sequence === 0 || !uint32(lastLedger)) throw new Error('PaymentBounds');
  return {
    TransactionType: 'Payment', Account: addresses[step.from],
    Destination: addresses[step.to], Amount: step.amountDrops, Fee: fee,
    Flags: 0, Sequence: sequence, LastLedgerSequence: lastLedger,
  };
}

export function mockAcceptsWire({ blob, id, fields }) {
  if (sha512Half('TXN\0', Buffer.from(blob, 'hex')) !== id) return false;
  const tx = codec.decode(blob);
  return Object.keys(tx).length === Object.keys(fields).length + 2 &&
    Object.entries(fields).every(([key, value]) => key === 'Flags' ? (tx[key] ?? 0) === value : tx[key] === value) &&
    keypairs.deriveAddress(tx.SigningPubKey) === fields.Account &&
    keypairs.verify(codec.encodeForSigning(tx), tx.TxnSignature, tx.SigningPubKey);
}

export function validatePaymentMetadata(blob, fields) {
  if (typeof blob !== 'string' || !/^(?:[0-9A-F]{2}){1,8192}$/.test(blob))
    throw new Error('MetadataRefused');
  const meta = codec.decode(blob);
  if (codec.encode(meta) !== blob || meta.TransactionResult !== 'tesSUCCESS' || !uint32(meta.TransactionIndex) ||
      (meta.DeliveredAmount !== undefined && meta.DeliveredAmount !== fields.Amount) ||
      !Array.isArray(meta.AffectedNodes) || meta.AffectedNodes.length !== 2) throw new Error('MetadataConflict');
  const changes = new Map();
  for (const wrapper of meta.AffectedNodes) {
    const node = wrapper.ModifiedNode;
    const account = node?.FinalFields?.Account;
    if (Object.keys(wrapper).length !== 1 || node?.LedgerEntryType !== 'AccountRoot' || changes.has(account))
      throw new Error('MetadataConflict');
    changes.set(account, drops(node.FinalFields.Balance) - drops(node.PreviousFields?.Balance));
  }
  if (changes.get(fields.Account) !== -drops(fields.Amount) - drops(fields.Fee) ||
      changes.get(fields.Destination) !== drops(fields.Amount)) throw new Error('MetadataBalanceConflict');
  return { deliveredDrops: fields.Amount, feeDrops: fields.Fee };
}
