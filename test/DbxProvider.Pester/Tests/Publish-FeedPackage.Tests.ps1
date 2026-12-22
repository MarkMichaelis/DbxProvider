#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.0' }
# Tests for build/Publish-FeedPackage.ps1, which packs modules for the GitHub Packages feed.
BeforeAll {
    $script:Script = (Resolve-Path (Join-Path $PSScriptRoot '../../../build/Publish-FeedPackage.ps1')).Path
    $script:RepositoryUrl = 'https://github.com/MarkMichaelis/DbxProvider'

    function New-FakeModule([string] $Name, [string] $Requires = '@()') {
        $folder = (New-Item -ItemType Directory -Force -Path (Join-Path $TestDrive "$([guid]::NewGuid())/1.2.3")).FullName
        Set-Content -LiteralPath (Join-Path $folder "$Name.psd1") -Value @"
@{
    # Kept comment.
    RootModule      = '$Name.psm1'
    ModuleVersion   = '1.2.3'
    GUID            = '$([guid]::NewGuid())'
    Author          = 'Test'
    Description     = 'A test module.'
    RequiredModules = $Requires
}
"@
        Set-Content -LiteralPath (Join-Path $folder "$Name.psm1") -Value "function Get-$Name { '$Name' }"
        $folder
    }

    # A clean process, as release.yml runs it. This suite removes its Dropbox drive before these tests, and
    # PSResourceGet then fails to load in the suite's own session.
    function Invoke-Pack([string[]] $Arguments) {
        $text = & pwsh -NoProfile -NonInteractive -File $script:Script @Arguments 2>&1 | Out-String
        if ($LASTEXITCODE -ne 0) { throw $text }
    }

    # Not Get-Content -Raw: earlier tests can leave the session on a Dropbox drive, where -Raw does not exist.
    function Read-Text([string] $Path) { [IO.File]::ReadAllText($Path) }

    function Expand-Package([string] $Path) {
        $folder = Join-Path $TestDrive ([guid]::NewGuid())
        [IO.Compression.ZipFile]::ExtractToDirectory($Path, $folder)
        $folder
    }
}

Describe 'Publish-FeedPackage.ps1' {
    BeforeEach { $script:Output = Join-Path $TestDrive ([guid]::NewGuid()) }

    It 'packs the module under its own name and version, with its files' {
        Invoke-Pack '-ModulePath', (New-FakeModule 'FakeOne'), '-OutputPath', $script:Output

        $package = Expand-Package (Join-Path $script:Output 'FakeOne.1.2.3.nupkg')
        Join-Path $package 'FakeOne.psm1' | Should -Exist
        (Import-PowerShellDataFile (Join-Path $package 'FakeOne.psd1')).ModuleVersion | Should -Be '1.2.3'
    }

    It 'names this repository in the package, so GitHub links the two' {
        Invoke-Pack '-ModulePath', (New-FakeModule 'FakeOne'), '-OutputPath', $script:Output

        $package = Expand-Package (Join-Path $script:Output 'FakeOne.1.2.3.nupkg')
        $nuspec = [xml](Read-Text (Join-Path $package 'FakeOne.nuspec'))
        $nuspec.package.metadata.repository.url | Should -Be $script:RepositoryUrl
    }

    It 'takes the build number as the patch, and leaves the source manifest alone' {
        $module = New-FakeModule 'FakeOne'
        Invoke-Pack '-ModulePath', $module, '-OutputPath', $script:Output, '-BuildNumber', '42'

        $package = Expand-Package (Join-Path $script:Output 'FakeOne.1.2.42.nupkg')
        $manifest = Join-Path $package 'FakeOne.psd1'
        (Import-PowerShellDataFile $manifest).ModuleVersion | Should -Be '1.2.42'
        Read-Text $manifest | Should -Match '# Kept comment\.'
        (Import-PowerShellDataFile (Join-Path $module 'FakeOne.psd1')).ModuleVersion | Should -Be '1.2.3'
    }

    It 'packs a module whose required module is not installed, and keeps the dependency' {
        Invoke-Pack '-ModulePath', (New-FakeModule 'FakeTwo' "@('Not.Installed.Here')"), '-OutputPath', $script:Output

        $package = Expand-Package (Join-Path $script:Output 'FakeTwo.1.2.3.nupkg')
        $nuspec = [xml](Read-Text (Join-Path $package 'FakeTwo.nuspec'))
        $nuspec.package.metadata.dependencies.dependency.id | Should -Be 'Not.Installed.Here'
    }

    It 'refuses a folder without a manifest' {
        $empty = (New-Item -ItemType Directory -Path (Join-Path $TestDrive ([guid]::NewGuid()))).FullName
        { Invoke-Pack '-ModulePath', $empty, '-OutputPath', $script:Output } | Should -Throw '*0 .psd1 files*'
    }

    It 'is twice-runnable: a second run replaces the package' {
        $module = New-FakeModule 'FakeOne'
        Invoke-Pack '-ModulePath', $module, '-OutputPath', $script:Output
        { Invoke-Pack '-ModulePath', $module, '-OutputPath', $script:Output } | Should -Not -Throw
        @(Get-ChildItem -LiteralPath $script:Output).Name | Should -Be 'FakeOne.1.2.3.nupkg'
    }
}
