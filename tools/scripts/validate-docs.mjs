import { readdir, readFile, stat } from 'node:fs/promises';
import { TextDecoder } from 'node:util';
import { dirname, join, relative, resolve, sep } from 'node:path';
import { fileURLToPath } from 'node:url';

const DEFAULT_EXCLUDED_DIRS = new Set([
  '.claude',
  '.git',
  '.run',
  '.worktrees',
  'bin',
  'node_modules',
  'obj',
  'test-results',
]);

const MARKDOWN_LINK_PATTERN = /!?\[[^\]\r\n]*\]\(([^)\r\n]*)\)/g;
const SCHEME_PATTERN = /^[a-z][a-z0-9+.-]*:/i;
const WINDOWS_ABSOLUTE_PATTERN = /^(?:\/[a-z]:[\\/]|[a-z]:[\\/]|\\\\)/i;
const WORKSPACE_PATH_PATTERN = /(?:\/[a-z]:\/Bricks4Agent|[a-z]:[\\/]Bricks4Agent)/gi;
const EMPTY_LINK_PATTERN = /\]\(\s*\)/g;

function toPosixPath(path) {
  return path.split(sep).join('/');
}

function normalizeFile(rootDir, file) {
  if (typeof file === 'string') {
    const absolutePath = resolve(rootDir, file);
    return {
      absolutePath,
      relativePath: toPosixPath(relative(rootDir, absolutePath)),
    };
  }

  const absolutePath = resolve(file.absolutePath ?? join(rootDir, file.relativePath));
  return {
    absolutePath,
    relativePath: file.relativePath ?? toPosixPath(relative(rootDir, absolutePath)),
  };
}

function lineAndColumn(text, offset) {
  let line = 1;
  let column = 1;

  for (let index = 0; index < offset; index += 1) {
    if (text[index] === '\n') {
      line += 1;
      column = 1;
    } else {
      column += 1;
    }
  }

  return { line, column };
}

function makeIssue(code, file, text, offset, message, target) {
  const location = lineAndColumn(text, offset);
  return {
    code,
    file: file.relativePath,
    line: location.line,
    column: location.column,
    message,
    target,
  };
}

function parseMarkdownTarget(rawTarget) {
  const trimmed = rawTarget.trim();

  if (trimmed.length === 0) {
    return '';
  }

  if (trimmed.startsWith('<')) {
    const closeIndex = trimmed.indexOf('>');
    if (closeIndex >= 0) {
      return trimmed.slice(1, closeIndex).trim();
    }
  }

  return trimmed.split(/\s+/)[0];
}

function stripAnchor(target) {
  const hashIndex = target.indexOf('#');
  if (hashIndex < 0) {
    return target;
  }

  return target.slice(0, hashIndex);
}

function hasExternalScheme(target) {
  return SCHEME_PATTERN.test(target);
}

function hasWindowsAbsolutePath(target) {
  return WINDOWS_ABSOLUTE_PATTERN.test(target);
}

async function exists(path) {
  try {
    await stat(path);
    return true;
  } catch (error) {
    if (error?.code === 'ENOENT' || error?.code === 'ENOTDIR') {
      return false;
    }

    throw error;
  }
}

function isSuspiciousCodePoint(codePoint) {
  if (codePoint === 0xfffd) {
    return true;
  }

  if (codePoint >= 0xe000 && codePoint <= 0xf8ff) {
    return true;
  }

  if (codePoint < 0x20 && codePoint !== 0x09 && codePoint !== 0x0a && codePoint !== 0x0d) {
    return true;
  }

  return codePoint >= 0x7f && codePoint <= 0x9f;
}

function isInsideAnySpan(offset, spans) {
  return spans.some((span) => offset >= span.start && offset < span.end);
}

