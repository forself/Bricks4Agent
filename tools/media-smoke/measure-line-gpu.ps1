#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$OutputRoot,
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$ReportDir,
    [string]$FfmpegPath = $env:B4A_MEDIA_FFMPEG,
    [ValidateSet('sailing', 'flight')][string]$Scenario = 'sailing',
    [ValidateRange(1, 86400)][int]$TimeoutSeconds = 1800
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Format-Utc([datetime]$Time) {
    $Time.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", [cultureinfo]::InvariantCulture)
}

function ConvertFrom-GpuRow([string]$Line) {
    $fields = $Line.Trim() -split '\s*,\s*'
    if ($fields.Count -ne 5 -or ($fields[1..4] -notmatch '^[0-9]+$') -or [int]$fields[4] -gt 100) {
        throw 'Invalid GPU counters.'
    }
    $time = [datetime]::ParseExact($fields[0], 'yyyy/MM/dd HH:mm:ss.fff',
        [cultureinfo]::InvariantCulture, [Globalization.DateTimeStyles]::AssumeLocal)
    [pscustomobject]@{
        Utc = $time.ToUniversalTime()
        Total = [int]$fields[1]
        Used = [int]$fields[2]
        Free = [int]$fields[3]
        Util = [int]$fields[4]
    }
}

function Read-GpuSample([int]$WaitMs) {
    # One query per tick avoids relying on redirected -lms output being flushed.
    $query = '-i 0 --query-gpu=timestamp,memory.total,memory.used,memory.free,utilization.gpu --format=csv,noheader,nounits'
    $probe = Start-Process -FilePath $smi -ArgumentList "$query -f ""$scratch""" -WindowStyle Hidden -PassThru
    try {
        # Retain the handle for ExitCode on Windows PowerShell 5.1.
        $null = $probe.Handle
        if (!$probe.WaitForExit($WaitMs)) { throw [TimeoutException]::new() }
        if ($probe.ExitCode -ne 0) { throw 'GPU query failed.' }
        ConvertFrom-GpuRow ([IO.File]::ReadAllText($scratch))
    }
    finally {
        if (!$probe.HasExited) {
            $probe.Kill()
            [void]$probe.WaitForExit(5000)
        }
        $probe.Dispose()
        [IO.File]::Delete($scratch)
    }
}

function Write-Sample($Sample, [string]$Phase) {
    $csv.WriteLine(('{0},{1},{2},{3},{4},{5}' -f (Format-Utc $Sample.Utc), $Phase, $Sample.Total,
        $Sample.Used, $Sample.Free, $Sample.Util))
}

function ConvertTo-SafeEvent([string]$Json) {
    # Rebuild the fixture's event rather than copying the arbitrary detail object.
    $stages = @('test', 'cleanup', 'gpu.before', 'gpu.after', 'media.propose', 'media.generate', 'media.status', 'ollama.chat', 'ollama.review',
        'ollama.ps', 'line.verify', 'line.help', 'line.help.concurrent', 'line.worker.help', 'line.question', 'line.question.confirm', 'video.preview',
        'video.confirm', 'proposal.confirm', 'comfy.queue', 'release', 'ffprobe')
    $states = @('started', 'passed', 'failed', 'removed', 'worker_failed', 'proposed', 'queued', 'running',
        'reviewing', 'completed', 'inference_failed', 'ok', 'resident', 'overlap_verified', 'review_failed',
        'review_inference_failed', 'generation_failed', 'release_check_failed', 'review_rejected',
        'delivery_failed', 'released', 'measured')
    try {
        $event = ConvertFrom-Json -InputObject $Json -ErrorAction Stop
        if ($event.stage -cnotin $stages -or $event.status -cnotin $states) { return }
        $safe = [ordered]@{
            utc_ms = [long]$event.utc_ms
            elapsed_ms = [long]$event.elapsed_ms
            stage = $event.stage
            status = $event.status
            detail = [ordered]@{}
        }
        if ($null -ne $event.detail) {
            foreach ($item in $event.detail.PSObject.Properties) {
                if ($item.Name -cnotin 'http','duration_ms','generation_ms','num_gpu','size_vram','frames',
                    'width','height','seconds','think','published','threshold','subject_pct','scene_pct','action_pct','ordered','phrases') { continue }
                $value = $item.Value
                if ($value -is [int] -or $value -is [long] -or $value -is [double] -or $value -is [bool]) {
                    $safe.detail[$item.Name] = $value
                }
            }
        }
        'B4A_GPU_LIVE ' + (ConvertTo-Json -InputObject $safe -Compress)
    } catch { return }
}

