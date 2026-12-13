import { checkpointHashes, headerHash, ledgerReference, linkedHead, qualify, validatePaymentMetadata } from './protocol.mjs';
import { drops, expectedBalances, plan } from './plan.mjs';
import { fieldType, limits, QualificationRejection } from './live-rpc.mjs';
import { setTimeout as delay } from 'node:timers/promises';

const secondsFromUnix = 946_684_800;
const roles = ['A', 'B'];
const isHash = (value) => typeof value === 'string' && /^[0-9A-F]{64}$/.test(value);
const index = (value) => Number.isInteger(value) && value >= 2 && value <= 0xFFFFFFFF;
const exactDropNumber = (value) => Number.isSafeInteger(value) && value >= 0;
const safeLedger = (seq, hash) => ({ index: index(seq) ? seq : null, hash: isHash(hash) ? hash : null });

function exactDropString(value) {
  try { return drops(value).toString(); }
  catch { return null; }
}

function reserveField(value) {
  return { type: fieldType(value), exactDrops: exactDropNumber(value) ? String(value) : null };
}

export async function header(rpc, selector) {
  const result = await rpc.read('ledger', { ...selector, transactions: false });
  const ledger = result.ledger;
  const value = {
    validated: result.validated, index: result.ledger_index, hash: result.ledger_hash, parent: ledger?.parent_hash,
    txRoot: ledger?.transaction_hash, accountRoot: ledger?.account_hash, totalDrops: ledger?.total_coins,
    parentCloseTime: ledger?.parent_close_time, closeTime: ledger?.close_time,
    resolution: ledger?.close_time_resolution, flags: ledger?.close_flags,
  };
  const reject = (code) => rpc.reject('ledger', code, {
    requested: safeLedger(selector.ledger_index, selector.ledger_hash),
    returned: safeLedger(value.index, value.hash),
    validated: value.validated === true, closed: ledger?.closed === true,
    ledgerType: fieldType(ledger), indexType: fieldType(value.index), hashType: fieldType(value.hash),
  });
  if (value.validated !== true || ledger?.closed !== true) return reject('LedgerHeaderNotValidatedClosed');
  if (!index(value.index)) return reject('LedgerHeaderIndexInvalid');
  if ((selector.ledger_hash !== undefined && selector.ledger_hash !== value.hash) ||
      (selector.ledger_index !== undefined && selector.ledger_index !== value.index)) return reject('LedgerHeaderSelectorConflict');
  let canonicalHash;
  try { canonicalHash = headerHash(value); }
  catch {
    return rpc.reject('ledger', 'LedgerHeaderFieldsInvalid', {
      returned: safeLedger(value.index, value.hash),
      parentHashValid: isHash(value.parent), transactionRootValid: isHash(value.txRoot),
      accountRootValid: isHash(value.accountRoot), totalDropsValid: exactDropString(value.totalDrops) !== null,
      parentCloseTimeType: fieldType(value.parentCloseTime), closeTimeType: fieldType(value.closeTime),
      resolutionType: fieldType(value.resolution), flagsType: fieldType(value.flags),
    });
  }
  if (value.hash !== canonicalHash) return reject('LedgerHeaderHashConflict');
  return value;
}

