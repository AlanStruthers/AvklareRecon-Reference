import { checkpointHashes, headerHash, mockAcceptsWire } from './protocol.mjs';
import { plan } from './plan.mjs';

const root = '0'.repeat(64);
const checkpoint = (index, hash, parent, txRoot, accountRoot, totalDrops, parentCloseTime, closeTime) =>
  ({ index, hash, parent, txRoot, accountRoot, totalDrops, parentCloseTime, closeTime,
    resolution: 10, flags: 0, validated: true });

// Public checkpoint header values already retained in the C2 adapter's offline tests.
const first = checkpoint(80594, checkpointHashes[0],
  '2860C933A2D32641CF25234C8425CDE5B213D3F6FF53152B7EF6B84375A5E536',
  '4DAA8A0FE6044A6693A84A086B587592A68A79519B0B60318138952CCEF741BA',
  '591924E1D013684E60931EDB95C37E087CEFB4DDABBA3DDA28EA591B206A8BB5',
  '99999999710242706', 849237720, 849237721);
const second = checkpoint(80595, checkpointHashes[1], first.hash,
  '5977A0AC3AA80C13D73446FF63F2E049F51D66F0CEFC1ACA23563EAFD092E7A9',
  'D067E3A1C152E45067E736FBBFC209639AE7324A2E5DE15A12353AAEAA423284',
  '99999999710242670', 849237721, 849237722);

function successor(head) {
  const next = checkpoint(head.index + 1, undefined, head.hash, root, root,
    head.totalDrops, head.closeTime, head.closeTime + 1);
  return { ...next, hash: headerHash(next) };
}

export function mockTransport(mode) {
  let head = successor(second);
  let pending;
  let count = 0;
  return {
    snapshot() {
      const networkId = mode === 'wrong-network' ? 0 : 1;
      const checkpoints = [structuredClone(first), structuredClone(second)];
      if (mode === 'checkpoint-conflict') checkpoints[1].parent = root;
      return { networkId, checkpoints, anchor: head,
        opening: { A: plan.openingDrops, B: plan.openingDrops },
        reserveDrops: '1000000', sequences: { A: 100, B: 100 },
        fees: ['12', '13', '14', mode === 'fee-limit' ? '51' : '15'] };
    },
    submit(wire) {
      if (!mockAcceptsWire(wire)) throw new Error('MockWireConflict');
      const { id, fields } = wire;
      pending = { id, fields };
      count++;
      if (mode === 'ambiguous' && count === 2) throw new Error('MockLostAcknowledgement');
      return { accepted: true, id };
    },
    observe(id) {
      if (pending?.id !== id) throw new Error('UnexpectedObservation');
      const { fields } = pending;
      head = successor(head);
      if (mode === 'unobserved') return { headers: [head], transaction: null };
      const transaction = {
        id, ledgerIndex: head.index, ledgerHash: head.hash, result: 'tesSUCCESS',
        account: fields.Account, destination: fields.Destination, sequence: fields.Sequence,
        deliveredDrops: mode === 'wrong-delivery' ? '1' : fields.Amount, feeDrops: fields.Fee,
        validated: true,
      };
      return { headers: [head], transaction };
    },
  };
}
