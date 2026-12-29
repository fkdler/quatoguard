param(
    [switch]$Uninstall,
    [string]$CodexHome = $(if ($env:CODEX_HOME) { $env:CODEX_HOME } else { Join-Path $env:USERPROFILE '.codex' })
)

$ErrorActionPreference = 'Stop'
$CodexHome = [IO.Path]::GetFullPath($CodexHome)
$node = (Get-Command node.exe -CommandType Application).Source
$entry = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../src/cli.mjs')).Path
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
$existing = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue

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
    & $node $entry uninstall-hooks $CodexHome
    if ($LASTEXITCODE -ne 0) { throw 'Could not remove Quota Guard hooks.' }
    if (Test-Path -LiteralPath $registration) { Remove-Item -LiteralPath $registration }
    if ($existing) {
        Stop-GuardTask
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false
    }
    if (Test-Path -LiteralPath $tray -PathType Leaf) { Remove-Item -LiteralPath $tray }
    if (Test-Path -LiteralPath $trayConfig -PathType Leaf) { Remove-Item -LiteralPath $trayConfig }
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

& $node $entry install-hooks $CodexHome
if ($LASTEXITCODE -ne 0) { throw 'Could not configure Quota Guard hooks.' }
Stop-GuardTask
Move-Item -LiteralPath $build -Destination $tray -Force
Copy-Item -LiteralPath $appConfig -Destination $trayConfig -Force
Register-ScheduledTask -TaskName $taskName -Action $action -Trigger @($logon, $check) -Principal $principal -Settings $settings -Force | Out-Null
@{ taskName = $taskName } | ConvertTo-Json | Set-Content -LiteralPath $registration -Encoding UTF8
Start-ScheduledTask -TaskName $taskName
Write-Output 'Open a new Codex CLI session, review /hooks, and trust the Quota Guard hooks.'
