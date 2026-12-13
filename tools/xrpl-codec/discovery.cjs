const { DEFAULT_DEFINITIONS, coreTypes, decode, encode } = require('ripple-binary-codec');

const model = 'rippled/4a4fded2eba11427c48ce3f24d9c1aea5e7a9d17:account-discovery-v3';
// Direct fields from the pinned ledger_entries.macro and LedgerFormats.cpp.
// Codec recognition alone does not establish a field's role on a given object.
const commonFields = ['LedgerIndex', 'LedgerEntryType', 'Flags', 'Sponsor'];
const objectFields = new Map(Object.entries({
  AccountRoot: [
    'Account', 'Sequence', 'Balance', 'OwnerCount', 'PreviousTxnID', 'PreviousTxnLgrSeq',
    'AccountTxnID', 'RegularKey', 'EmailHash', 'WalletLocator', 'WalletSize', 'MessageKey',
    'TransferRate', 'Domain', 'TickSize', 'TicketCount', 'NFTokenMinter', 'MintedNFTokens',
    'BurnedNFTokens', 'FirstNFTokenSequence', 'SponsoredOwnerCount', 'SponsoringOwnerCount',
    'SponsoringAccountCount', 'AMMID', 'VaultID', 'LoanBrokerID',
  ],
  AMM: [
    'Account', 'TradingFee', 'VoteSlots', 'AuctionSlot', 'LPTokenBalance', 'Asset', 'Asset2',
    'OwnerNode', 'PreviousTxnID', 'PreviousTxnLgrSeq',
  ],
  DirectoryNode: [
    'Owner', 'TakerPaysCurrency', 'TakerPaysIssuer', 'TakerPaysMPT', 'TakerGetsCurrency',
    'TakerGetsIssuer', 'TakerGetsMPT', 'ExchangeRate', 'Indexes', 'RootIndex', 'IndexNext',
    'IndexPrevious', 'NFTokenID', 'PreviousTxnID', 'PreviousTxnLgrSeq', 'DomainID',
  ],
  Offer: [
    'Account', 'Sequence', 'TakerPays', 'TakerGets', 'BookDirectory', 'BookNode', 'OwnerNode',
    'PreviousTxnID', 'PreviousTxnLgrSeq', 'Expiration', 'DomainID', 'AdditionalBooks',
  ],
  RippleState: [
    'Balance', 'LowLimit', 'HighLimit', 'PreviousTxnID', 'PreviousTxnLgrSeq', 'LowNode',
    'LowQualityIn', 'LowQualityOut', 'HighNode', 'HighQualityIn', 'HighQualityOut',
    'HighSponsor', 'LowSponsor',
  ],
  SignerList: [
    'Owner', 'OwnerNode', 'SignerQuorum', 'SignerEntries', 'SignerListID',
    'PreviousTxnID', 'PreviousTxnLgrSeq',
  ],
  Ticket: ['Account', 'OwnerNode', 'TicketSequence', 'PreviousTxnID', 'PreviousTxnLgrSeq'],
  Oracle: [
    'Owner', 'OracleDocumentID', 'Provider', 'PriceDataSeries', 'AssetClass', 'LastUpdateTime',
    'URI', 'OwnerNode', 'PreviousTxnID', 'PreviousTxnLgrSeq',
  ],
  MPToken: [
    'Account', 'MPTokenIssuanceID', 'MPTAmount', 'LockedAmount', 'OwnerNode', 'PreviousTxnID',
    'PreviousTxnLgrSeq', 'ConfidentialBalanceInbox', 'ConfidentialBalanceSpending',
    'ConfidentialBalanceVersion', 'IssuerEncryptedBalance', 'AuditorEncryptedBalance',
    'HolderEncryptionKey',
  ],
  MPTokenIssuance: [
    'Issuer', 'Sequence', 'TransferFee', 'OwnerNode', 'AssetScale', 'MaximumAmount',
    'OutstandingAmount', 'LockedAmount', 'MPTokenMetadata', 'PreviousTxnID',
    'PreviousTxnLgrSeq', 'DomainID', 'ImmutableFlags', 'ReferenceHolding', 'IssuerEncryptionKey',
    'AuditorEncryptionKey', 'ConfidentialOutstandingAmount',
  ],
}).map(([type, fields]) => [type, new Set([...commonFields, ...fields])]));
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

function discoverMetadata(metadata) {
  if (!Array.isArray(metadata.AffectedNodes) || !Number.isInteger(metadata.TransactionIndex) ||
      metadata.TransactionIndex < 0 || typeof metadata.TransactionResult !== 'string') {
    throw new Error('Malformed transaction metadata envelope');
  }

  const accounts = new Set();
  const reasons = new Set();
  function include(account) {
    if (account && account !== zeroAccount) accounts.add(account);
  }

  for (const wrapper of metadata.AffectedNodes) {
    const keys = Object.keys(wrapper);
    const [kind] = keys;
    if (keys.length !== 1 || !['CreatedNode', 'ModifiedNode', 'DeletedNode'].includes(kind)) {
      throw new Error('Malformed affected-node wrapper');
    }
    const node = wrapper[kind];
    const type = node.LedgerEntryType;
    const allowedFields = objectFields.get(type);
    if (!allowedFields) {
      reasons.add(`Unreviewed ledger object: ${type}`);
      continue;
    }

    const fields = kind === 'CreatedNode' ? node.NewFields : node.FinalFields;
    if (fields === undefined) continue;
    for (const [name, value] of Object.entries(fields)) {
      if (!allowedFields.has(name)) {
        reasons.add(`Unreviewed ${type} field: ${name}`);
        continue;
      }
      const fieldType = DEFAULT_DEFINITIONS.field.fromString(name).type.name;
      if (fieldType === 'AccountID') {
        // STAccount distinguishes a zero-length default from an explicit 20-byte ID.
        if (accountFields.has(name) && typeof value === 'string' && value) accounts.add(value);
        else reasons.add(`Unreviewed account field: ${name}`);
      } else if (issuerAmounts.has(name)) {
        if (typeof value === 'string') continue; // XRP has no issuer.
        if (typeof value?.issuer === 'string') include(value.issuer);
        else reasons.add(`Unreviewed amount format: ${name}`);
      } else if (name === 'MPTokenIssuanceID') {
        if (typeof value !== 'string' || !/^[0-9a-f]{48}$/i.test(value)) {
          reasons.add('Malformed MPTokenIssuanceID');
          continue;
        }
        // MPTIssue::getIssuer skips the four-byte sequence in the 192-bit ID.
        include(coreTypes.AccountID.from(value.slice(8).toUpperCase()).toJSON());
      }
      // TxMeta ignores every other direct field type and never descends into arrays/objects.
    }
  }
  return { accounts: [...accounts].sort(), reasons: [...reasons].sort() };
}

function discover(hex) {
  try {
    const metadata = decode(hex);
    if (encode(metadata) !== hex.toUpperCase()) {
      return { accounts: [], reasons: ['Metadata did not round-trip byte for byte'] };
    }
    return discoverMetadata(metadata);
  } catch {
    return { accounts: [], reasons: ['Malformed metadata or unsupported binary codec schema'] };
  }
}

if (require.main === module) {
  const { blobs } = JSON.parse(require('node:fs').readFileSync(0, 'utf8'));
  const version = require('./node_modules/ripple-binary-codec/package.json').version;
  process.stdout.write(JSON.stringify({ model, version, records: blobs.map(discover) }));
}

module.exports = { discover };