export async function qualifiedHead(rpc, previous, now = Date.now(), ledgerWindow = plan.ledgerWindow) {
  const { info } = await rpc.read('server_info');
  const reported = info?.validated_ledger;
  const report = safeLedger(reported?.seq, reported?.hash);
  if (info?.network_id !== plan.networkId)
    return rpc.reject('server_info', 'TestnetNetworkIdentityRefused', {
      expectedNetworkId: plan.networkId, networkIdType: fieldType(info?.network_id),
    });
  if (!index(reported?.seq) || !isHash(reported.hash))
    return rpc.reject('server_info', 'TestnetReportedHeadInvalid', {
      reported: report, indexType: fieldType(reported?.seq), hashType: fieldType(reported?.hash),
    });
  let head, checkpoints;
  const lineage = [];
  if (!previous) {
    checkpoints = [];
    for (const hash of checkpointHashes) checkpoints.push(await header(rpc, { ledger_hash: hash }));
    head = await header(rpc, { ledger_hash: reported.hash });
    try { qualify({ networkId: info.network_id, checkpoints, anchor: head }); }
    catch {
      return rpc.reject(null, 'GenerationUnqualified', {
        checkpoints: checkpoints.map(ledgerReference), anchor: ledgerReference(head),
        checkpointParentMatches: checkpoints[1].parent === checkpoints[0].hash,
        anchorCloseTimePrecedesCheckpoint: head.closeTime < checkpoints[1].closeTime,
      });
    }
  } else {
    if (reported.seq < previous.index || reported.seq > previous.index + ledgerWindow)
      return rpc.reject('server_info', 'HeadRangeRefused', {
        previous: ledgerReference(previous), reported: report, window: ledgerWindow,
      });
    for (let i = previous.index + 1; i <= reported.seq; i++)
      lineage.push(await header(rpc, { ledger_index: i }));
    try { head = lineage.length ? linkedHead(previous, lineage) : previous; }
    catch {
      return rpc.reject(null, 'QualificationLineageConflict', {
        previous: ledgerReference(previous),
        lineage: lineage.map((row, i) => {
          const parent = lineage[i - 1] ?? previous;
          return { ...ledgerReference(row), parentMatches: row.parent === parent.hash,
            parentCloseTimeMatches: row.parentCloseTime === parent.closeTime, closesBeforeParent: row.closeTime < parent.closeTime };
        }),
      });
    }
  }
  if (head.hash !== reported.hash || head.index !== reported.seq)
    return rpc.reject('server_info', 'ReportedHeadConflict', { reported: report, anchor: ledgerReference(head) });
  await checkFreshHead(rpc, head, now);
  return { head, checkpoints, lineage };
}

export async function checkFreshHead(rpc, head, now) {
  const age = now / 1000 - (head.closeTime + secondsFromUnix);
  if (age > limits.freshHeadSeconds || age < -limits.clockSkewSeconds)
    return rpc.reject(null, age > limits.freshHeadSeconds ? 'HeadTooOld' : 'HeadFromFuture', {
      anchor: ledgerReference(head), ageSeconds: Math.trunc(age),
      maxAgeSeconds: limits.freshHeadSeconds, clockSkewSeconds: limits.clockSkewSeconds,
    });
}

function accountData(data, address, reject) {
  if (data?.LedgerEntryType !== 'AccountRoot' || data.Account !== address)
    return reject('AccountIdentityRefused', {
      dataType: fieldType(data), accountRoot: data?.LedgerEntryType === 'AccountRoot', addressMatches: data?.Account === address,
    });
  if (data.Flags !== 0 || data.OwnerCount !== 0)
    return reject('AccountFlagsOrOwnershipRefused', {
      zeroFlags: data.Flags === 0, zeroOwners: data.OwnerCount === 0,
      flagsType: fieldType(data.Flags), ownerCountType: fieldType(data.OwnerCount),
    });
  if (!index(data.Sequence) || data.Sequence > 0xFFFFFFFF - plan.submissionLimit)
    return reject('AccountSequenceRefused', {
      sequenceType: fieldType(data.Sequence), sequence: index(data.Sequence) ? data.Sequence : null,
    });
  const forbiddenFields = ['RegularKey', 'Sponsor', 'SponsorCount', 'SponsoredOwnerCount', 'SponsoringOwnerCount']
    .filter((field) => Object.hasOwn(data, field));
  if (forbiddenFields.length) return reject('AccountControlFieldsRefused', { forbiddenFields });
  const balance = exactDropString(data.Balance);
  if (balance === null) return reject('AccountBalanceInvalid', { balanceType: fieldType(data.Balance) });
  return { balance, sequence: data.Sequence, ownerCount: data.OwnerCount };
}

