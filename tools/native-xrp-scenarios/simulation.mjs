import { createHash } from 'node:crypto';
import { lstat, open, realpath } from 'node:fs/promises';
import { isAbsolute, join } from 'node:path';
import { drops, expectedBalances, plan, validatePlan } from './plan.mjs';
import { ledgerReference, linkedHead, offlineWallets, qualify } from './protocol.mjs';
import { mockTransport } from './mock.mjs';

export const journalName = 'mission-019a-attempt.jsonl';
const modes = ['success', 'ambiguous', 'unobserved', 'wrong-network', 'checkpoint-conflict',
  'fee-limit', 'wrong-delivery'];
const digest = (value) => createHash('sha256').update(JSON.stringify(value)).digest('hex');

async function openJournal(directory) {
  if (typeof directory !== 'string' || !isAbsolute(directory) ||
      !(await lstat(directory)).isDirectory() || await realpath(directory) !== directory)
    throw new Error('EvidenceDirectoryRequired');
  return open(join(directory, journalName), 'wx', 0o600);
}

function checkPrerequisites(snapshot) {
  const reserve = drops(snapshot.reserveDrops);
  if (reserve === 0n || !Array.isArray(snapshot.fees) || snapshot.fees.length !== plan.steps.length)
    throw new Error('InvalidPreflight');
  for (const role of ['A', 'B']) {
    const sequence = snapshot.sequences?.[role];
    if (!Number.isInteger(sequence) || sequence < 1 || sequence > 0xFFFFFFFF - plan.submissionLimit ||
        drops(snapshot.opening[role]) < drops(plan.openingDrops))
      throw new Error('InvalidOpening');
  }
  const candidates = plan.steps.map(({ id }, index) => ({ id, feeDrops: snapshot.fees[index] }));
  for (const row of expectedBalances(snapshot.opening, candidates)) {
    if (Object.values(row.balances).some((amount) => drops(amount) < reserve))
      throw new Error('ReserveWouldBeBreached');
  }
}

function verifiedObservation(observation, head, wire) {
  const nextHead = linkedHead(head, observation?.headers);
  const tx = observation.transaction;
  const { fields, id } = wire;
  const ledger = observation.headers.find((header) => header.index === tx?.ledgerIndex);
  if (!ledger || tx.validated !== true || tx.result !== 'tesSUCCESS' || tx.id !== id ||
      tx.ledgerHash !== ledger.hash || tx.ledgerIndex > fields.LastLedgerSequence ||
      tx.account !== fields.Account || tx.destination !== fields.Destination || tx.sequence !== fields.Sequence ||
      tx.deliveredDrops !== fields.Amount || tx.feeDrops !== fields.Fee)
    throw new Error('ValidationUnavailable');
  return {
    nextHead, ledger,
    validated: {
      feeDrops: tx.feeDrops, deliveredDrops: tx.deliveredDrops, ledger: ledgerReference(ledger),
      lineage: observation.headers.map((header) => ({ ...ledgerReference(header), parent: header.parent })),
    },
  };
}

export async function simulate({ authorized, directory, mode, candidate = plan }) {
  if (authorized !== true || !modes.includes(mode)) throw new Error('OfflineAuthorizationRequired');
  validatePlan(candidate);
  const file = await openJournal(directory);
  const transport = mockTransport(mode);
  let bytes = 0;
  let calls = 0;
  let responseBytes = 0;
  let submissions = 0;
  let phase = 'preflight';
  const deadline = performance.now() + 30_000;
  const validatedFees = [];
  const boundaries = [];
  let expected = [];
  let status = 'stopped';
  async function record(event, fields = {}) {
    const line = JSON.stringify({ event, ...fields }) + '\n';
    bytes += Buffer.byteLength(line);
    if (bytes > 16 * 1024) throw new Error('JournalLimitExceeded');
    await file.writeFile(line, 'utf8');
    await file.sync();
  }
  function exchange(operation, input) {
    if (++calls > 9 || performance.now() >= deadline) throw new Error('MockBudgetExceeded');
    const response = transport[operation](input);
    responseBytes += Buffer.byteLength(JSON.stringify(response));
    if (responseBytes > 64 * 1024) throw new Error('MockBudgetExceeded');
    return response;
  }

  try {
    await record('attempt', { planId: plan.id, planSha256: digest(plan), mode, provenance: 'offline-mock' });
    const snapshot = exchange('snapshot');
    phase = 'generation';
    let head = qualify(snapshot);
    phase = 'capacity';
    checkPrerequisites(snapshot);
    const wallets = offlineWallets();
    const sequences = { ...snapshot.sequences };
    await record('qualified', { networkId: snapshot.networkId, checkpoints: snapshot.checkpoints.map(ledgerReference),
      anchor: ledgerReference(head), checkpointToAnchorIndependentlyVerified: false,
      addresses: wallets.addresses, openingDrops: snapshot.opening, reserveDrops: snapshot.reserveDrops });
    boundaries.push({ period: 0, ledger: ledgerReference(head), expectedDrops: snapshot.opening });
    for (const [index, step] of plan.steps.entries()) {
      phase = 'prepare';
      const wire = wallets.prepare(index, sequences[step.from], snapshot.fees[index], head);
      phase = 'permit';
      await record('permit', { scenarioId: step.id, transactionId: wire.id, sender: wire.fields.Account,
        destination: wire.fields.Destination, amountDrops: step.amountDrops, proposedFeeDrops: wire.fields.Fee,
        sequence: wire.fields.Sequence, lastLedgerSequence: wire.fields.LastLedgerSequence, anchor: ledgerReference(head) });
      submissions++;
      phase = 'submit';
      let acknowledged = false;
      try {
        const reply = exchange('submit', wire);
        acknowledged = reply.accepted === true && reply.id === wire.id;
      } catch {
        // A committed permit is consumed even when the acknowledgement cannot be recovered.
      }
      await record('receipt', { scenarioId: step.id, outcome: acknowledged ? 'acknowledged' : 'unknown' });
      phase = 'observation';
      let observed;
      try {
        observed = verifiedObservation(exchange('observe', wire.id), head, wire);
      } catch {
        await record('observation', { scenarioId: step.id, outcome: 'unresolved', transactionId: wire.id });
        status = acknowledged ? 'stopped-unresolved' : 'stopped-ambiguous';
        break;
      }
      const { nextHead, ledger, validated } = observed;
      head = nextHead;
      sequences[step.from]++;
      validatedFees.push({ id: step.id, feeDrops: validated.feeDrops });
      expected = expectedBalances(snapshot.opening, validatedFees);
      await record('observation', { scenarioId: step.id, outcome: 'mock-validated',
        transactionId: wire.id, ...validated });
      if (plan.steps[index + 1]?.period !== step.period) {
        const boundary = { period: step.period, ledger: ledgerReference(ledger), expectedDrops: expected.at(-1).balances };
        boundaries.push(boundary);
        await record('boundary', boundary);
      }
      if (!acknowledged) {
        status = 'stopped-ambiguous';
        break;
      }
      if (index + 1 === plan.steps.length) status = 'completed-offline';
    }
  } catch {
    // Keep diagnostics bounded and never serialize thrown exceptions or signed wire bytes.
    await record('stopped', { phase });
  } finally {
    try {
      await record('result', { status, submissions, calls, responseBytes, expected, boundaries,
        balanceAgreement: 'NotAssessed', historyCompleteness: 'NotAssessed', statementEligible: false });
    } finally { await file.close(); }
  }
  return { status, submissions, calls, expected, boundaries };
}
