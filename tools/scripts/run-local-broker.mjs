import { spawnSync } from 'node:child_process';
import { mkdirSync } from 'node:fs';
import { homedir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../../', import.meta.url));
const broker = path.join(root, 'packages', 'csharp', 'broker');
const executable = process.platform === 'win32' ? 'dotnet.exe' : 'dotnet';
const candidates = [executable, path.join(homedir(), '.dotnet', executable)];
// Resolve the SDK under the repository's global.json. PATH may point to a runtime-only host.
const dotnet = candidates.find(candidate => {
    const result = spawnSync(candidate, ['--version'], { cwd: root, encoding: 'utf8' });
    return result.status === 0 && /^10\./m.test(result.stdout);
});
if (!dotnet) throw new Error('Install the .NET 10 SDK on PATH or under ~/.dotnet.');

const args = process.argv.slice(2);
if (args.some(arg => arg !== '--no-restore')) {
    throw new Error('Usage: npm run broker:local [-- --no-restore]');
}
const build = spawnSync(dotnet, ['build', 'Broker.csproj', '-m:1', '-nr:false', '--tl:off', ...args], {
    cwd: broker, stdio: 'inherit'
});
if (build.error) throw build.error;
if (build.status !== 0) process.exit(build.status ?? 1);

const data = path.join(root, '.run', 'broker-local');
mkdirSync(data, { recursive: true });
console.log('Local preview: temporary session keys, no seeded credentials or worker pool.');
const run = spawnSync(dotnet, [
    'bin/Debug/net10.0/Broker.dll',
    '--urls', 'http://127.0.0.1:5361',
    '--PublicRegistration:Only=false', '--PublicRegistration:Port=0',
    '--RemoteAdmin:Port=0', '--AgentIngress:SocketOnly=false', '--AgentIngress:Url=',
    // Empty values select the Broker's per-process random keys in Development.
    // Keep these and the seed accounts separate from appsettings.Development.json.
    '--Broker:ScopedToken:Secret=',
    '--Broker:Encryption:MasterKeyBase64=',
    '--Broker:Encryption:EcdhPrivateKeyBase64=',
    '--DevelopmentSeed:Enabled=false', '--DashboardSeed:Enabled=false',
    '--RagSeed:Enabled=false',
    '--FunctionPool:Enabled=false',
    '--Database:Path', path.join(data, 'broker.db'),
    '--HighLevelCoordinator:AccessRoot', path.join(data, 'workspaces')
], {
    cwd: broker,
    stdio: 'inherit',
    env: { ...process.env, ASPNETCORE_ENVIRONMENT: 'Development', DOTNET_ENVIRONMENT: 'Development' }
});
if (run.error) throw run.error;
process.exitCode = run.status ?? 1;
