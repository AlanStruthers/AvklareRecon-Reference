import { checkCapacity, checkFreshHead, openAccount, openFee, openingGeneration, pinnedAccount,
  qualifiedHead } from './live-ledger.mjs';
import { fieldType, limits, QualificationRejection, qualificationCode } from './live-rpc.mjs';
import { drops, plan } from './plan.mjs';
import { ledgerReference } from './protocol.mjs';

const feeSettingsId = '4BC50C9B0D8515D3EAAE1E74B29A95804346C491EE1A95BF25E4AAB854A6A651';
const roles = ['A', 'B'];
const modernFeeFields = ['BaseFeeDrops', 'ReserveBaseDrops', 'ReserveIncrementDrops'];
const legacyFeeFields = ['BaseFee', 'ReserveBase', 'ReserveIncrement', 'ReferenceFeeUnits'];
export const readinessAgeMilliseconds = limits.freshHeadSeconds * 1000;

function decodeFeeSettings(node) {
  const modern = modernFeeFields.filter((field) => Object.hasOwn(node, field)).length;
  const legacy = legacyFeeFields.filter((field) => Object.hasOwn(node, field)).length;
  if (modern === modernFeeFields.length && legacy === 0) {
    return modernFeeFields.map((field) => {
      const value = node[field];
      if (typeof value !== 'string' || /[^0-9]/.test(value))
        throw new QualificationRejection('FeeSettingsDropsInvalid');
      return drops(value);
    });
  }
  if (legacy === legacyFeeFields.length && modern === 0) {
    const { BaseFee, ReserveBase, ReserveIncrement, ReferenceFeeUnits } = node;
    if (typeof BaseFee !== 'string' || BaseFee.length < 1 || BaseFee.length > 16 || /[^0-9a-f]/i.test(BaseFee) ||
        ![ReserveBase, ReserveIncrement, ReferenceFeeUnits].every((value) =>
          Number.isInteger(value) && value >= 0 && value <= 0xFFFFFFFF))
      throw new QualificationRejection('FeeSettingsDropsInvalid');
    return [drops(BigInt('0x' + BaseFee).toString()), BigInt(ReserveBase), BigInt(ReserveIncrement)];
  }
  throw new QualificationRejection('FeeSettingsFormatInvalid');
}

async function pinnedFinancialState(rpc, wallets, head) {
  const response = await rpc.read('ledger_entry', { index: feeSettingsId, ledger_hash: head.hash });
  const node = response.node;
  if (response.validated !== true || response.ledger_hash !== head.hash || response.ledger_index !== head.index ||
      response.index !== feeSettingsId || node?.LedgerEntryType !== 'FeeSettings' ||
      (Object.hasOwn(node, 'index') && node.index !== feeSettingsId))
    return rpc.reject('ledger_entry', 'FeeSettingsIdentityConflict', { anchor: ledgerReference(head),
      validated: response.validated === true, hashMatches: response.ledger_hash === head.hash,
      indexMatches: response.ledger_index === head.index, entryIdMatches: response.index === feeSettingsId,
      feeSettingsType: node?.LedgerEntryType === 'FeeSettings' });
  let amounts;
  try { amounts = decodeFeeSettings(node); }
  catch (error) {
    return rpc.reject('ledger_entry', error.code === 'FeeSettingsFormatInvalid' ? error.code : 'FeeSettingsDropsInvalid', {
      anchor: ledgerReference(head),
      fields: [...modernFeeFields, ...legacyFeeFields].map((field) => ({ field, type: fieldType(node[field]) })),
    });
  }
  const [baseFee, base, increment] = amounts;
  if (amounts.some((value) => value === 0n) || baseFee > drops(plan.maxFeeDrops))
    return rpc.reject('ledger_entry', 'FeeSettingsAmountsRefused', {
      baseFeeDrops: String(baseFee), reserveBaseDrops: String(base), reserveIncrementDrops: String(increment),
    });
  const accounts = {};
  for (const role of roles) accounts[role] = await pinnedAccount(rpc, wallets[role], role, head, base, increment);
  return { accounts, baseFeeDrops: String(baseFee), reserveBaseDrops: String(base), reserveIncrementDrops: String(increment) };
}

