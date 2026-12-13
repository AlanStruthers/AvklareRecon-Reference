const { DEFAULT_DEFINITIONS, decode, encode } = require('ripple-binary-codec');

// Object coverage reviewed for the rippled 3.4.0 TxMeta::getAffectedAccounts
// traversal. New types need review even when the codec can decode them.
const supportedObjects = new Set([
  'AccountRoot', 'AMM', 'DirectoryNode', 'Offer', 'RippleState', 'SignerList', 'Ticket',
]);
const issuerAmounts = new Set(['HighLimit', 'LowLimit', 'TakerPays', 'TakerGets']);
const accountFields = new Set([
  'Account', 'Owner', 'Destination', 'Issuer', 'Authorize', 'Unauthorize',
  'RegularKey', 'NFTokenMinter', 'EmitCallback', 'Holder', 'Delegate',
  'OtherChainSource', 'OtherChainDestination', 'AttestationSignerAccount',
  'AttestationRewardAccount', 'LockingChainDoor', 'IssuingChainDoor', 'Subject',
  'Borrower', 'Counterparty', 'Sponsor', 'HighSponsor', 'LowSponsor',
  'CounterpartySponsor', 'Sponsee',
]);
const zeroAccount = 'rrrrrrrrrrrrrrrrrrrrrhoLvTp';

function classifyMetadata(account, metadata) {
  if (!Array.isArray(metadata.AffectedNodes) ||
      !Number.isInteger(metadata.TransactionIndex) ||
      typeof metadata.TransactionResult !== 'string') {
    throw new Error('Malformed transaction metadata envelope');
  }
  let relevant = false;
  let unsupported = null;
  for (const wrapper of metadata.AffectedNodes) {
    const [kind] = Object.keys(wrapper);
    if (Object.keys(wrapper).length !== 1 ||
        !['CreatedNode', 'ModifiedNode', 'DeletedNode'].includes(kind)) {
      throw new Error('Malformed affected-node wrapper');
    }
    const node = wrapper[kind];
    if (!supportedObjects.has(node.LedgerEntryType)) {
      unsupported ??= `Unreviewed ledger object: ${node.LedgerEntryType}`;
      continue;
    }
    // PreviousFields are deliberately excluded by TxMeta::getAffectedAccounts.
    const fields = kind === 'CreatedNode' ? node.NewFields : node.FinalFields;
    if (fields === undefined) continue;
    for (const [name, value] of Object.entries(fields)) {
      if (DEFAULT_DEFINITIONS.field.fromString(name).type.name === 'AccountID') {
        if (!accountFields.has(name)) {
          unsupported ??= `Unreviewed account field: ${name}`;
        } else if (value && value !== zeroAccount && value === account) {
          relevant = true;
        }
      } else if (issuerAmounts.has(name) && typeof value !== 'string') {
        if (typeof value?.issuer !== 'string') {
          unsupported ??= `Unreviewed amount format: ${name}`;
        } else if (value.issuer !== zeroAccount && value.issuer === account) {
          relevant = true;
        }
      } else if (name === 'MPTokenIssuanceID') {
        unsupported ??= 'MPT issuer extraction is outside the reviewed model';
      }
    }
  }
  // A supported matching field proves inclusion even when another node is unknown.
  if (relevant) return { relevant: true, reason: null };
  return { relevant: unsupported === null ? false : null, reason: unsupported };
}

function classify(account, hex) {
  try {
    const metadata = decode(hex);
    if (encode(metadata) !== hex.toUpperCase()) {
      return { relevant: null, reason: 'Metadata did not round-trip byte for byte' };
    }
    return classifyMetadata(account, metadata);
  } catch {
    return { relevant: null, reason: 'Malformed metadata or unsupported binary codec schema' };
  }
}

if (require.main === module) {
  const { account, blobs } = JSON.parse(require('node:fs').readFileSync(0, 'utf8'));
  process.stdout.write(JSON.stringify(blobs.map((blob) => classify(account, blob))));
}

module.exports = { classify, classifyMetadata };
