import assert from 'node:assert/strict';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

import { collectMarkdownFiles, validateMarkdownFiles } from '../validate-docs.mjs';

async function withTempRepo(testBody) {
  const rootDir = await mkdtemp(join(tmpdir(), 'bricks-docs-validator-'));

  try {
    await testBody(rootDir);
  } finally {
    await rm(rootDir, { force: true, recursive: true });
  }
}

async function writeText(path, text) {
  await writeFile(path, text, { encoding: 'utf8' });
}

await withTempRepo(async (rootDir) => {
  await writeText(join(rootDir, 'target.md'), '# Target\n');
  await writeText(join(rootDir, 'README.md'), '[Target](target.md)\n');

  const files = await collectMarkdownFiles(rootDir);
  const result = await validateMarkdownFiles({ rootDir, files });

  assert.deepEqual(result.issues, []);
  assert.deepEqual(files.map((file) => file.relativePath), ['README.md', 'target.md']);
});

await withTempRepo(async (rootDir) => {
  await mkdir(join(rootDir, '.claude', 'worktrees'), { recursive: true });
  await mkdir(join(rootDir, '.worktrees', 'old-branch'), { recursive: true });
  await writeText(join(rootDir, 'README.md'), '# Root\n');
  await writeText(join(rootDir, '.claude', 'worktrees', 'README.md'), '[Bad](/d:/Bricks4Agent/README.md)\n');
  await writeText(join(rootDir, '.worktrees', 'old-branch', 'README.md'), '[Bad](/d:/Bricks4Agent/README.md)\n');

  const files = await collectMarkdownFiles(rootDir);
  const result = await validateMarkdownFiles({ rootDir, files });

  assert.deepEqual(result.issues, []);
  assert.deepEqual(files.map((file) => file.relativePath), ['README.md']);
});

await withTempRepo(async (rootDir) => {
  await writeText(join(rootDir, 'README.md'), '[Missing](missing.md)\n');

  const result = await validateMarkdownFiles({ rootDir });

  assert.equal(result.issues.length, 1);
  assert.equal(result.issues[0].code, 'missing-link-target');
});

await withTempRepo(async (rootDir) => {
  await writeText(join(rootDir, 'README.md'), '[Workspace](/d:/Bricks4Agent/docs/README.md)\n');

  const result = await validateMarkdownFiles({ rootDir });

  assert.equal(result.issues.length, 1);
  assert.equal(result.issues[0].code, 'absolute-local-link');
});

await withTempRepo(async (rootDir) => {
  await writeFile(join(rootDir, 'README.md'), Buffer.from([0x23, 0x20, 0xc3, 0x28]));

  const result = await validateMarkdownFiles({ rootDir });

  assert.equal(result.issues.length, 1);
  assert.equal(result.issues[0].code, 'invalid-utf8');
});

await withTempRepo(async (rootDir) => {
  await writeText(join(rootDir, 'README.md'), '# Title\n\nBad char: \uE000\n');

  const result = await validateMarkdownFiles({ rootDir });

  assert.equal(result.issues.length, 1);
  assert.equal(result.issues[0].code, 'suspicious-character');
});

console.log('validate-docs.test.mjs OK');
