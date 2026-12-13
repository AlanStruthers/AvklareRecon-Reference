import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtemp, readFile, realpath, rmdir, unlink } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { drops, expectedBalances, plan, validatePlan } from './plan.mjs';
import { linkedHead, qualify } from './protocol.mjs';
import { mockTransport } from './mock.mjs';
import { journalName, simulate } from './simulation.mjs';

const opening = { A: '10000000', B: '10000000' };
const cli = fileURLToPath(new URL('./scenario.mjs', import.meta.url));

async function evidence(t) {
  const directory = await realpath(await mkdtemp(join(tmpdir(), 'avklare-019a-')));
  const journal = join(directory, journalName);
  t.after(async () => {
    await unlink(journal).catch((error) => { if (error.code !== 'ENOENT') throw error; });
    await rmdir(directory);
  });
  return { directory, journal };
}

const readEvents = async (journal) => (await readFile(journal, 'utf8')).trimEnd().split('\n').map(JSON.parse);

test('only the fixed native XRP plan is accepted', () => {
  assert.equal(validatePlan(structuredClone(plan)), plan);
  const changed = structuredClone(plan);
  changed.steps[0].amountDrops = '1000001';
  assert.throws(() => validatePlan(changed), /UnapprovedPlan/);
  assert.throws(() => validatePlan({ ...plan, networkId: 0 }), /UnapprovedPlan/);
});

test('drop strings and fee validation are exact', () => {
  assert.equal(drops('9007199254740993'), 9007199254740993n);
  for (const value of [0, '01', '-1', '1.1', '1e0', '100000000000000001'])
    assert.throws(() => drops(value), /InvalidDrops/);
  assert.throws(() => expectedBalances(opening, [{ id: 'P01', feeDrops: '51' }]), /FeeOutOfBounds/);
  assert.throws(() => expectedBalances(opening, [{ id: 'P02', feeDrops: '12' }]), /UnexpectedScenarioId/);
  assert.throws(() => expectedBalances({ A: '0', B: '10000000' }, [{ id: 'P01', feeDrops: '12' }]), /NegativeExpectedBalance/);
  assert.deepEqual(expectedBalances(opening, []), []);
});

test('network identity, canonical checkpoints and strict bounded chain are checked', () => {
  const snapshot = mockTransport('success').snapshot();
  const anchor = qualify(snapshot);
  assert.equal(anchor.index, 80596);
  assert.throws(() => qualify({ ...snapshot, networkId: 0 }), /GenerationUnqualified/);
  assert.throws(() => qualify(mockTransport('checkpoint-conflict').snapshot()), /HeaderConflict/);
  assert.throws(() => linkedHead(anchor, [anchor]), /LineageConflict/);
  assert.throws(() => linkedHead(anchor, Array(5).fill(anchor)), /LineageUnavailable/);
});

test('four native payments retain exact mock fees, boundaries and unique transaction IDs', async (t) => {
  const { directory, journal } = await evidence(t);
  const result = await simulate({ authorized: true, directory, mode: 'success' });
  assert.equal(result.status, 'completed-offline');
  assert.equal(result.submissions, 4);
  assert.equal(result.calls, 9);
  assert.deepEqual(result.boundaries.map((item) => [item.ledger.index, item.expectedDrops]), [
    [80596, opening],
    [80598, { A: '8749975', B: '11250000' }],
    [80600, { A: '9049960', B: '10949986' }],
  ]);
  const records = await readEvents(journal);
  const permits = records.filter(({ event }) => event === 'permit');
  assert.equal(new Set(permits.map(({ transactionId }) => transactionId)).size, 4);
  const observations = records.filter(({ event }) => event === 'observation');
  for (const [index, observed] of observations.entries()) {
    assert.equal(permits[index].transactionId, observed.transactionId);
    assert.equal(permits[index].anchor.hash, observed.lineage[0].parent);
    assert.ok(records.indexOf(permits[index]) < records.indexOf(observed));
  }
  assert.deepEqual(observations.map(({ feeDrops }) => feeDrops), ['12', '13', '14', '15']);
  assert.equal(records.at(-1).balanceAgreement, 'NotAssessed');
  assert.equal(records.at(-1).historyCompleteness, 'NotAssessed');
  assert.equal(records.at(-1).statementEligible, false);
  assert.doesNotMatch(await readFile(journal, 'utf8'), /privateKey|secret|seed|TxnSignature|\bblob\b|sEd[1-9A-HJ-NP-Za-km-z]{20,}/i);
});

test('lost acknowledgement observes only the original and stops the remaining plan', async (t) => {
  const { directory, journal } = await evidence(t);
  const result = await simulate({ authorized: true, directory, mode: 'ambiguous' });
  const records = await readEvents(journal);
  assert.equal(result.status, 'stopped-ambiguous');
  assert.equal(result.submissions, 2);
  const permits = records.filter(({ event }) => event === 'permit');
  assert.deepEqual(permits.map(({ scenarioId }) => scenarioId), ['P01', 'P02']);
  assert.ok(records.some(({ scenarioId, event, outcome }) => scenarioId === 'P02' && event === 'receipt' && outcome === 'unknown'));
  assert.ok(records.some(({ event, transactionId, outcome }) => event === 'observation' &&
    transactionId === permits[1].transactionId && outcome === 'mock-validated'));
  const prior = await readFile(journal);
  await assert.rejects(simulate({ authorized: true, directory, mode: 'success' }), { code: 'EEXIST' });
  assert.deepEqual(await readFile(journal), prior);
});

for (const mode of ['unobserved', 'wrong-delivery']) {
  test(`incomplete evidence stops without further permits (${mode})`, async (t) => {
    const { directory, journal } = await evidence(t);
    const result = await simulate({ authorized: true, directory, mode });
    assert.equal(result.status, 'stopped-unresolved');
    assert.equal(result.submissions, 1);
    assert.deepEqual(result.expected, []);
    assert.ok((await readEvents(journal)).some(({ event, outcome }) => event === 'observation' && outcome === 'unresolved'));
  });
}

for (const mode of ['wrong-network', 'checkpoint-conflict', 'fee-limit']) {
  test(`invalid preflight never issues a permit (${mode})`, async (t) => {
    const { directory, journal } = await evidence(t);
    const result = await simulate({ authorized: true, directory, mode });
    assert.equal(result.status, 'stopped');
    assert.equal(result.submissions, 0);
    assert.equal((await readEvents(journal)).some(({ event }) => event === 'permit'), false);
  });
}

test('missing authorization or configuration, and any live command, refuse before creating evidence', async (t) => {
  const { directory, journal } = await evidence(t);
  await assert.rejects(simulate({ authorized: false, directory, mode: 'success' }), /OfflineAuthorizationRequired/);
  for (const args of [[], ['live', directory], ['simulate', directory], ['simulate', '--confirm-offline', 'relative']]) {
    const child = spawnSync(process.execPath, [cli, ...args], { encoding: 'utf8' });
    assert.equal(child.status, 2, child.stderr);
  }
  await assert.rejects(readFile(journal), { code: 'ENOENT' });
});

test('concurrent starts for one directory consume one attempt', async (t) => {
  const { directory, journal } = await evidence(t);
  const request = { authorized: true, directory, mode: 'success' };
  const results = await Promise.allSettled([simulate(request), simulate(request)]);
  assert.equal(results.filter(({ status }) => status === 'fulfilled').length, 1);
  assert.equal(results.find(({ status }) => status === 'rejected').reason.code, 'EEXIST');
  assert.equal((await readEvents(journal)).filter(({ event }) => event === 'attempt').length, 1);
});
