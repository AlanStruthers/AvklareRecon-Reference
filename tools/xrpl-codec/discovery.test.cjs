const assert = require('node:assert/strict');
const test = require('node:test');
const { coreTypes, encode } = require('ripple-binary-codec');
const { discover } = require('./discovery.cjs');
const { classify } = require('./relevance.cjs');

const holder = 'rwbRYGjguk5LiVxp4aquZqgxWRYLjXvmaa';
const issuer = 'rQhWct2fv4Vc4KRjRgMrxa8xPN9Zx9iLKV';
const oracleOwner = 'rEbhFM4Ce4WzkrDGLk3Ra61N5B7AkqQkrC';
const oracleMeta = '201C00000000F8E51100612501588FB7550FFC61F83A68D450DB8D5DC9D797296D4300179AAB392C5CEE43261549701B35568AE51339BBD53DEBC3E852AB32AF2DBC3880CC3BB63878FB7D011EA8176756AAE624014D2DF162400000000576C1F8E1E7220000000024014D2DF22D0000000262400000000576C1EE8114A00316E5DDE81537D715791AADBEAE3C59F64B3BE1E1E51100802501588FB7553D71F8C2482E74263CE24C6486973D236D8530FBFC1A86E82C1A05A6EBE0B09A56C03343228804C861D2EE8E1D0F77B522C7ED0AFDC672A11B625BDA7DCCB14F85E62F6B05CCF2F018E02030170000000000380A2A041006011A5553444300000000000000000000000000000000021A0000000000000000000000004145440000000000E1F1E1E722000000002F6B05CCF7203300000001340000000000000000701C0863757272656E6379701D1870726963652D6F7261636C652D63797061746F722D6269648214A00316E5DDE81537D715791AADBEAE3C59F64B3BF018E02030170000000000380A29041006011A5553444300000000000000000000000000000000021A0000000000000000000000004145440000000000E1F1E1E1F1031000';

function bytes(...nodes) {
  return encode({ TransactionIndex: 0, TransactionResult: 'tesSUCCESS', AffectedNodes: nodes });
}

function node(type, fields, kind = 'ModifiedNode') {
  return { [kind]: { LedgerEntryType: type, LedgerIndex: '0'.repeat(64),
    [kind === 'CreatedNode' ? 'NewFields' : 'FinalFields']: fields } };
}

test('resolves authoritative Oracle metadata from ledger 22581177, transaction 1D285557…', () => {
  assert.deepEqual(discover(oracleMeta), { accounts: [oracleOwner], reasons: [] });
  assert.equal(classify(holder, oracleMeta).relevant, null);
  const oracleOnly = bytes(node('Oracle', { Owner: oracleOwner }, 'CreatedNode'));
  assert.deepEqual(discover(oracleOnly), { accounts: [oracleOwner], reasons: [] });
});

test('shares zero-net indirect issuer discovery while keeping other membership unresolved', () => {
  const metadata = bytes(
    node('Offer', { TakerPays: { currency: 'USD', issuer, value: '0' } }, 'DeletedNode'),
    node('Credential', { Subject: holder, Issuer: issuer }),
  );
  const { accounts, reasons } = discover(metadata);
  assert.ok(accounts.includes(issuer));
  assert.ok(!accounts.includes(holder));
  assert.deepEqual(reasons, ['Unreviewed ledger object: Credential']);
});

test('extracts the MPT issuance issuer and holder from canonical MPToken metadata', () => {
  const metadata = bytes(node('MPToken', {
    Account: holder, MPTokenIssuanceID: '01020304' + coreTypes.AccountID.from(issuer).toHex()
  }, 'CreatedNode'));
  assert.deepEqual(discover(metadata), { accounts: [holder, issuer].sort(), reasons: [] });
  assert.equal(classify(issuer, metadata).relevant, null);
});

test('leaves unfamiliar Oracle fields and malformed metadata unresolved', () => {
  const newerOracle = bytes(node('Oracle', { Owner: oracleOwner, Account: holder }));
  assert.deepEqual(discover(newerOracle), {
    accounts: [oracleOwner], reasons: ['Unreviewed Oracle field: Account'],
  });
  assert.deepEqual(discover('FFFF').accounts, []);
  assert.notEqual(discover('FFFF').reasons.length, 0);
});

test('keeps native fee-only failures and marks MPT-valued offer amounts unresolved', () => {
  const failed = encode({ TransactionIndex: 0, TransactionResult: 'tecPATH_DRY', AffectedNodes: [
    node('AccountRoot', { Account: holder, Balance: '990' }),
  ] });
  assert.deepEqual(discover(failed), { accounts: [holder], reasons: [] });
  const mptOffer = bytes(node('Offer', {
    Account: holder,
    TakerGets: { mpt_issuance_id: '01020304' + coreTypes.AccountID.from(issuer).toHex(), value: '1' },
  }));
  assert.deepEqual(discover(mptOffer), {
    accounts: [holder], reasons: ['Unreviewed amount format: TakerGets'],
  });
});

test('distinguishes an explicit 20-byte zero account from a default', () => {
  const zero = 'rrrrrrrrrrrrrrrrrrrrrhoLvTp';
  const metadata = bytes(node('AccountRoot', { Account: zero }));
  assert.deepEqual(discover(metadata), { accounts: [zero], reasons: [] });
});

test('rejects misplaced account and scalar fields across every reviewed object', () => {
  for (const type of ['AccountRoot', 'AMM', 'DirectoryNode', 'Offer', 'RippleState',
    'SignerList', 'Ticket', 'Oracle', 'MPToken', 'MPTokenIssuance']) {
    assert.deepEqual(discover(bytes(node(type, { Destination: holder, SourceTag: 123 }))), {
      accounts: [], reasons: [`Unreviewed ${type} field: Destination`, `Unreviewed ${type} field: SourceTag`],
    });
  }
});

test('handles pinned sponsorship fields without granting unfamiliar fields meaning', () => {
  const metadata = bytes(node('Ticket', { Account: holder, Sponsor: issuer, Flags: 0, SourceTag: 123 }));
  assert.deepEqual(discover(metadata), {
    accounts: [holder, issuer].sort(), reasons: ['Unreviewed Ticket field: SourceTag'],
  });
});

test('ignores pinned nested accounts and issuer-like fields outside the traversal', () => {
  const metadata = bytes(
    node('SignerList', { SignerEntries: [{ SignerEntry: { Account: holder, SignerWeight: 1 } }] }),
    node('RippleState', { Balance: { currency: 'USD', issuer, value: '1' } }),
    node('DirectoryNode', { TakerPaysIssuer: coreTypes.AccountID.from(issuer).toHex() }),
  );
  assert.deepEqual(discover(metadata), { accounts: [], reasons: [] });
});
