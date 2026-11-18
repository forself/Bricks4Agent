import assert from 'node:assert/strict';
import test from 'node:test';
import { requirePassingTestRun } from '../run-dotnet-tests.mjs';

const report = (attributes, outcome = 'Completed') =>
  `<TestRun><ResultSummary outcome="${outcome}"><Counters ${attributes} /></ResultSummary></TestRun>`;

test('accepts actual passing tests, including a suite with skipped cases', () => {
  assert.equal(requirePassingTestRun(report('total="12" executed="10" passed="10" failed="0" notExecuted="2"')).passed, 10);
});

test('rejects the successful-exit, zero-test report produced by WDAC discovery failures', () => {
  assert.throws(() => requirePassingTestRun(report('total="0" executed="0" passed="0" failed="0"')), /No tests executed/);
  assert.throws(() => requirePassingTestRun(report('total="12" executed="0" passed="0" failed="0"')), /No tests executed/);
});

test('rejects failures, aborted runs and infrastructure errors even with passing cases', () => {
  for (const xml of [
    report('total="2" executed="2" passed="1" failed="1"', 'Failed'),
    report('total="2" executed="1" passed="1" failed="0"', 'Aborted'),
    report('total="1" executed="1" passed="1" failed="0" error="1"'),
    report('total="1" executed="2" passed="2" failed="0"'),
  ]) assert.throws(() => requirePassingTestRun(xml), /did not pass/);
});

test('rejects missing or malformed evidence', () => {
  assert.throws(() => requirePassingTestRun('<TestRun/>'), /Missing/);
  assert.throws(() => requirePassingTestRun(report('total="1" passed="1" failed="0"')), /Invalid/);
});
