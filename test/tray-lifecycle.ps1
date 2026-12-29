# Exercise the actual tray loop without closing the user's real Codex sessions.
$ErrorActionPreference = 'Stop'
$dir = Join-Path ([IO.Path]::GetTempPath()) ('quota-guard-lifecycle-' + [Guid]::NewGuid().ToString('N'))
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$wpf = Join-Path $framework 'WPF'
$fixture = 'QGClient' + [Guid]::NewGuid().ToString('N').Substring(0, 10) + '.exe'
$binary = Join-Path $dir $fixture
$tray = Join-Path $dir 'TestTray.exe'
$fake = Join-Path $dir 'sample.js'
$pidFile = Join-Path $dir 'worker.pid'
$paused = Join-Path $dir 'quota-guard\paused'
$started = @()

function Start-TrayTest {
    $node = (Get-Command node.exe -CommandType Application).Source
    Start-Process -FilePath $tray -ArgumentList ('"{0}" "{1}" "{2}"' -f $node, $fake, $dir) -PassThru
}

function Assert-Idle {
    $check = Start-TrayTest
    if (!$check.WaitForExit(8000) -or $check.ExitCode -ne 0 -or (Test-Path -LiteralPath $pidFile)) {
        throw 'An idle or paused client started a monitor.'
    }
}

try {
    [IO.Directory]::CreateDirectory((Join-Path $dir 'quota-guard')) | Out-Null
    $source = [IO.File]::ReadAllText((Join-Path $PSScriptRoot '../scripts/QuotaGuardTray.cs'))
    # Only the process-name filter is changed in this isolated test build.
    $source = $source.Replace("Name='codex.exe'", "Name='$fixture'").Replace("Name='codex-app-server.exe'", "Name='$fixture'")
    $testSource = Join-Path $dir 'TestTray.cs'
    [IO.File]::WriteAllText($testSource, $source)
    $sleeper = Join-Path $dir 'Client.cs'
    [IO.File]::WriteAllText($sleeper, 'class Client {static void Main() {System.Threading.Thread.Sleep(45000);}}')
    & $compiler /nologo /target:winexe "/out:$binary" $sleeper
    if ($LASTEXITCODE) { throw 'Test client build failed.' }
    $manifest = Join-Path $PSScriptRoot '../scripts/QuotaGuardTray.manifest'
    $appConfig = Join-Path $PSScriptRoot '../scripts/QuotaGuardTray.exe.config'
    & $compiler /nologo /target:winexe /codepage:65001 "/win32manifest:$manifest" /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Management.dll /reference:System.Web.Extensions.dll "/reference:$framework\System.Xaml.dll" "/reference:$wpf\PresentationFramework.dll" "/reference:$wpf\PresentationCore.dll" "/reference:$wpf\WindowsBase.dll" "/out:$tray" $testSource
    if ($LASTEXITCODE) { throw 'Test tray build failed.' }
    Copy-Item -LiteralPath $appConfig -Destination ($tray + '.config') -Force
    [IO.File]::WriteAllText($fake, @'
const {join} = require('node:path');
const {writeFileSync} = require('node:fs');
const helper = require('node:child_process').spawn(join(process.argv[3], 'FIXTURE'), [], {stdio:'ignore'});
helper.once('spawn', () => writeFileSync(join(process.argv[3], 'worker.pid'), String(process.pid)));
process.stdin.resume();
process.stdin.on('end', () => helper.kill());
'@.Replace('FIXTURE', $fixture))
    Assert-Idle
    $first = Start-Process -FilePath $binary -PassThru
    $started += $first
    Start-Sleep -Milliseconds 150
    [IO.File]::WriteAllText($paused, '')
    Assert-Idle
    $second = Start-Process -FilePath $binary -PassThru
    $started += $second
    $hostProcess = Start-TrayTest
    $started += $hostProcess
    $deadline = (Get-Date).AddSeconds(8)
    while (!(Test-Path -LiteralPath $pidFile)) {
        if ((Get-Date) -gt $deadline) { throw 'A new client failed to start the worker.' }
        Start-Sleep -Milliseconds 100
    }
    $worker = Get-Process -Id ([int][IO.File]::ReadAllText($pidFile))
    $second.Kill()
    Start-Sleep -Seconds 3
    if ($hostProcess.HasExited -or $worker.HasExited) { throw 'Another client was still running.' }
    $first.Kill()
    if (!$hostProcess.WaitForExit(9000) -or $hostProcess.ExitCode -ne 0 -or !$worker.WaitForExit(3000)) {
        throw 'The tray or worker outlived the last external client.'
    }
    'Idle, manual pause, re-open, multiple clients, sampler exclusion and clean shutdown passed.'
} finally {
    foreach ($p in $started) { if (!$p.HasExited) { $p.Kill(); $p.WaitForExit() } }
    $target = [IO.Path]::GetFullPath($dir)
    if ([IO.Path]::GetDirectoryName($target) -eq [IO.Path]::GetTempPath().TrimEnd('\') -and
        [IO.Path]::GetFileName($target) -match '^quota-guard-lifecycle-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $target -Recurse -Force
    }
}
