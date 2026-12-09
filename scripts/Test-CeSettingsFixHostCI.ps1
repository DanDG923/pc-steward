[CmdletBinding()]
param()

# ADR-037 review item 4 (FR-CE-05), CI evidence beside the owner's VM run: on a disposable GitHub-hosted runner, as its
# administrator, run the elevated settings-fix code (WindowsCeSettingsMachine) from at least two starting states per fix. The
# tests set each starting state with Windows' own tools (reg, net user, secedit), run the fix, and compare the values it reports
# with what reg query, net user and net accounts read back. They change this runner's AutoPlay, Guest, lockout and UAC settings,
# so this script refuses anywhere but a GitHub-hosted runner, and the tests refuse unless this script started them.
# It does not launch the signed helper or the desktop; the owner's VM run (docs/review/ADR-037_VM_RUNBOOK.md) covers those.
$ErrorActionPreference = 'Stop'
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or !$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'This changes security settings: it runs only as the administrator of a disposable GitHub-hosted runner.'
}
$repository = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repository 'tests\PCSteward.Security.FixtureTests\PCSteward.Security.FixtureTests.csproj'
$env:PCSTEWARD_CE_FIX_DISPOSABLE_HOST = '1'
try {
    dotnet test $project --configuration Release --filter 'TestCategory=CeFixDisposableHost' --logger 'console;verbosity=detailed'
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
finally {
    Remove-Item Env:\PCSTEWARD_CE_FIX_DISPOSABLE_HOST -ErrorAction SilentlyContinue
}