export async function qualifiedAccounts(rpc, addresses, head, sender) {
  const { state } = await rpc.read('server_state');
  const ledger = state?.validated_ledger;
  const rejectReserve = (code) => rpc.reject('server_state', code, {
    expected: ledgerReference(head),
    returned: { index: index(ledger?.seq) ? ledger.seq : null, hash: isHash(ledger?.hash) ? ledger.hash : null },
    stateType: fieldType(state), validatedLedgerType: fieldType(ledger),
    ledgerIndexType: fieldType(ledger?.seq), ledgerHashType: fieldType(ledger?.hash),
    reserveBase: reserveField(ledger?.reserve_base), reserveIncrement: reserveField(ledger?.reserve_inc),
  });
  if (fieldType(state) !== 'object') return rejectReserve('ReserveStateUnavailable');
  if (fieldType(ledger) !== 'object') return rejectReserve('ReserveValidatedLedgerUnavailable');
  if (!isHash(ledger.hash) || !index(ledger.seq)) return rejectReserve('ReserveLedgerFieldsInvalid');
  if (ledger.hash !== head.hash || ledger.seq !== head.index) return rejectReserve('ReserveLedgerConflict');
  if (!exactDropNumber(ledger.reserve_base)) return rejectReserve('ReserveBaseNotExactDrops');
  if (!exactDropNumber(ledger.reserve_inc)) return rejectReserve('ReserveIncrementNotExactDrops');
  if (ledger.reserve_base === 0) return rejectReserve('ReserveBaseZero');
  if (ledger.reserve_inc === 0) return rejectReserve('ReserveIncrementZero');
  const base = drops(String(ledger.reserve_base));
  const increment = drops(String(ledger.reserve_inc));
  const accounts = {};
  for (const role of roles) {
    accounts[role] = await pinnedAccount(rpc, addresses[role], role, head, base, increment);
    if (sender === undefined || sender === role)
      await openAccount(rpc, addresses[role], role, accounts[role], head.index + 1);
  }
  const { feeDrops } = await openFee(rpc, head.index + 1);
  return { accounts, reserveBaseDrops: base.toString(), reserveIncrementDrops: increment.toString(), feeDrops };
}

export async function pinnedAccount(rpc, account, role, head, base, increment) {
  const rejectPinned = (code, detail) => rpc.reject('account_info', code, { role, view: 'validated', ...detail });
  const observed = await rpc.read('account_info', { account, ledger_hash: head.hash });
  if (observed.validated !== true || observed.ledger_hash !== head.hash || observed.ledger_index !== head.index)
    return rejectPinned('AccountLedgerConflict', {
      expected: ledgerReference(head), returned: safeLedger(observed.ledger_index, observed.ledger_hash),
      validatedType: fieldType(observed.validated), validated: observed.validated === true,
    });
  const data = await accountData(observed.account_data, account, rejectPinned);
  const reserve = base + increment * BigInt(data.ownerCount);
  if (drops(data.balance) < reserve)
    return rejectPinned('AccountBelowReserve', { balanceDrops: data.balance, reserveDrops: reserve.toString() });
  return { ...data, reserve: reserve.toString() };
}

const withinOpenRange = (value, minimum, maximum) => Number.isInteger(value) && value >= minimum && value <= maximum;