function Get-SafeResults([string]$Text) {
    # Never persist raw test messages, arguments, paths or exception details.
    # ASCII source for Windows PowerShell: VSTest English and Chinese labels.
    $label = 'Passed|Failed|Skipped|\u5df2?(?:\u901a[\u904e\u8fc7]|\u5931[\u6557\u8d25]|[\u7565\u8df3][\u904e\u8fc7])'
    foreach ($line in ($Text -split '\r?\n')) {
        if ($line -cmatch '^\s*B4A_GPU_LIVE (\{.*\})\s*$') {
            ConvertTo-SafeEvent $Matches[1]
            continue
        }
        if ($line -match "^\s*($label)\s+(?:[\w.]+\.)?LineGpuConcurrencyTests\.") {
            $status = switch -Regex ($Matches[1]) {
                'Passed|\u901a' { 'Passed'; break }
                'Failed|\u5931' { 'Failed'; break }
                default { 'Skipped' }
            }
            $duration = ''
            if ($line -match '\[(<?[0-9][0-9.,: msh]{0,24})\]\s*$') { $duration = " [$($Matches[1])]" }
            "$status LineGpuConcurrencyTests$duration"
        }
    }
}

function Initialize-Native {
    if ('LineGpuJob' -as [type]) { return }
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

public static class LineGpuJob {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern bool CreateDirectory(string path, IntPtr security);
    [DllImport("kernel32.dll")]
    static extern SafeFileHandle CreateJobObject(IntPtr security, IntPtr name);
    [DllImport("kernel32.dll")]
    static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref Limits value, int size);
    [DllImport("kernel32.dll")]
    public static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);

    [StructLayout(LayoutKind.Sequential)]
    struct Limits {
        public long ProcessTime, JobTime;
        public uint Flags;
        public UIntPtr MinWorkingSet, MaxWorkingSet;
        public uint ProcessCount;
        public UIntPtr Affinity;
        public uint Priority, Scheduling;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    public static SafeFileHandle Create() {
        var job = CreateJobObject(IntPtr.Zero, IntPtr.Zero);
        var limits = new Limits { Flags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if (job.IsInvalid || !SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf(limits))) {
            job.Dispose();
            throw new InvalidOperationException("Cannot create test job.");
        }
        return job;
    }
}
'@
}

function New-TestProcess {
    # Gate the launcher on stdin so no test descendant can predate job assignment.
    $command = @'
[Console]::WriteLine('ready')
if ([Console]::ReadLine() -ne 'run') { exit 125 }
$ErrorActionPreference = 'Stop'
& (Join-Path $env:USERPROFILE '.dotnet\dotnet.exe') test packages/csharp/tests/integration/Integration.Tests.csproj --no-build --no-restore -c Release --filter FullyQualifiedName~LineGpuConcurrencyTests --logger 'console;verbosity=detailed'
exit $LASTEXITCODE
'@
    $proc = [Diagnostics.Process]::new()
    $info = $proc.StartInfo
    $info.FileName = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
    $info.Arguments = '-NoProfile -NonInteractive -Command "' + $command + '"'
    $info.WorkingDirectory = $repo
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.WindowStyle = 'Hidden'
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.EnvironmentVariables['B4A_GPU_LIVE'] = '1'
    $info.EnvironmentVariables['B4A_GPU_SCENARIO'] = $Scenario.ToLowerInvariant()
    $info.EnvironmentVariables['B4A_GPU_OUTPUT'] = $OutputRoot
    $info.EnvironmentVariables['B4A_MEDIA_FFMPEG'] = $FfmpegPath
    $proc
}

