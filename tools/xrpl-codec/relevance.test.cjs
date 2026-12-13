const assert = require('node:assert/strict');
const test = require('node:test');
const { encode } = require('ripple-binary-codec');
const { classify, classifyMetadata } = require('./relevance.cjs');
const fixture = require('../../tests/Avklare.Recon.Sources.Xrpl.Tests/Fixtures/ledger-22581178-binary.json');

const account = 'rwbRYGjguk5LiVxp4aquZqgxWRYLjXvmaa';
const other = 'rQhWct2fv4Vc4KRjRgMrxa8xPN9Zx9iLKV';
const ledgerIndex = '0'.repeat(64);
const amount = { issuer: account, currency: 'USD', value: '0' };
const metadata = (...nodes) => ({
  AffectedNodes: nodes, TransactionIndex: 12, TransactionResult: 'tesSUCCESS',
});

test('authentic bytes include the account created in Testnet ledger 22581178', () => {
  const row = fixture.result.ledger.transactions.find((tx) =>
    tx.hash === '041D72D3B6427EBB74C2096BD1814D3F43F0E593CDC44C501A508C9DF321BB7C');
  assert.deepEqual(classify('rDPkn8esoigRj5mQK3ZkN2xwi7siVPDGpL', row.meta_blob),
    { relevant: true, reason: null });
  assert.equal(classify(account, row.meta_blob).relevant, false);
});

test('counts indirect offer issuer and zero-net trust-line changes', () => {
  const offer = metadata({ DeletedNode: {
    LedgerEntryType: 'Offer', LedgerIndex: ledgerIndex,
    FinalFields: { Account: other, TakerPays: amount },
  } });
  const trustLine = metadata({ ModifiedNode: {
    LedgerEntryType: 'RippleState', LedgerIndex: ledgerIndex,
    FinalFields: { HighLimit: amount, Balance: amount },
    PreviousFields: { Balance: amount },
  } });
  assert.equal(classify(account, encode(offer)).relevant, true);
  assert.equal(classify(account, encode(trustLine)).relevant, true);
});

test('counts a failed validated transaction through its fee payer metadata', () => {
  const failed = metadata({ ModifiedNode: {
    LedgerEntryType: 'AccountRoot', LedgerIndex: ledgerIndex,
    FinalFields: { Account: account, Balance: '990' },
    PreviousFields: { Balance: '1000' },
  } });
  failed.TransactionResult = 'tecPATH_DRY';
  assert.equal(classify(account, encode(failed)).relevant, true);
  assert.equal(classify(account.toUpperCase(), encode(failed)).relevant, false);
});

test('ignores previous fields and issuer-bearing amounts outside the protocol list', () => {
  const previousOnly = metadata({ ModifiedNode: {
    LedgerEntryType: 'RippleState', LedgerIndex: ledgerIndex,
    FinalFields: { Balance: amount },
    PreviousFields: { HighLimit: amount },
  } });
  assert.equal(classify(account, encode(previousOnly)).relevant, false);
});

test('leaves unreviewed objects, MPT issuers and malformed metadata unresolved', () => {
  const oracle = metadata({ ModifiedNode: {
    LedgerEntryType: 'Oracle', LedgerIndex: ledgerIndex,
    FinalFields: { Owner: account },
  } });
  assert.equal(classify(account, encode(oracle)).relevant, null);
  assert.equal(classify(account, 'FFFF').relevant, null);
  const mpt = metadata({ ModifiedNode: {
    LedgerEntryType: 'Offer', LedgerIndex: ledgerIndex,
    FinalFields: { MPTokenIssuanceID: '12'.repeat(24) },
  } });
  assert.equal(classify(account, encode(mpt)).relevant, null);
  assert.equal(classify(account, encode({ TransactionIndex: 3 })).relevant, null);
  assert.throws(() => classifyMetadata(account, metadata({ InvalidWrapper: {} })));
});