export async function openAccount(rpc, account, role, data, expectedOpenIndex, maxOpenIndex = expectedOpenIndex) {
  const rejectOpen = (code, detail) => rpc.reject('account_info', code, { role, view: 'open', ...detail });
  const current = await rpc.read('account_info', { account, ledger_index: 'current', queue: true });
  const open = await accountData(current.account_data, account, rejectOpen);
  if (current.validated !== false || !withinOpenRange(current.ledger_current_index, expectedOpenIndex, maxOpenIndex))
    return rejectOpen('OpenAccountLedgerConflict', {
      expectedIndex: expectedOpenIndex, returnedIndex: safeLedger(current.ledger_current_index).index,
      maxIndex: maxOpenIndex,
      validatedType: fieldType(current.validated), explicitlyOpen: current.validated === false,
      indexType: fieldType(current.ledger_current_index),
    });
  const queue = current.queue_data;
  if (queue?.txn_count !== 0)
    return rejectOpen('OpenAccountQueueCountRefused', {
      queueType: fieldType(queue), countType: fieldType(queue?.txn_count),
      count: exactDropNumber(queue?.txn_count) ? queue.txn_count : null,
    });
  if (queue.auth_change_queued === true)
    return rejectOpen('OpenAccountAuthChangeQueued', {});
  if (queue.transactions?.length)
    return rejectOpen('OpenAccountQueuedTransactions', { transactionsType: fieldType(queue.transactions) });
  if (open.sequence !== data.sequence || open.balance !== data.balance)
    return rejectOpen('OpenAccountStateConflict', {
      expectedSequence: data.sequence, returnedSequence: open.sequence,
      expectedBalanceDrops: data.balance, returnedBalanceDrops: open.balance,
    });
  return { index: current.ledger_current_index, role, queueEmpty: true };
}

export async function openFee(rpc, expectedOpenIndex, maxOpenIndex = expectedOpenIndex) {
  const response = await rpc.read('fee');
  const feeFields = [response.drops?.base_fee, response.drops?.minimum_fee, response.drops?.open_ledger_fee];
  const fees = feeFields.map(exactDropString);
  const rejectFee = (code) => rpc.reject('fee', code, {
    expectedIndex: expectedOpenIndex, returnedIndex: safeLedger(response.ledger_current_index).index,
    maxIndex: maxOpenIndex,
    indexType: fieldType(response.ledger_current_index), feeCapDrops: plan.maxFeeDrops,
    fields: ['baseFee', 'minimumFee', 'openLedgerFee'].map((field, i) => ({
      field, type: fieldType(feeFields[i]), exactDrops: fees[i],
    })),
  });
  if (fees.includes(null)) return rejectFee('FeeDropsInvalid');
  if (!withinOpenRange(response.ledger_current_index, expectedOpenIndex, maxOpenIndex)) return rejectFee('FeeLedgerConflict');
  if (fees.includes('0')) return rejectFee('FeeDropsZero');
  const amounts = fees.map(drops);
  const fee = amounts.reduce((highest, value) => value > highest ? value : highest, 0n);
  if (fee > drops(plan.maxFeeDrops)) return rejectFee('FeeCapExceeded');
  return { index: response.ledger_current_index, feeDrops: fee.toString(),
    baseFeeDrops: fees[0], minimumFeeDrops: fees[1], openLedgerFeeDrops: fees[2] };
}

export async function checkCapacity(rpc, qualification, opening, validatedFees, sequences) {
  const expected = validatedFees.length ? expectedBalances(opening, validatedFees).at(-1).balances : opening;
  for (const role of roles) {
    const observed = qualification.accounts[role];
    if (drops(opening[role]) < drops(plan.openingDrops))
      return rpc.reject(null, 'OpeningBalanceBelowPlan', {
        role, openingDrops: opening[role], requiredDrops: plan.openingDrops,
      });
    if (observed.balance !== expected[role] || observed.sequence !== sequences[role])
      return rpc.reject(null, 'AccountStateDrift', {
        role, expectedSequence: sequences[role], returnedSequence: observed.sequence,
        expectedBalanceDrops: expected[role], returnedBalanceDrops: observed.balance,
      });
  }
  const worst = plan.steps.map((step, i) => validatedFees[i] ?? { id: step.id, feeDrops: plan.maxFeeDrops });
  const future = expectedBalances(opening, worst).slice(validatedFees.length);
  for (const { id, balances } of future) {
    for (const role of roles) {
      const reserveDrops = qualification.accounts[role].reserve;
      if (drops(balances[role]) < drops(reserveDrops))
        return rpc.reject(null, 'PlanWouldBreachReserve', { role, scenarioId: id, projectedDrops: balances[role], reserveDrops });
    }
  }
}

