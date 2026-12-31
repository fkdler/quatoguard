# Exercise a separate per-home installation with the real Windows task scheduler.
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:TEMP ('qg uninstall ' + [guid]::NewGuid().ToString('N'))
$package = Join-Path $root 'source files'
$testHome = Join-Path $root 'codex home'
$setup = Join-Path $package 'scripts\setup-windows.ps1'
$hooks = Join-Path $testHome 'hooks.json'
$registration = Join-Path $testHome 'quota-guard\task.json'
$original = '{"description":"keep","hooks":{"Stop":[{"hooks":[{"type":"command","command":"other"}]}]}}'
$before = $env:CODEX_HOME
function Install-TestGuard {
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $setup -CodexHome $testHome
    if ($LASTEXITCODE) { throw 'Setup failed' }
}
function Assert-Removed {
    $config = Get-Content -LiteralPath $hooks -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($config.description -ne 'keep' -or $config.hooks.Stop.Count -ne 1 -or
        $config.hooks.Stop[0].hooks[0].command -ne 'other' -or $config.hooks.UserPromptSubmit) {
        throw 'Hook cleanup failed'
    }
    if ((Test-Path -LiteralPath $registration) -or (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue) -or
        (Test-Path -LiteralPath $installed)) { throw 'Installation files or task remained' }
}
try {
    New-Item -ItemType Directory -Path $package | Out-Null
    foreach ($item in 'scripts', 'src', 'Uninstall.cmd') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot "..\$item") -Destination $package -Recurse
    }
    New-Item -ItemType Directory -Path (Join-Path $testHome 'quota-guard') | Out-Null
    New-Item -ItemType File -Path (Join-Path $testHome 'quota-guard\paused') | Out-Null
    [IO.File]::WriteAllText($hooks, $original)
    Install-TestGuard
    $taskName = (Get-Content -LiteralPath $registration -Raw | ConvertFrom-Json).taskName
    $task = Get-ScheduledTask -TaskName $taskName
    $installed = Split-Path -Parent $task.Actions[0].Execute
    if ($task.Actions[0].Arguments.Contains($package)) { throw 'Task points to the source' }
    # Recreate the old source-bound installation and delete the old CLI before cleanup.
    $installedEntry = Join-Path $installed 'src\cli.mjs'
    $oldEntry = Join-Path $root 'deleted package\src\cli.mjs'
    Copy-Item -LiteralPath $package -Destination (Join-Path $root 'deleted package') -Recurse
    & node $installedEntry uninstall-hooks $testHome
    if ($LASTEXITCODE) { throw 'Could not prepare old hooks' }
    & node $oldEntry install-hooks $testHome
    if ($LASTEXITCODE) { throw 'Could not install old hooks' }
    $legacy = New-ScheduledTaskAction -Execute $task.Actions[0].Execute -Argument ($task.Actions[0].Arguments.Replace($installedEntry, $oldEntry))
    Set-ScheduledTask -TaskName $taskName -Action $legacy | Out-Null
    Remove-Item -LiteralPath (Join-Path $root 'deleted package') -Recurse -Force
    $env:CODEX_HOME = $testHome
    & cmd.exe /d /c "`"$(Join-Path $package 'Uninstall.cmd')`""
    if ($LASTEXITCODE) { throw 'Workspace uninstall failed' }
    Assert-Removed
    Install-TestGuard
    Install-TestGuard
    Remove-Item -LiteralPath $package -Recurse -Force
    $config = Get-Content -LiteralPath $hooks -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($config.hooks.Stop.Count -ne 2 -or $config.hooks.Stop[1].hooks[0].command.Contains($package)) {
        throw 'Unexpected installed hook'
    }
    & node (Join-Path $installed 'src\cli.mjs') status $testHome | Out-Null
    if ($LASTEXITCODE) { throw 'Installed CLI failed after source removal' }
    $env:CODEX_HOME = Join-Path $root 'different home'
    $shortcut = Join-Path $installed 'Uninstall Quota Guard.lnk'
    $process = Start-Process -FilePath $shortcut -PassThru -Wait -WindowStyle Hidden
    if ($process.ExitCode -ne 0) { throw 'Installed uninstall failed' }
    Assert-Removed
    'Workspace uninstall, update, source removal and installed uninstall passed.'
} finally {
    $env:CODEX_HOME = $before
    if (Test-Path -LiteralPath $registration) {
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot '..\scripts\setup-windows.ps1') -Uninstall -CodexHome $testHome
    }
    if ((Split-Path -Parent $root) -eq $env:TEMP.TrimEnd('\') -and (Split-Path -Leaf $root) -match '^qg uninstall [a-f0-9]{32}$') {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
