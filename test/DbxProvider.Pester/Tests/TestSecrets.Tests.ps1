# The suites create and purge /DbxProviderTests, so they must never run against
# the account a person signed in to with Connect-Dropbox.
Describe 'Test credential resolution' {

    BeforeAll {
        $repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
        $script:HelperPath = Join-Path $repoRoot 'test\DbxProvider.Pester\Helpers\TestEnvironment.psm1'
        $script:ModuleDll = Join-Path $repoRoot 'src\DbxProvider\bin\Release\net10.0\DbxProvider.dll'
        $script:FunctionalDll = Join-Path $repoRoot 'test\DbxProvider.FunctionalTests\bin\Release\net10.0\DbxProvider.FunctionalTests.dll'
        $script:Sandbox = Join-Path ([System.IO.Path]::GetTempPath()) ('DbxTestSecrets-' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $script:Sandbox -Force | Out-Null

        # Runs in a child process with no test secrets configured and an
        # everyday sign-in saved in a sandboxed credential store.
        $script:ChildScript = Join-Path $script:Sandbox 'resolve.ps1'
        Set-Content -LiteralPath $script:ChildScript -Encoding utf8 -Value @'
param([string]$Sandbox, [string]$Helper, [string]$ModuleDll, [string]$FunctionalDll)
$ErrorActionPreference = 'Stop'
$env:DBX_APP_KEY = $env:DBX_APP_SECRET = $env:DBX_REFRESH_TOKEN = $null
$env:LOCALAPPDATA = $env:APPDATA = $env:HOME = $Sandbox

Import-Module $ModuleDll -DisableNameChecking
if (-not [IntelliTect.Dropbox.CredentialStore]::CredentialFilePath.StartsWith($Sandbox)) {
    throw 'The credential store is not sandboxed.'
}
Set-DropboxCredential -Account 'dbid:everyday' -AppKey 'everyday-key' -AppSecret 'everyday-secret' -RefreshToken 'everyday-token' -WarningAction Ignore

Import-Module $Helper
$pester = Get-DbxTestSecrets
Add-Type -Path $FunctionalDll
$xunit = [DbxProvider.FunctionalTests.Infrastructure.TestSecrets]
'RESULT ' + ([ordered]@{
    Saved  = (Get-DropboxCredential -AsPlainText).AppKey
    Pester = "$($pester.AppKey)$($pester.AppSecret)$($pester.RefreshToken)"
    XUnit  = "$($xunit::AppKey)$($xunit::AppSecret)$($xunit::RefreshToken)"
} | ConvertTo-Json -Compress)
'@
        $output = & pwsh -NoProfile -NonInteractive -File $script:ChildScript -Sandbox $script:Sandbox `
            -Helper $script:HelperPath -ModuleDll $script:ModuleDll -FunctionalDll $script:FunctionalDll 2>&1
        $line = $output | Where-Object { "$_" -like 'RESULT *' } | Select-Object -First 1
        if (-not $line) { throw "The child process failed: $($output -join "`n")" }
        $script:Resolved = "$line".Substring(7) | ConvertFrom-Json
    }

    AfterAll {
        Remove-Item -LiteralPath $script:Sandbox -Recurse -Force -ErrorAction SilentlyContinue
    }

    It 'has an everyday sign-in saved while it resolves' {
        $Resolved.Saved | Should -Be 'everyday-key'
    }

    It 'the Pester suite does not use the everyday sign-in' {
        $Resolved.Pester | Should -BeNullOrEmpty
    }

    It 'the xUnit functional suite does not use the everyday sign-in' {
        $Resolved.XUnit | Should -BeNullOrEmpty
    }

    It 'no build script reads the saved sign-in' {
        # Build-And-Test.ps1 used to copy it into the DBX_* variables, which
        # both suites trust first.
        $buildScripts = Join-Path $PSScriptRoot '..\..\..\build\*.ps1'
        Select-String -Path $buildScripts -Pattern 'CredentialStore\]::(Load|ResolveEntry|ListAccounts)' |
            Should -BeNullOrEmpty
    }
}
