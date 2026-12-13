const assert = require('node:assert/strict');
const test = require('node:test');
const { decodeFinancial } = require('./financial.cjs');
const fixture = require('../../tests/Avklare.Recon.Sources.Xrpl.Tests/Fixtures/financial-binding.json');

test('financial decoder reproduces authenticated fixture fields byte for byte', () => {
  for (const row of fixture.transactions) {
    assert.deepEqual(decodeFinancial({ transaction: row.tx_blob, metadata: row.meta_blob }),
      { transaction: row.transaction, metadata: row.metadata });
  }
});

test('financial decoder rejects truncated or noncanonical binary', () => {
  const row = fixture.transactions[0];
  assert.throws(() => decodeFinancial({ transaction: row.tx_blob, metadata: row.meta_blob.slice(0, -2) }));
  assert.throws(() => decodeFinancial({ transaction: row.tx_blob + '00', metadata: row.meta_blob }));
});
