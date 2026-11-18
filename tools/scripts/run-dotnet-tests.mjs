import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

// VSTest can exit 0 when WDAC prevents discovery. A successful process alone
// is not evidence that tests ran; require a completed, nonempty TRX result.
export function requirePassingTestRun(xml) {
  const summary = xml.match(/<ResultSummary\b[^>]*\boutcome="([^"]+)"/);
  const countersTag = xml.match(/<Counters\b([^>]*)\/?\s*>/);
  if (!summary || !countersTag) throw new Error('Missing TRX test summary.');
  const counters = Object.fromEntries(
    [...countersTag[1].matchAll(/(\w+)="(\d+)"/g)].map(([, name, value]) => [name, Number(value)]),
  );
  for (const name of ['total', 'executed', 'passed', 'failed']) {
    if (!Number.isSafeInteger(counters[name])) throw new Error(`Invalid TRX counter: ${name}.`);
  }
  if (counters.total === 0 || counters.executed === 0) {
    throw new Error('No tests executed. Check test discovery and WDAC/App Control diagnostics.');
  }
  if (!['Passed', 'Completed'].includes(summary[1]) || counters.failed !== 0 ||
      counters.passed !== counters.executed || counters.executed > counters.total ||
      ['error', 'timeout', 'aborted', 'passedButRunAborted', 'notRunnable', 'disconnected']
        .some(name => (counters[name] ?? 0) > 0)) {
    throw new Error(`Test run did not pass: outcome=${summary[1]}, executed=${counters.executed}, passed=${counters.passed}, failed=${counters.failed}.`);
  }
  return counters;
}

function main(args) {
  const [project, ...options] = args;
  if (!project?.endsWith('.csproj') ||
      (options.length !== 0 && (options.length !== 2 || options[0] !== '--configuration' || !['Debug', 'Release'].includes(options[1])))) {
    throw new Error('Usage: node tools/scripts/run-dotnet-tests.mjs <project.csproj> [--configuration Debug|Release]. Build and sign first.');
  }
  const results = fs.mkdtempSync(path.join(os.tmpdir(), 'bricks-dotnet-test-results-'));
  try {
    const run = spawnSync('dotnet', [
      'test', project, '--configuration', options[1] ?? 'Debug', '--no-build', '--no-restore',
      '--logger', 'trx;LogFileName=results.trx', '--results-directory', results,
    ], { stdio: 'inherit' });
    const report = path.join(results, 'results.trx');
    // Retain both failed and successful runs when a test report is requested.
    // Copy before inspecting the exit code so a failure cannot discard evidence.
    if (process.env.B4A_DOTNET_EVIDENCE_DIR && fs.existsSync(report)) {
      fs.mkdirSync(process.env.B4A_DOTNET_EVIDENCE_DIR, { recursive: true });
      const retained = path.join(process.env.B4A_DOTNET_EVIDENCE_DIR,
        `${path.basename(project, '.csproj')}-${path.basename(results)}.trx`);
      fs.copyFileSync(report, retained);
      console.log(`Retained test evidence: ${retained}`);
    }
    if (run.error) throw run.error;
    if (run.status !== 0) throw new Error(`dotnet test failed (${run.status ?? run.signal}).`);
    if (!fs.existsSync(report)) throw new Error('dotnet test produced no TRX report.');
    const counts = requirePassingTestRun(fs.readFileSync(report, 'utf8'));
    console.log(`Verified ${counts.passed} passing tests in ${project}.`);
  } finally {
    // Only this invocation's unique result directory is removed.
    fs.rmSync(results, { recursive: true, force: true });
  }
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  try { main(process.argv.slice(2)); }
  catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}
