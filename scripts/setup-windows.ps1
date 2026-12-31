param(
    [switch]$Uninstall,
    [string]$CodexHome = $(if ($env:CODEX_HOME) { $env:CODEX_HOME } else { Join-Path $env:USERPROFILE '.codex' })
)

$ErrorActionPreference = 'Stop'
$CodexHome = [IO.Path]::GetFullPath($CodexHome)
$node = (Get-Command node.exe -CommandType Application | Select-Object -First 1).Source
& $node -e "process.exit(Number(process.versions.node.split('.')[0]) >= 22 ? 0 : 1)"
if ($LASTEXITCODE -ne 0) { throw 'Quota Guard requires Node.js 22 or later.' }
$sourceDir = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\src'))
$user = [Security.Principal.WindowsIdentity]::GetCurrent()
$identity = $user.User.Value + "`n" + $CodexHome.ToUpperInvariant()
$sha = [Security.Cryptography.SHA256]::Create()
try {
    $hash = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($identity))).Replace('-', '').Substring(0, 16)
} finally {
    $sha.Dispose()
}
$taskName = "Codex Quota Guard $hash"
$registration = Join-Path $CodexHome 'quota-guard\task.json'
$trayDir = Join-Path $env:LOCALAPPDATA "Codex Quota Guard\$hash"
$tray = Join-Path $trayDir 'QuotaGuard.Tray.exe'
$trayConfig = $tray + '.config'
$runtime = Join-Path $trayDir 'src'
$entry = Join-Path $runtime 'cli.mjs'
$scripts = Join-Path $trayDir 'scripts'
$uninstaller = Join-Path $trayDir 'Uninstall Quota Guard.lnk'
$modules = @('app-server.mjs', 'cli.mjs', 'codex.mjs', 'configure.mjs', 'hooks.mjs', 'monitor.mjs', 'quota.mjs', 'storage.mjs')
$existing = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue

# Legacy tasks still record the old Node and CLI paths even after the ZIP was deleted.
# Use them only to reconstruct the exact pair of hook strings, never to execute old code.
$previous = @()
if ($existing -and $existing.Actions.Count -eq 1 -and $existing.Actions[0].Execute -eq $tray -and
    $existing.Actions[0].Arguments -match '^"([^"]+)" "([^"]+)" "([^"]+)"$') {
    $previous = @($Matches[1], $Matches[2])
}

function Stop-GuardTask {
    if ($existing -and $existing.State -eq 'Running') {
        Stop-ScheduledTask -InputObject $existing
        $deadline = (Get-Date).AddSeconds(10)
        while ((Get-ScheduledTask -TaskName $taskName).State -eq 'Running') {
            if ((Get-Date) -gt $deadline) { throw 'Timed out stopping Quota Guard.' }
            Start-Sleep -Milliseconds 250
        }
    }
}

if ($Uninstall) {
    $cleanup = Join-Path $sourceDir 'cli.mjs'
    & $node $cleanup uninstall-hooks $CodexHome @previous
    if ($LASTEXITCODE -ne 0) { throw 'Could not remove Quota Guard hooks.' }
    if (Test-Path -LiteralPath $registration) { Remove-Item -LiteralPath $registration }
    if ($existing) {
        Stop-GuardTask
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false
    }
    foreach ($file in @($tray, $trayConfig, $uninstaller,
        (Join-Path $scripts 'setup-windows.ps1')) + @($modules | ForEach-Object { Join-Path $runtime $_ })) {
        if (Test-Path -LiteralPath $file -PathType Leaf) { Remove-Item -LiteralPath $file -Force }
    }
    foreach ($folder in @($runtime, $scripts, $trayDir)) {
        if ((Test-Path -LiteralPath $folder -PathType Container) -and !(Get-ChildItem -LiteralPath $folder -Force)) {
            [IO.Directory]::Delete($folder)
        }
    }
    Write-Output 'Quota Guard uninstalled. Settings and recovery records were preserved.'
    return
}

# Compile the GUI host before interrupting any running instance.
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$wpf = Join-Path $framework 'WPF'
$source = Join-Path $PSScriptRoot 'QuotaGuardTray.cs'
$manifest = Join-Path $PSScriptRoot 'QuotaGuardTray.manifest'
$appConfig = Join-Path $PSScriptRoot 'QuotaGuardTray.exe.config'
[IO.Directory]::CreateDirectory($trayDir) | Out-Null
$build = Join-Path $trayDir ('QuotaGuard.' + [Guid]::NewGuid().ToString('N') + '.exe')
& $compiler /nologo /target:winexe /optimize+ /codepage:65001 "/win32manifest:$manifest" /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Management.dll /reference:System.Web.Extensions.dll "/reference:$framework\System.Xaml.dll" "/reference:$wpf\PresentationFramework.dll" "/reference:$wpf\PresentationCore.dll" "/reference:$wpf\WindowsBase.dll" "/out:$build" $source
if ($LASTEXITCODE -ne 0) { throw 'Could not build the Windows tray application.' }

# Double trailing backslashes before a closing quote in a Windows argument.
$arguments = '"{0}" "{1}" "{2}"' -f $node, $entry, ($CodexHome -replace '(\\+)$', '$1$1')
$action = New-ScheduledTaskAction -Execute $tray -Argument $arguments
$logon = New-ScheduledTaskTrigger -AtLogOn -User $user.Name
# Cover clients opened without a prompt or a trusted hook. The host exits before
# launching Node or sampling when there is no local Codex client.
$check = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 1)
$principal = New-ScheduledTaskPrincipal -UserId $user.Name -LogonType Interactive -RunLevel Limited
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero)

foreach ($module in $modules) {
    if (!(Test-Path -LiteralPath (Join-Path $sourceDir $module) -PathType Leaf)) { throw "Missing module: $module" }
}
[IO.Directory]::CreateDirectory($runtime) | Out-Null
[IO.Directory]::CreateDirectory($scripts) | Out-Null
foreach ($module in $modules) {
    Copy-Item -LiteralPath (Join-Path $sourceDir $module) -Destination $runtime -Force
}
Copy-Item -LiteralPath $PSCommandPath -Destination $scripts -Force
$shortcut = (New-Object -ComObject WScript.Shell).CreateShortcut($uninstaller)
$shortcut.TargetPath = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
$shortcut.WorkingDirectory = $env:WINDIR
$shortcut.Arguments = '-NoProfile -ExecutionPolicy Bypass -File "{0}" -Uninstall -CodexHome "{1}"' -f (Join-Path $scripts 'setup-windows.ps1'), ($CodexHome -replace '(\\+)$', '$1$1')
$shortcut.Save()
& $node $entry install-hooks $CodexHome @previous
if ($LASTEXITCODE -ne 0) { throw 'Could not configure Quota Guard hooks.' }
Stop-GuardTask
Move-Item -LiteralPath $build -Destination $tray -Force
Copy-Item -LiteralPath $appConfig -Destination $trayConfig -Force
Register-ScheduledTask -TaskName $taskName -Action $action -Trigger @($logon, $check) -Principal $principal -Settings $settings -Force | Out-Null
@{ taskName = $taskName } | ConvertTo-Json | Set-Content -LiteralPath $registration -Encoding UTF8
Start-ScheduledTask -TaskName $taskName
Write-Output "Uninstall shortcut: $uninstaller"
Write-Output 'Open a new Codex CLI session, review /hooks, and trust the Quota Guard hooks.'
