const { decode, encode } = require('ripple-binary-codec');

function canonical(blob) {
  const decoded = decode(blob);
  if (encode(decoded) !== blob.toUpperCase()) {
    throw new Error('Financial input did not round-trip byte for byte');
  }
  return decoded;
}

function decodeFinancial(record) {
  return { transaction: canonical(record.transaction), metadata: canonical(record.metadata) };
}

if (require.main === module) {
  const { records } = JSON.parse(require('node:fs').readFileSync(0, 'utf8'));
  process.stdout.write(JSON.stringify({
    version: require('./node_modules/ripple-binary-codec/package.json').version,
    records: records.map(decodeFinancial),
  }));
}

module.exports = { decodeFinancial };
