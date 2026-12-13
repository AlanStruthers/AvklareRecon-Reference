import { plan } from './plan.mjs';

const [command, confirmation, directory, mode = 'success', ...extra] = process.argv.slice(2);
if (command === 'plan' && confirmation === undefined) {
  console.log(JSON.stringify({ disposition: 'proposal-only', approval: 'separate-019b-approval-required', ...plan }, null, 2));
} else if (command === 'simulate' && confirmation === '--confirm-offline' && directory && extra.length === 0) {
  try {
    const { simulate, journalName } = await import('./simulation.mjs');
    const result = await simulate({ authorized: true, directory, mode });
    console.log(JSON.stringify({ journal: journalName, ...result }, null, 2));
    process.exitCode = result.status === 'completed-offline' ? 0 : 3;
  } catch {
    console.error('Offline run refused. Check dependencies, mode and the fresh absolute evidence directory. Preserve any existing journal.');
    process.exitCode = 2;
  }
} else {
  console.error('Use plan, or simulate --confirm-offline <absolute-evidence-directory> [mock-mode]. Live execution is unavailable.');
  process.exitCode = 2;
}