export async function openingGeneration(rpc, now, reviewedAnchor) {
  const generation = await qualifiedHead(rpc, null, now);
  const { head } = generation;
  if (reviewedAnchor && (head.index < reviewedAnchor.index ||
      head.index === reviewedAnchor.index && head.hash !== reviewedAnchor.hash))
    return rpc.reject(null, 'PreflightHeadConflict', {
      reviewed: ledgerReference(reviewedAnchor), returned: ledgerReference(head),
    });
  return generation;
}

async function sampleOpening(rpc, wallets, { head, checkpoints }) {
  const initial = await qualifiedAccounts(rpc, wallets, head);
  const opening = Object.fromEntries(Object.entries(initial.accounts).map(([role, value]) => [role, value.balance]));
  const sequences = Object.fromEntries(Object.entries(initial.accounts).map(([role, value]) => [role, value.sequence]));
  await checkCapacity(rpc, initial, opening, [], sequences);
  return { head, opening, sequences, evidence: { networkId: plan.networkId, anchor: ledgerReference(head),
    checkpoints: checkpoints.map(ledgerReference), ...initial } };
}

export async function qualifyOpening(rpc, wallets, now, reviewedAnchor) {
  return sampleOpening(rpc, wallets, await openingGeneration(rpc, now, reviewedAnchor));
}

const defaultObservationDelays = Array(limits.observationPolls - 1).fill(limits.observationIntervalMilliseconds);

export async function observePayment(rpc, wire, anchor, signal, pause = delay,
  delays = defaultObservationDelays, recordPoll = async () => {}) {
  const maxLedger = wire.fields.LastLedgerSequence;
  for (let poll = 0; poll <= delays.length && rpc.remainingReads() > 0; poll++) {
    if (signal?.aborted) throw new QualificationRejection('ObservationInterrupted');
    const result = await rpc.read('tx', { transaction: wire.id, binary: true,
      min_ledger: anchor.index + 1, max_ledger: maxLedger });
    if (result?.validated === true) {
      if (result.hash !== wire.id || result.tx_blob !== wire.blob ||
          !index(result.ledger_index) || result.ledger_index <= anchor.index || result.ledger_index > maxLedger ||
          !isHash(result.ledger_hash)) throw new QualificationRejection('TransactionEvidenceConflict');
      const chain = [];
      let hash = result.ledger_hash;
      for (let i = result.ledger_index; i > anchor.index; i--) {
        const row = await header(rpc, { ledger_hash: hash });
        if (row.index !== i) throw new QualificationRejection('TransactionLineageConflict');
        chain.unshift(row);
        hash = row.parent;
      }
      let validatedHead, effects;
      try { validatedHead = linkedHead(anchor, chain); }
      catch { throw new QualificationRejection('TransactionLineageConflict'); }
      try { effects = validatePaymentMetadata(result.meta_blob, wire.fields); }
      catch { throw new QualificationRejection('TransactionMetadataConflict'); }
      return { head: validatedHead, ledger: ledgerReference(validatedHead),
        lineage: chain.map((row) => ({ ...ledgerReference(row), parent: row.parent })),
        ...effects };
    }
    if (result && result.validated !== false) throw new QualificationRejection('TransactionEvidenceConflict');
    await recordPoll({ poll: poll + 1, disposition: result === null ? 'not-found' : 'unvalidated' });
    if (poll < delays.length && rpc.remainingReads() > 0) {
      if (rpc.remainingMs() <= delays[poll]) throw new QualificationRejection('RpcTimeBudgetClosed');
      try { await pause(delays[poll], undefined, { signal }); }
      catch (error) {
        if (signal?.aborted) throw new QualificationRejection('ObservationInterrupted');
        throw error;
      }
    }
  }
  throw new QualificationRejection('TransactionUnresolved');
}
