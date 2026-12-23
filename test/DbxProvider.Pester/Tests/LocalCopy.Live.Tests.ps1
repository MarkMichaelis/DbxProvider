# Live checks for moving local copies into Dropbox history and then removing them.
#
# This file does not use TestRoot.psm1: that helper purges /DbxProviderTests, which
# concurrent runs share. Each run here works in its own new folder under /Temp and
# deletes only that folder.
BeforeDiscovery {
    Import-Module (Join-Path $PSScriptRoot '..\Helpers\TestEnvironment.psm1') -Force
    $script:HasCredentials = [bool]((Get-DbxTestSecrets).RefreshToken) -and [bool]((Get-DbxTestSecrets).AppKey)
}

BeforeAll {
    Import-Module (Join-Path $PSScriptRoot '..\Helpers\TestEnvironment.psm1') -Force
    if (-not (Get-DbxTestSecrets).RefreshToken) { return }
    Import-Module (Get-DbxProviderModulePath) -Force -DisableNameChecking -Global
    Connect-DbxTestDrive

    $script:RunFolder = 'DbxProviderTests-' + [guid]::NewGuid().ToString('N')
    New-Item -Path "DbxTest:\Temp\$RunFolder" -ItemType Directory -ErrorAction Stop | Out-Null

    # Gives each test its own Dropbox folder, local folder and manifest path.
    function New-Case([string]$Name) {
        $local = Join-Path $TestDrive $Name
        New-Item -Path $local -ItemType Directory | Out-Null
        [pscustomobject]@{
            Remote   = "/Temp/$RunFolder/$Name"
            Local    = $local
            Manifest = Join-Path $TestDrive "$Name.csv"
        }
    }

    function Set-LocalText($Case, [string]$Name, [string]$Text) {
        $path = Join-Path $Case.Local $Name
        [IO.File]::WriteAllText($path, $Text)
        $path
    }

    # Every Dropbox path in this file comes from here, so none can leave this run's folder.
    function Get-RemotePath($Case, [string]$Name) {
        if ($Case.Remote -notmatch '^/Temp/DbxProviderTests-[0-9a-f]{32}/[a-z-]+$' -or -not $Name) {
            throw "Not a path in this run's test folder: '$($Case.Remote)/$Name'."
        }
        "$($Case.Remote)/$Name"
    }

    # Uploads $Text as the current version and returns the Dropbox file.
    function Set-RemoteText($Case, [string]$Name, [string]$Text) {
        $source = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
        [IO.File]::WriteAllText($source, $Text)
        Invoke-DropboxUpload -Source $source -DropboxPath (Get-RemotePath $Case $Name) -DriveName DbxTest -ErrorAction Stop
    }

    # Reads the current version, or the version $Rev, straight from Dropbox.
    function Get-RemoteText($Case, [string]$Name, [string]$Rev) {
        $target = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
        $version = if ($Rev) { @{ Rev = $Rev } } else { @{} }
        Invoke-DropboxDownload -Path (Get-RemotePath $Case $Name) -Destination $target -DriveName DbxTest -ErrorAction Stop @version | Out-Null
        [IO.File]::ReadAllText($target)
    }

    function Add-VersionFrom($Case, [string]$Name, [string]$Rev) {
        # Dropbox dates versions to the second; a gap keeps their order certain.
        Start-Sleep -Milliseconds 1100
        Restore-DropboxRevision -Path (Get-RemotePath $Case $Name) -Rev $Rev -DriveName DbxTest -Confirm:$false -ErrorAction Stop | Out-Null
    }

    function Remove-Remote($Case, [string]$Name) {
        Remove-Item -LiteralPath ('DbxTest:' + (Get-RemotePath $Case $Name).Replace('/', '\')) -Confirm:$false -ErrorAction Stop
    }

    # Text of every version, newest first.
    function Get-RemoteHistory($Case, [string]$Name) {
        Get-DropboxRevision -Path (Get-RemotePath $Case $Name) -DriveName DbxTest -ErrorAction Stop |
            ForEach-Object { Get-RemoteText $Case $Name $_.Rev }
    }

    function Invoke-Compare($Case, [switch]$AddDifferingAsVersion) {
        Compare-DropboxLocalCopy -Path $Case.Local -DropboxRoot $Case.Remote -ManifestPath $Case.Manifest -DriveName DbxTest `
            -AddDifferingAsVersion:$AddDifferingAsVersion -Confirm:$false -WarningAction SilentlyContinue -ErrorAction Stop | Out-Null
    }

    # File name -> status, as the manifest records it.
    function Get-ManifestStatus($Case) {
        $status = @{}
        Import-Csv -LiteralPath $Case.Manifest | ForEach-Object { $status[$_.RelativePath] = $_.Status }
        $status
    }
}

AfterAll {
    if ($script:RunFolder) {
        # /Temp can hold a person's own files, so never delete anything but this run's folder.
        if ($RunFolder -notmatch '^DbxProviderTests-[0-9a-f]{32}$') { throw "Refusing to delete '/Temp/$RunFolder'." }
        try { Remove-Item -LiteralPath "DbxTest:\Temp\$RunFolder" -Recurse -Confirm:$false -ErrorAction Stop }
        catch { Write-Warning "Could not delete the test folder '/Temp/$RunFolder'; delete it by hand. $_" }
    }
    Disconnect-DbxTestDrive
}

Describe 'Restore-DropboxRevision with a version of another file' -Skip:(-not $HasCredentials) {

    It 'adds the version on top and leaves the other file unchanged' {
        $case = New-Case 'other-live'
        Set-RemoteText $case 'target.txt' 'target' | Out-Null
        $source = Set-RemoteText $case 'source.txt' 'source'

        Add-VersionFrom $case 'target.txt' $source.Rev

        Get-RemoteHistory $case 'target.txt' | Should -Be @('source', 'target')
        (Get-DropboxRevision -Path (Get-RemotePath $case 'source.txt') -DriveName DbxTest).Rev | Should -Be $source.Rev
        Get-RemoteText $case 'source.txt' | Should -Be 'source'
    }

    It 'builds one history from deleted files, in the order they are added' {
        $case = New-Case 'other-deleted'
        $revs = foreach ($text in 'first', 'second', 'third') {
            (Set-RemoteText $case "$text.txt" $text).Rev
            Remove-Remote $case "$text.txt"
        }

        foreach ($rev in $revs) {
            Add-VersionFrom $case 'all.txt' $rev
        }

        Get-RemoteHistory $case 'all.txt' | Should -Be @('third', 'second', 'first')
        Get-RemoteText $case 'all.txt' | Should -Be 'third'
        { Get-RemoteText $case 'first.txt' } | Should -Throw '*not_found*' -Because 'the source file stays deleted'
    }
}

Describe 'Invoke-DropboxUpload -WriteMode add' -Skip:(-not $HasCredentials) {

    It 'refuses to replace a file that has other content' {
        $case = New-Case 'add-mode'
        Set-RemoteText $case 'kept.txt' 'original' | Out-Null
        $local = Set-LocalText $case 'kept.txt' 'different'

        { Invoke-DropboxUpload -Source $local -DropboxPath (Get-RemotePath $case 'kept.txt') -WriteMode add -DriveName DbxTest -ErrorAction Stop } |
            Should -Throw '*conflict*'

        Get-RemoteHistory $case 'kept.txt' | Should -Be 'original'
    }
}

Describe 'Compare-DropboxLocalCopy and Remove-DropboxLocalCopy' -Skip:(-not $HasCredentials) {

    It 'finds what Dropbox has, and removes only those files' {
        $case = New-Case 'compare-remove'
        Set-RemoteText $case 'current.txt' 'same' | Out-Null
        Set-RemoteText $case 'older.txt' 'old text' | Out-Null
        Set-RemoteText $case 'older.txt' 'new text' | Out-Null
        Set-RemoteText $case 'deleted.txt' 'deleted text' | Out-Null
        Remove-Remote $case 'deleted.txt'
        Set-RemoteText $case 'differs.txt' 'dropbox text' | Out-Null
        Set-LocalText $case 'current.txt' 'same' | Out-Null
        Set-LocalText $case 'older.txt' 'old text' | Out-Null
        Set-LocalText $case 'deleted.txt' 'deleted text' | Out-Null
        Set-LocalText $case 'differs.txt' 'local text' | Out-Null
        Set-LocalText $case 'missing.txt' 'only local' | Out-Null
        Set-LocalText $case 'empty.txt' '' | Out-Null
        $remove = @{ ManifestPath = $case.Manifest; DriveName = 'DbxTest'; WarningAction = 'SilentlyContinue'; ErrorAction = 'Stop' }

        Invoke-Compare $case
        $status = Get-ManifestStatus $case
        $status['current.txt'] | Should -Be 'MatchedCurrent'
        $status['older.txt']   | Should -Be 'MatchedRevision'
        $status['deleted.txt'] | Should -Be 'MatchedDeletedRevision'
        $status['differs.txt'] | Should -Be 'Differs'
        $status['missing.txt'] | Should -Be 'NotInDropbox'
        $status['empty.txt']   | Should -Be 'Skipped'

        Remove-DropboxLocalCopy @remove -WhatIf | Out-Null
        (Get-ChildItem $case.Local).Count | Should -Be 6 -Because '-WhatIf deletes nothing'

        Remove-DropboxLocalCopy @remove -Confirm:$false | Out-Null
        (Get-ChildItem $case.Local).Name | Sort-Object | Should -Be @('deleted.txt', 'differs.txt', 'empty.txt', 'missing.txt', 'older.txt')

        Remove-DropboxLocalCopy @remove -Status MatchedRevision, MatchedDeletedRevision -Confirm:$false | Out-Null
        (Get-ChildItem $case.Local).Name | Sort-Object | Should -Be @('differs.txt', 'empty.txt', 'missing.txt')
    }

    It 'keeps a local file when Dropbox lost its copy after the comparison' {
        $case = New-Case 'lost-copy'
        Set-RemoteText $case 'lost.txt' 'text' | Out-Null
        $local = Set-LocalText $case 'lost.txt' 'text'
        Set-LocalText $case 'missing.txt' 'only local' | Out-Null
        Invoke-Compare $case
        (Get-ManifestStatus $case)['lost.txt'] | Should -Be 'MatchedCurrent'

        Remove-Remote $case 'lost.txt'
        $result = Remove-DropboxLocalCopy -ManifestPath $case.Manifest -DriveName DbxTest -Confirm:$false -WarningAction SilentlyContinue

        $result.Action | Should -Be 'Kept'
        $result.Reason | Should -BeLike '*no longer has a matching copy*'
        $local | Should -Exist
    }

    It 'refuses a folder in which every file matches' {
        $case = New-Case 'all-match'
        Set-RemoteText $case 'only.txt' 'text' | Out-Null
        $local = Set-LocalText $case 'only.txt' 'text'
        Invoke-Compare $case
        (Get-ManifestStatus $case)['only.txt'] | Should -Be 'MatchedCurrent'

        { Remove-DropboxLocalCopy -ManifestPath $case.Manifest -DriveName DbxTest -Confirm:$false -ErrorAction Stop } |
            Should -Throw 'Refusing*'
        $local | Should -Exist
    }

    It '-AddDifferingAsVersion stores the local content as an older version' {
        $case = New-Case 'add-version'
        Set-RemoteText $case 'report.txt' 'dropbox text' | Out-Null
        Set-LocalText $case 'report.txt' 'local text' | Out-Null

        Invoke-Compare $case -AddDifferingAsVersion

        (Get-ManifestStatus $case)['report.txt'] | Should -Be 'MatchedRevision'
        Get-RemoteText $case 'report.txt' | Should -Be 'dropbox text'
        # Sorted, because the upload and the restore can share one second.
        Get-RemoteHistory $case 'report.txt' | Sort-Object | Should -Be @('dropbox text', 'dropbox text', 'local text')
    }
}
