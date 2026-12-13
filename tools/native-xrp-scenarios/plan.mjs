import planData from './plan.json' with { type: 'json' };

export const plan = Object.freeze({
  ...planData,
  steps: Object.freeze(planData.steps.map((step) => Object.freeze({ ...step }))),
});

export function drops(value) {
  if (typeof value !== 'string' || !/^(0|[1-9][0-9]{0,17})$/.test(value))
    throw new Error('InvalidDrops');
  const quantity = BigInt(value);
  if (quantity > 100_000_000_000_000_000n) throw new Error('InvalidDrops');
  return quantity;
}

export function validatePlan(candidate) {
  if (JSON.stringify(candidate) !== JSON.stringify(plan)) throw new Error('UnapprovedPlan');
  return plan;
}

export function expectedBalances(opening, validatedFees) {
  const balances = { A: drops(opening.A), B: drops(opening.B) };
  const snapshots = [];
  if (!Array.isArray(validatedFees) || validatedFees.length > plan.submissionLimit)
    throw new Error('InvalidFees');
  for (let i = 0; i < validatedFees.length; i++) {
    const step = plan.steps[i];
    const entry = validatedFees[i];
    if (entry?.id !== step.id) throw new Error('UnexpectedScenarioId');
    const fee = drops(entry.feeDrops);
    if (fee === 0n || fee > drops(plan.maxFeeDrops)) throw new Error('FeeOutOfBounds');
    const amount = drops(step.amountDrops);
    balances[step.from] -= amount + fee;
    balances[step.to] += amount;
    if (balances[step.from] < 0n) throw new Error('NegativeExpectedBalance');
    snapshots.push({
      id: step.id, period: step.period,
      balances: { A: balances.A.toString(), B: balances.B.toString() },
    });
  }
  return snapshots;
}