export async function qualifySnapshot(rpc, wallets, { now, reviewedAnchor, previousHead, expected, sender,
  record, checkApproval, signal }) {
  const { head, checkpoints, lineage: openingLineage } = previousHead
    ? await qualifiedHead(rpc, previousHead, now())
    : await openingGeneration(rpc, now(), reviewedAnchor);
  const openingLedger = { networkId: plan.networkId, anchor: ledgerReference(head) };
  await record('opening-ledger', openingLedger);
  const financial = await pinnedFinancialState(rpc, wallets, head);
  const opening = Object.fromEntries(roles.map((role) => [role, financial.accounts[role].balance]));
  const sequences = Object.fromEntries(roles.map((role) => [role, financial.accounts[role].sequence]));
  await checkCapacity(rpc, financial, expected?.opening ?? opening, expected?.fees ?? [],
    expected?.sequences ?? sequences);
  const snapshot = { ...openingLedger,
    checkpoints: checkpoints?.map(ledgerReference), ...financial };
  await record('financial-snapshot', snapshot);

  const observations = [];
  const started = now();
  let observedAt = started;
  let minimum = head.index + 1;
  const maximum = Math.min(0xFFFFFFFF, head.index + plan.ledgerWindow + 1);
  const observe = async (method, result) => {
    minimum = result.index;
    const currentTime = now();
    if (currentTime < observedAt || currentTime - started > readinessAgeMilliseconds)
      await rpc.reject(null, 'ReadinessWindowExpired', {});
    observedAt = currentTime;
    const observation = { method, ...result, observedUtc: new Date(observedAt).toISOString() };
    await record('readiness-observation', observation);
    observations.push(observation);
  };
  try {
    checkApproval(now());
    for (const role of sender ? [sender] : roles)
      await observe('account_info', await openAccount(rpc, wallets[role], role, financial.accounts[role], minimum, maximum));
    const fee = await openFee(rpc, minimum, maximum);
    await observe('fee', fee);
    const closing = await qualifiedHead(rpc, head, now(), plan.ledgerWindow - openingLineage.length);
    const closingAnchor = ledgerReference(closing.head);
    const lineage = [...openingLineage, ...closing.lineage].map((row) => ({ ...ledgerReference(row), parent: row.parent }));
    await record('readiness-closing-head', { closingAnchor, lineage });
    if (minimum > closing.head.index + 1)
      await rpc.reject(null, 'ReadinessClosingHeadBehind', { closingAnchor, highestOpenIndex: minimum });
    if (closing.head.index !== head.index) {
      const closingFinancial = await pinnedFinancialState(rpc, wallets, closing.head);
      if (JSON.stringify(financial) !== JSON.stringify(closingFinancial))
        await rpc.reject(null, 'ReadinessFinancialStateDrift', { closingAnchor, closingFinancial });
    }
    const finished = now();
    if (finished < observedAt || finished - started > readinessAgeMilliseconds)
      await rpc.reject(null, 'ReadinessWindowExpired', {});
    await checkFreshHead(rpc, closing.head, finished);
    checkApproval(finished);
    if (signal?.aborted) throw new QualificationRejection('RpcInterrupted');
    const feeDrops = drops(fee.feeDrops) > drops(financial.baseFeeDrops) ? fee.feeDrops : financial.baseFeeDrops;
    return { snapshot, head: closing.head, readiness: { status: 'observed', closingAnchor, lineage, observations, feeDrops } };
  } catch (error) {
    return { snapshot, readiness: { status: 'stopped', code: qualificationCode(error), observations } };
  }
}
