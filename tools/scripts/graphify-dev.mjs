import fs from 'node:fs';
import path from 'node:path';
import process from 'node:process';
import { spawnSync } from 'node:child_process';

const repoRoot = path.resolve(import.meta.dirname, '..', '..');
const venvDir = path.join(repoRoot, '.run', 'graphify-venv');
const graphOut = path.join('.run', 'graphify', 'bricks4agent-code', 'graphify-out');
const graphPath = path.join(repoRoot, graphOut, 'graph.json');
const graphifyVersion = '0.9.4';
const isWindows = process.platform === 'win32';
const pythonExe = isWindows
  ? path.join(venvDir, 'Scripts', 'python.exe')
  : path.join(venvDir, 'bin', 'python');
const graphifyExe = isWindows
  ? path.join(venvDir, 'Scripts', 'graphify.exe')
  : path.join(venvDir, 'bin', 'graphify');

function printHelp() {
  console.log(`Bricks4Agent Graphify developer helper

Usage:
  node tools/scripts/graphify-dev.mjs bootstrap
  node tools/scripts/graphify-dev.mjs update
  node tools/scripts/graphify-dev.mjs explain <symbol>
  node tools/scripts/graphify-dev.mjs query <question>
  node tools/scripts/graphify-dev.mjs path <from-symbol> <to-symbol>
  node tools/scripts/graphify-dev.mjs doctor

Output:
  ${graphOut}/graph.json

Rules:
  - uses workspace-local .run/graphify-venv
  - uses graphify update --no-cluster only
  - does not install hooks
  - does not create broker or worker capabilities
`);
}

function run(command, args, options = {}) {
  const result = spawnSync(command, args, {
    cwd: repoRoot,
    stdio: 'inherit',
    shell: false,
    env: {
      ...process.env,
      ...options.env
    }
  });

  if (result.error) {
    console.error(result.error.message);
    process.exit(1);
  }

  if (result.status !== 0) {
    process.exit(result.status ?? 1);
  }
}

function ensureGraphifyInstalled() {
  if (!fs.existsSync(graphifyExe)) {
    console.error(`Graphify is not installed at ${path.relative(repoRoot, graphifyExe)}.`);
    console.error('Run: npm run graphify:bootstrap');
    process.exit(1);
  }
}

function ensureGraphExists() {
  if (!fs.existsSync(graphPath)) {
    console.error(`Graph file not found: ${path.relative(repoRoot, graphPath)}`);
    console.error('Run: npm run graphify:update');
    process.exit(1);
  }
}

function bootstrap() {
  fs.mkdirSync(path.join(repoRoot, '.run'), { recursive: true });

  if (!fs.existsSync(pythonExe)) {
    run('python', ['-m', 'venv', path.relative(repoRoot, venvDir)]);
  }

  run(pythonExe, ['-m', 'pip', 'install', `graphifyy==${graphifyVersion}`]);
}

function update() {
  ensureGraphifyInstalled();
  run(graphifyExe, ['update', '.', '--no-cluster'], {
    env: {
      GRAPHIFY_OUT: graphOut
    }
  });
}

function explain(args) {
  ensureGraphifyInstalled();
  ensureGraphExists();
  const symbol = args.join(' ').trim();
  if (!symbol) {
    console.error('Usage: npm run graphify:explain -- <symbol>');
    process.exit(2);
  }
  run(graphifyExe, ['explain', symbol, '--graph', graphPath]);
}

function query(args) {
  ensureGraphifyInstalled();
  ensureGraphExists();
  const question = args.join(' ').trim();
  if (!question) {
    console.error('Usage: npm run graphify:query -- <question>');
    process.exit(2);
  }
  run(graphifyExe, ['query', question, '--graph', graphPath, '--budget', '1500']);
}

function pathQuery(args) {
  ensureGraphifyInstalled();
  ensureGraphExists();
  if (args.length < 2) {
    console.error('Usage: npm run graphify:path -- <from-symbol> <to-symbol>');
    process.exit(2);
  }
  run(graphifyExe, ['path', args[0], args[1], '--graph', graphPath]);
}

function doctor() {
  console.log(`Graphify venv: ${path.relative(repoRoot, venvDir)}`);
  console.log(`Graphify CLI: ${fs.existsSync(graphifyExe) ? path.relative(repoRoot, graphifyExe) : 'missing'}`);
  console.log(`Graph output: ${graphOut}`);
  console.log(`Graph JSON: ${fs.existsSync(graphPath) ? `${path.relative(repoRoot, graphPath)} (${fs.statSync(graphPath).size} bytes)` : 'missing'}`);
}

const [command, ...args] = process.argv.slice(2);

switch (command) {
  case 'bootstrap':
    bootstrap();
    break;
  case 'update':
    update();
    break;
  case 'explain':
    explain(args);
    break;
  case 'query':
    query(args);
    break;
  case 'path':
    pathQuery(args);
    break;
  case 'doctor':
    doctor();
    break;
  case undefined:
  case 'help':
  case '--help':
  case '-h':
    printHelp();
    break;
  default:
    console.error(`Unknown graphify-dev command: ${command}`);
    printHelp();
    process.exit(2);
}