async function validateFile(rootDir, file) {
  const issues = [];
  const buffer = await readFile(file.absolutePath);
  let text;

  try {
    text = new TextDecoder('utf-8', { fatal: true }).decode(buffer);
  } catch {
    return [
      {
        code: 'invalid-utf8',
        file: file.relativePath,
        line: 1,
        column: 1,
        message: 'File is not valid UTF-8.',
      },
    ];
  }

  for (let index = 0; index < text.length; index += 1) {
    const codePoint = text.codePointAt(index);

    if (isSuspiciousCodePoint(codePoint)) {
      issues.push(makeIssue(
        'suspicious-character',
        file,
        text,
        index,
        `Unexpected character U+${codePoint.toString(16).toUpperCase().padStart(4, '0')}.`,
      ));
    }

    if (codePoint > 0xffff) {
      index += 1;
    }
  }

  const localAbsoluteLinkSpans = [];

  for (const match of text.matchAll(MARKDOWN_LINK_PATTERN)) {
    const rawTarget = match[1];
    const target = parseMarkdownTarget(rawTarget);
    const linkStart = match.index ?? 0;
    const linkEnd = linkStart + match[0].length;

    if (target.length === 0) {
      issues.push(makeIssue('empty-link-target', file, text, linkStart, 'Markdown link target is empty.'));
      continue;
    }

    if (hasWindowsAbsolutePath(target)) {
      localAbsoluteLinkSpans.push({ start: linkStart, end: linkEnd });
      issues.push(makeIssue(
        'absolute-local-link',
        file,
        text,
        linkStart,
        'Markdown link target uses a machine-local absolute path.',
        target,
      ));
      continue;
    }

    if (target.startsWith('#') || hasExternalScheme(target)) {
      continue;
    }

    const targetPath = stripAnchor(target);
    if (targetPath.length === 0) {
      continue;
    }

    const absoluteTarget = resolve(dirname(file.absolutePath), targetPath.replaceAll('/', sep));
    if (!(await exists(absoluteTarget))) {
      issues.push(makeIssue(
        'missing-link-target',
        file,
        text,
        linkStart,
        'Markdown link target does not exist.',
        target,
      ));
    }
  }

  for (const match of text.matchAll(EMPTY_LINK_PATTERN)) {
    issues.push(makeIssue('empty-link-target', file, text, match.index ?? 0, 'Markdown link target is empty.'));
  }

  for (const match of text.matchAll(WORKSPACE_PATH_PATTERN)) {
    const offset = match.index ?? 0;
    if (isInsideAnySpan(offset, localAbsoluteLinkSpans)) {
      continue;
    }

    issues.push(makeIssue(
      'workspace-path-residue',
      file,
      text,
      offset,
      'Document still contains a hard-coded Bricks4Agent workspace path.',
      match[0],
    ));
  }

  return issues;
}

export async function collectMarkdownFiles(rootDir, options = {}) {
  const resolvedRoot = resolve(rootDir);
  const excludedDirs = options.excludeDirs ?? DEFAULT_EXCLUDED_DIRS;
  const files = [];

  async function walk(dir) {
    const entries = await readdir(dir, { withFileTypes: true });
    entries.sort((left, right) => left.name.localeCompare(right.name));

    for (const entry of entries) {
      const absolutePath = join(dir, entry.name);

      if (entry.isDirectory()) {
        if (!excludedDirs.has(entry.name)) {
          await walk(absolutePath);
        }
        continue;
      }

      if (entry.isFile() && entry.name.toLowerCase().endsWith('.md')) {
        files.push({
          absolutePath,
          relativePath: toPosixPath(relative(resolvedRoot, absolutePath)),
        });
      }
    }
  }

  await walk(resolvedRoot);
  return files;
}

export async function validateMarkdownFiles(options = {}) {
  const rootDir = resolve(options.rootDir ?? process.cwd());
  const files = (options.files ?? await collectMarkdownFiles(rootDir))
    .map((file) => normalizeFile(rootDir, file))
    .sort((left, right) => left.relativePath.localeCompare(right.relativePath));
  const issues = [];

  for (const file of files) {
    issues.push(...await validateFile(rootDir, file));
  }

  issues.sort((left, right) => (
    left.file.localeCompare(right.file)
    || left.line - right.line
    || left.column - right.column
    || left.code.localeCompare(right.code)
  ));

  return { rootDir, files, issues };
}

function formatIssue(issue) {
  const target = issue.target ? ` (${issue.target})` : '';
  return `${issue.file}:${issue.line}:${issue.column} ${issue.code}: ${issue.message}${target}`;
}

async function main() {
  const rootDir = resolve(process.argv[2] ?? process.cwd());
  const result = await validateMarkdownFiles({ rootDir });

  if (result.issues.length > 0) {
    console.error(`validate-docs found ${result.issues.length} issue(s) in ${result.files.length} Markdown file(s).`);
    for (const issue of result.issues) {
      console.error(`- ${formatIssue(issue)}`);
    }
    process.exitCode = 1;
    return;
  }

  console.log(`validate-docs OK (${result.files.length} Markdown file(s))`);
}

const currentFile = fileURLToPath(import.meta.url);
if (process.argv[1] && resolve(process.argv[1]) === currentFile) {
  await main();
}