$code = 125
$stage = 'prerequisites'
$csv = $log = $job = $test = $stdout = $stderr = $null
$started = $false
try {
    $repo = [IO.Path]::GetFullPath("$PSScriptRoot\..\..")
    $OutputRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputRoot)
    $ReportDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ReportDir).TrimEnd('\', '/')
    if ([IO.Directory]::Exists($ReportDir) -or [IO.File]::Exists($ReportDir)) {
        $stage = 'ReportDir already exists'
        throw $stage
    }
    if (![IO.Directory]::Exists($OutputRoot)) {
        $stage = 'OutputRoot must be the existing ComfyUI output directory'
        throw $stage
    }
    $stage = 'ffmpeg.exe'
    if (!$FfmpegPath) { $FfmpegPath = (Get-Command ffmpeg.exe -CommandType Application | Select-Object -First 1).Source }
    $FfmpegPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($FfmpegPath)
    if ([IO.Path]::GetFileName($FfmpegPath) -ne 'ffmpeg.exe' -or ![IO.File]::Exists($FfmpegPath)) { throw 'ffmpeg.exe' }
    $stage = 'ffprobe.exe beside ffmpeg.exe'
    if (![IO.File]::Exists([IO.Path]::Combine([IO.Path]::GetDirectoryName($FfmpegPath), 'ffprobe.exe'))) { throw $stage }
    $stage = 'user dotnet.exe'
    if (![IO.File]::Exists("$env:USERPROFILE\.dotnet\dotnet.exe")) { throw $stage }
    $stage = 'nvidia-smi.exe'
    $smi = (Get-Command nvidia-smi.exe -CommandType Application | Select-Object -First 1).Source

    $stage = 'create new ReportDir'
    Initialize-Native
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($ReportDir))
    if (![LineGpuJob]::CreateDirectory($ReportDir, [IntPtr]::Zero)) { throw $stage }
    $scratch = Join-Path $ReportDir 'sample.tmp'
    $csv = [IO.StreamWriter]::new([IO.File]::Open("$ReportDir\gpu.csv", 'CreateNew', 'Write', 'Read'))
    $log = [IO.StreamWriter]::new([IO.File]::Open("$ReportDir\test.log", 'CreateNew', 'Write', 'Read'))
    $csv.AutoFlush = $log.AutoFlush = $true
    $csv.WriteLine('timestamp_utc,phase,total_mib,used_mib,free_mib,gpu_util_pct')

    $stage = 'test launcher'
    $job = [LineGpuJob]::Create()
    $test = New-TestProcess
    $started = $test.Start()
    if (!$started -or ![LineGpuJob]::AssignProcessToJobObject($job, $test.Handle)) { throw $stage }
    $stderr = $test.StandardError.ReadToEndAsync()
    $ready = $test.StandardOutput.ReadLineAsync()
    if (!$ready.Wait(10000) -or $ready.Result -ne 'ready') { throw $stage }
    $stdout = $test.StandardOutput.ReadToEndAsync()

    $stage = 'GPU baseline'
    $baseline = Read-GpuSample 10000
    Write-Sample $baseline 'before'
    $log.WriteLine("baseline_used_mib=$($baseline.Used)")
    $log.WriteLine("scenario=$Scenario")
    $stage = 'test and GPU sampling'
    $samples = $peak = $maxUtil = 0
    $limit = $TimeoutSeconds * 1000
    $start = [datetime]::UtcNow
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $test.StandardInput.WriteLine('run')
    $test.StandardInput.Close()
    $log.WriteLine("start_utc=$(Format-Utc $start)")
    $next = 0
    while (!$test.HasExited -and $watch.ElapsedMilliseconds -lt $limit) {
        $remaining = $limit - $watch.ElapsedMilliseconds
        try {
            $sample = Read-GpuSample ([Math]::Max(1, [Math]::Min(5000, [int]$remaining)))
        }
        catch [TimeoutException] {
            if ($remaining -le 5000) { break }
            throw
        }
        if ($test.HasExited -and $sample.Utc -gt $test.ExitTime.ToUniversalTime()) { break }
        Write-Sample $sample 'test'
        $peak = [Math]::Max($peak, $sample.Used)
        $maxUtil = [Math]::Max($maxUtil, $sample.Util)
        $samples++
        do { $next += 500 } while ($next -lt $watch.ElapsedMilliseconds)
        $wait = [Math]::Min($next, $limit) - $watch.ElapsedMilliseconds
        if ($wait -gt 0) { [void]$test.WaitForExit([int]$wait) }
    }
    if ($test.HasExited) {
        $code = $test.ExitCode
        $log.WriteLine("test_exit_code=$code")
        $end = $test.ExitTime.ToUniversalTime()
    } else {
        $code = 124
        $end = [datetime]::UtcNow
        $log.WriteLine("timeout_seconds=$TimeoutSeconds")
    }
    $job.Dispose()
    $log.WriteLine("end_utc=$(Format-Utc $end)")
    $log.WriteLine("elapsed_ms=$([long]($end - $start).TotalMilliseconds)")
    $log.WriteLine("samples=$samples")
    if ($samples) {
        $log.WriteLine("peak_used_mib=$peak")
        $log.WriteLine("peak_delta_mib=$($peak - $baseline.Used)")
        $log.WriteLine("peak_gpu_util_pct=$maxUtil")
    }
    $stage = 'test output'
    if (!$stdout.Wait(5000) -or !$stderr.Wait(5000)) { throw $stage }
    $results = @(Get-SafeResults ($stdout.Result + [Environment]::NewLine + $stderr.Result))
    foreach ($result in $results) { $log.WriteLine($result) }
    $passed = $results -match '^Passed |^B4A_GPU_LIVE .*"stage":"test","status":"passed"'
    if ($code -eq 0 -and (!$samples -or !$passed)) {
        $stage = 'no measured passing test'
        throw $stage
    }
    $stage = 'final GPU sample'
    Write-Sample (Read-GpuSample 5000) 'after'
}
catch {
    if ($code -eq 0) { $code = 125 }
    if ($log) { $log.WriteLine("error=$stage") }
    [Console]::Error.WriteLine("Line GPU measurement failed: $stage.")
}
finally {
    if ($job) { $job.Dispose() }
    if ($test) {
        if ($started -and !$test.WaitForExit(2000)) { $test.Kill() }
        $test.Dispose()
    }
    if ($csv) { $csv.Dispose() }
    if ($log) {
        $log.WriteLine("exit_code=$code")
        $log.Dispose()
    }
}
exit $code
