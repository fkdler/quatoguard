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

if ($Uninstall) {
    & $node $entry uninstall-hooks $CodexHome
    if ($LASTEXITCODE -ne 0) { throw 'Could not remove Quota Guard hooks.' }
    if (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue) {
        Stop-ScheduledTask -TaskName $taskName
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false
    }
    return
}

function Quote-PowerShellLiteral([string]$Value) {
    return "'" + $Value.Replace("'", "''") + "'"
}

$script = '& ' + (Quote-PowerShellLiteral $node) + ' ' + (Quote-PowerShellLiteral $entry) + ' run ' + (Quote-PowerShellLiteral $CodexHome) + '; exit $LASTEXITCODE'
$encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($script))
$powershell = (Get-Command powershell.exe -CommandType Application).Source
$action = New-ScheduledTaskAction -Execute $powershell -Argument "-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand $encoded"
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $user.Name
$principal = New-ScheduledTaskPrincipal -UserId $user.Name -LogonType Interactive -RunLevel Limited
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero)

& $node $entry install-hooks $CodexHome
if ($LASTEXITCODE -ne 0) { throw 'Could not configure Quota Guard hooks.' }
Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
Start-ScheduledTask -TaskName $taskName
Write-Output 'Open a new Codex CLI session, review /hooks, and trust the Quota Guard hooks.'
