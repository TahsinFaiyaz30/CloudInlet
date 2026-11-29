param([string]$OutputRoot = (Join-Path $PSScriptRoot '../artifacts/release-script-tests'))
$ErrorActionPreference = 'Stop'
$suiteRoot = [IO.Path]::GetFullPath($OutputRoot)
$workspace = Join-Path $suiteRoot ([Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $workspace -Force | Out-Null
$script:assertions = 0
function Assert-True([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw "Release automation test failed: $Message" }
    $script:assertions++
}
function Assert-Rejected([scriptblock]$Operation, [string]$Message, [string]$ExpectedMessage) {
    $rejected = $false
    try { & $Operation | Out-Null } catch { $rejected = !$ExpectedMessage -or $_.Exception.Message -match $ExpectedMessage }
    Assert-True $rejected $Message
}
function Invoke-TestGit([string[]]$Arguments) {
    & git @Arguments | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Isolated release test Git command failed.' }
}
function Set-FixtureVersion([string]$Version) {
    @{ version = $Version } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $fixture 'version.json') -Encoding utf8NoBOM
}
$fixture = Join-Path $workspace 'source'
$remote = Join-Path $workspace 'remote.git'
$assets = Join-Path $workspace 'assets'
New-Item -ItemType Directory -Path $fixture, $assets | Out-Null
Invoke-TestGit -Arguments @('init', '--quiet', '--initial-branch=main', $fixture)
Invoke-TestGit -Arguments @('-C', $fixture, 'config', 'user.name', 'CloudInlet release tests')
Invoke-TestGit -Arguments @('-C', $fixture, 'config', 'user.email', 'release-tests@example.invalid')
Set-FixtureVersion '0.9.0'
Invoke-TestGit -Arguments @('-C', $fixture, 'add', 'version.json')
Invoke-TestGit -Arguments @('-C', $fixture, 'commit', '--quiet', '-m', 'Create isolated version fixture')
Invoke-TestGit -Arguments @('-C', $fixture, 'tag', 'v0.9.0')
Set-FixtureVersion '1.0.0'
Invoke-TestGit -Arguments @('-C', $fixture, 'add', 'version.json')
Invoke-TestGit -Arguments @('-C', $fixture, 'commit', '--quiet', '-m', 'Add the release fixture feature')
$featureRevision = (& git -C $fixture rev-parse HEAD).Trim()
$notesDirectory = Join-Path $fixture 'docs/releases'
New-Item -ItemType Directory -Path $notesDirectory -Force | Out-Null
$notesSourcePath = Join-Path $notesDirectory '1.0.0.json'
$notesSource = @{
    schemaVersion=1; version='1.0.0'; previousTag='v0.9.0'; summary='Safer transfers and a more compact interface.'
    categories=@(@{ title='Reliability'; items=@(@{ text='Recover interrupted transfers safely.'; commits=@($featureRevision) }) })
    installationNotes=@('Extract the entire portable archive before opening the app.')
    validation=@{ items=@('Isolated release fixture validation passed.') }
    storeStatus='Certification pending.'
}
$notesSource | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $notesSourcePath -Encoding utf8NoBOM
Invoke-TestGit -Arguments @('-C', $fixture, 'add', 'docs/releases/1.0.0.json')
Invoke-TestGit -Arguments @('-C', $fixture, 'commit', '--quiet', '-m', 'Describe the curated release changes')
$savedOutput = $env:GITHUB_OUTPUT
$savedToken = $env:GH_TOKEN
$savedStoreSecret = $env:CLOUDINLET_STORE_CLIENT_SECRET
$savedLegacyStoreSecret = $env:CLOUDBAY_STORE_CLIENT_SECRET
$env:CLOUDBAY_STORE_CLIENT_SECRET = $null
if (Test-Path Function:/global:gh) { throw 'Release tests require the normal external gh command, without a pre-existing global mock.' }
try {
    $source = & (Join-Path $PSScriptRoot 'get-release-version.ps1') -RepositoryRoot $fixture -CheckRelease
    Assert-True ($source.version -ceq '1.0.0' -and $source.windowsVersion -ceq '1.0.0.0' -and $source.shouldRelease) 'An unreleased central version is publishable.'
    $env:GITHUB_OUTPUT = Join-Path $workspace 'github-output.txt'
    & (Join-Path $PSScriptRoot 'get-release-version.ps1') -RepositoryRoot $fixture -GitHubOutput | Out-Null
    $output = Get-Content -LiteralPath $env:GITHUB_OUTPUT -Raw
    Assert-True ($output.Contains('shouldRelease=true') -and $output.Contains('reason=The source version')) 'GitHub outputs preserve text case and normalize booleans.'
    foreach ($bad in @('1.0', '01.0.0', '1.0.0-beta', '256.0.0', '1.256.0', '1.0.65536')) {
        Set-FixtureVersion $bad
        Assert-Rejected { & (Join-Path $PSScriptRoot 'get-release-version.ps1') -RepositoryRoot $fixture } "Reject invalid central version $bad."
    }
    # The compiler consumes the same central version policy, rather than finding
    # an otherwise valid semver substring inside malformed or duplicated JSON.
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot '../Directory.Build.props'), (Join-Path $PSScriptRoot '../Directory.Build.targets') -Destination $fixture
    $validationProject = Join-Path $fixture 'VersionValidation.proj'
    '<Project><PropertyGroup><Configuration>Release</Configuration></PropertyGroup><Import Project="Directory.Build.props" /><Import Project="Directory.Build.targets" /></Project>' | Set-Content -LiteralPath $validationProject -Encoding utf8NoBOM
    foreach ($badDocument in @('garbage 1.0.0', '{"version":"1.0.0","version":"2.0.0"}', '{"version":"1.0.0-beta"}', '{"version":"256.0.0"}', '{"version":"1.0.65536"}', '{"version":"01.0.0"}')) {
        Set-Content -LiteralPath (Join-Path $fixture 'version.json') -Value $badDocument -Encoding utf8NoBOM
        Assert-Rejected { & (Join-Path $PSScriptRoot 'get-release-version.ps1') -RepositoryRoot $fixture } 'Packaging rejects malformed, duplicated, noncanonical, or unrepresentable central versions.'
        $diagnostics = @(& dotnet msbuild $validationProject -t:ValidateCloudInletVersion -nologo -verbosity:quiet 2>&1)
        Assert-True ($LASTEXITCODE -ne 0) 'The build rejects the same invalid central version document.'
    }
    Set-FixtureVersion '255.255.65535'
    $diagnostics = @(& dotnet msbuild $validationProject -t:ValidateCloudInletVersion -nologo -verbosity:quiet 2>&1)
    Assert-True ($LASTEXITCODE -eq 0) 'The compiler accepts the maximum version shared by MSI, MSIX, and assemblies.'
    Set-FixtureVersion '1.0.0'
    $defaultProject = Join-Path $fixture 'DefaultConfiguration.proj'
    '<Project><Import Project="Directory.Build.props" /><Import Project="Directory.Build.targets" /></Project>' | Set-Content -LiteralPath $defaultProject -Encoding utf8NoBOM
    $properties = & dotnet msbuild $defaultProject -getProperty:Configuration,CloudInletBuildFlavor,DefineConstants -nologo | ConvertFrom-Json
    Assert-True ($LASTEXITCODE -eq 0 -and $properties.Properties.Configuration -ceq 'Debug' -and $properties.Properties.CloudInletBuildFlavor -ceq 'Debug' -and $properties.Properties.DefineConstants.Contains('CLOUDINLET_DEBUG')) 'Default Debug builds compile the separate Debug product identity.'
    $properties = & dotnet msbuild $defaultProject -p:Configuration=Release -getProperty:CloudInletBuildFlavor,DefineConstants -nologo | ConvertFrom-Json
    Assert-True ($LASTEXITCODE -eq 0 -and $properties.Properties.CloudInletBuildFlavor -ceq 'Release' -and !$properties.Properties.DefineConstants.Contains('CLOUDINLET_DEBUG')) 'Release builds retain the Release product identity.'
    Set-FixtureVersion '1.0.0'
    foreach ($component in @('Patch', 'Minor', 'Major')) {
        Set-FixtureVersion '1.0.0'
        $next = & (Join-Path $PSScriptRoot 'bump-version.ps1') -RepositoryRoot $fixture -Component $component
        $expected = @{ Patch = '1.0.1'; Minor = '1.1.0'; Major = '2.0.0' }[$component]
        Assert-True ($next.version -ceq $expected) "$component advances the right component."
    }
    Set-FixtureVersion '1.0.0'
    Assert-Rejected { & (Join-Path $PSScriptRoot 'bump-version.ps1') -RepositoryRoot $fixture -Version '1.0.0' } 'Version bumps cannot reuse a released version.'
    Assert-Rejected { & (Join-Path $PSScriptRoot 'bump-version.ps1') -RepositoryRoot $fixture -Push } 'Pushing requires a committed bump.'
    Invoke-TestGit -Arguments @('-C', $fixture, 'tag', 'v1.0.0')
    $source = & (Join-Path $PSScriptRoot 'get-release-version.ps1') -RepositoryRoot $fixture -CheckRelease
    Assert-True (!$source.shouldRelease) 'An existing immutable tag suppresses another release.'
    Set-FixtureVersion '0.9.0'
    Assert-Rejected { & (Join-Path $PSScriptRoot 'get-release-version.ps1') -RepositoryRoot $fixture -CheckRelease } 'A lower version cannot supersede a published tag.'
    Set-FixtureVersion '1.0.0'
    Invoke-TestGit -Arguments @('-C', $fixture, 'tag', '-d', 'v1.0.0')
    foreach ($flavor in @('Release', 'Debug')) {
        foreach ($ending in @('setup.exe', 'setup.msi', 'portable.zip')) {
            [IO.File]::WriteAllBytes((Join-Path $assets "CloudInlet-1.0.0-win-x64-$($flavor.ToLowerInvariant())-$ending"), [Text.Encoding]::UTF8.GetBytes("fixture $flavor $ending"))
        }
    }
    & (Join-Path $PSScriptRoot 'generate-update-manifest.ps1') -Version '1.0.0' -AssetDirectory $assets | Out-Null
    $manifest = Get-Content -LiteralPath (Join-Path $assets 'updates-v2.json') -Raw | ConvertFrom-Json
    Assert-True ($manifest.schemaVersion -eq 2 -and $manifest.assets.Count -eq 6 -and $manifest.repository -ceq 'TahsinFaiyaz30/CloudInlet' -and $manifest.tag -ceq 'v1.0.0') 'The modern manifest carries all six immutable canonical variants.'
    Assert-True (!(Test-Path -LiteralPath (Join-Path $assets 'updates-v1.json')) -and @(Get-ChildItem -LiteralPath $assets -Filter 'CloudBay-*').Count -eq 0) 'New releases do not regenerate the frozen legacy manifest or aliases.'
    foreach ($asset in $manifest.assets) {
        $path = Join-Path $assets $asset.fileName
        Assert-True ($asset.size -eq (Get-Item -LiteralPath $path).Length -and $asset.sha256 -ceq (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()) 'Every manifest byte count and digest describes its actual asset.'
    }
    $legacyFixture = Join-Path $assets 'CloudBay-1.0.0-win-x64-release-setup.exe'
    [IO.File]::WriteAllText($legacyFixture, 'historical bytes must not be altered')
    Assert-Rejected { & (Join-Path $PSScriptRoot 'generate-update-manifest.ps1') -Version '1.0.0' -AssetDirectory $assets } 'A stale legacy alias cannot be included in a new canonical release.' 'Obsolete CloudBay release assets'
    Assert-True ([IO.File]::ReadAllText($legacyFixture) -ceq 'historical bytes must not be altered') 'Rejected historical assets are left byte-for-byte unchanged.'
    Remove-Item -LiteralPath $legacyFixture
    $legacyFeed = Join-Path $assets 'updates-v1.json'
    '{}' | Set-Content -LiteralPath $legacyFeed -Encoding utf8NoBOM
    Assert-Rejected { & (Join-Path $PSScriptRoot 'generate-update-manifest.ps1') -Version '1.0.0' -AssetDirectory $assets } 'A stale schema-1 manifest cannot enter a canonical release.' 'Obsolete CloudBay release assets'
    Remove-Item -LiteralPath $legacyFeed
    $checksumInventory = Get-Content -LiteralPath (Join-Path $assets 'SHA256SUMS.txt')
    Assert-True ($checksumInventory.Count -eq 7 -and !($checksumInventory -match 'CloudBay-|updates-v1')) 'Checksums describe only six canonical assets and schema 2.'
    Assert-Rejected { & (Join-Path $PSScriptRoot 'generate-update-manifest.ps1') -Version '1.0.0' -AssetDirectory $assets -Repository 'other/repository' } 'Another repository cannot supply the trusted update feed.'
    Assert-Rejected { & (Join-Path $PSScriptRoot 'generate-update-manifest.ps1') -Version '256.0.0' -AssetDirectory $assets } 'Manifest versions obey the installer version limits.'
    $required = Join-Path $assets 'CloudInlet-1.0.0-win-x64-debug-setup.exe'
    $original = [IO.File]::ReadAllBytes($required)
    [IO.File]::WriteAllBytes($required, [byte[]]::new(0))
    Assert-Rejected { & (Join-Path $PSScriptRoot 'generate-update-manifest.ps1') -Version '1.0.0' -AssetDirectory $assets } 'Empty installers cannot become public update candidates.'
    [IO.File]::WriteAllBytes($required, $original)
    Remove-Item -LiteralPath $required
    Assert-Rejected { & (Join-Path $PSScriptRoot 'generate-update-manifest.ps1') -Version '1.0.0' -AssetDirectory $assets } 'Missing Debug assets block the entire release.'
    [IO.File]::WriteAllBytes($required, $original)

    # No remote account is used. All git pushes target this newly-created local bare repository.
    Invoke-TestGit -Arguments @('init', '--quiet', '--bare', $remote)
    Invoke-TestGit -Arguments @('-C', $fixture, 'remote', 'add', 'origin', $remote)
    Invoke-TestGit -Arguments @('-C', $fixture, 'push', '--quiet', '--set-upstream', 'origin', 'main')
    $revision = (& git -C $fixture rev-parse HEAD).Trim()
    $evidence = @{ version = '1.0.0'; sourceRevision = $revision; configurations = @(@{configuration='Debug';buildSucceeded=$true;testsPassed=1;testsFailed=0;testsSkipped=0}, @{configuration='Release';buildSucceeded=$true;testsPassed=1;testsFailed=0;testsSkipped=0}) }
    $evidence | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $assets 'release-validation.json') -Encoding utf8NoBOM
    $env:GH_TOKEN = 'isolated-test-no-network'
    $global:CloudInletReleaseTestState = @{ exists=$false; draft=$true; assets=[Collections.Generic.List[object]]::new(); uploads=0; publications=0; lookups=0; byId=0; creations=0; starterDeletes=0; blockFreshList=$true; interruptAfter=2; expectedRevision=$revision; expectedAssetCount=8 }
    function global:gh {
        $arguments = @($args)
        $state = $global:CloudInletReleaseTestState
        $global:LASTEXITCODE = 0
        if ($arguments[0] -ceq 'api' -and $arguments[1] -ceq 'repos/TahsinFaiyaz30/CloudInlet/releases/tags/v1.0.0') {
            $state.lookups++
            if (!$state.exists -or $state.draft) { $global:LASTEXITCODE = 1; return }
            @{ id=42;tag_name='v1.0.0';draft=$state.draft;body=$state.body;assets=@($state.assets) } | ConvertTo-Json -Depth 6 -Compress
        } elseif ($arguments[0] -ceq 'api' -and $arguments[1] -ceq 'repos/TahsinFaiyaz30/CloudInlet/releases/42' -and $arguments -contains 'PATCH') {
            Assert-True ($state.assets.Count -eq $state.expectedAssetCount -and $arguments -contains 'draft=false' -and $arguments -contains 'make_latest=true') 'Publication by release ID occurs only after the complete expected canonical inventory, including the optional Store group, has been uploaded.'
            $state.draft = $false; $state.publications++
            @{ id=42;tag_name='v1.0.0';draft=$false;body=$state.body;published_at='2026-10-05T00:00:00Z';assets=@($state.assets) } | ConvertTo-Json -Depth 6 -Compress
        } elseif ($arguments[0] -ceq 'api' -and $arguments[1] -ceq 'repos/TahsinFaiyaz30/CloudInlet/releases/42') {
            $state.byId++
            @{ id=42;tag_name='v1.0.0';draft=$state.draft;body=$state.body;assets=@($state.assets) } | ConvertTo-Json -Depth 6 -Compress
        } elseif ($arguments[0] -ceq 'api' -and $arguments[1] -ceq 'repos/TahsinFaiyaz30/CloudInlet/releases?per_page=100') {
            Assert-True ($arguments -contains '--slurp') 'Release lookup must parse all paginated JSON pages safely.'
            if ($state.exists -and $state.blockFreshList) { throw 'A fresh draft is not available through the release list yet.' }
            if ($state.exists) { '[[' + (@{id=42;tag_name='v1.0.0';draft=$state.draft;body=$state.body;assets=@($state.assets)} | ConvertTo-Json -Depth 6 -Compress) + ']]' }
            else { '[[]]' }
        } elseif ($arguments[0] -ceq 'api' -and $arguments[1] -ceq 'repos/TahsinFaiyaz30/CloudInlet/releases' -and $arguments -contains 'POST') {
            $requestPath = $arguments[[Array]::IndexOf($arguments, '--input') + 1]
            $request = Get-Content -LiteralPath $requestPath -Raw | ConvertFrom-Json
            Assert-True ($request.draft -and !$request.prerelease -and $request.tag_name -ceq 'v1.0.0' -and $request.target_commitish -ceq $state.expectedRevision -and !$request.generate_release_notes -and $request.body -match 'SHA-256' -and $request.body -match 'Reliability') 'Creation requests an unpublished exact-source release with curated categories, checksums and no appended generic notes.'
            $state.exists = $true; $state.body = $request.body; $state.creations++
            @{ id=42;tag_name='v1.0.0';draft=$true;body=$state.body;assets=@($state.assets) } | ConvertTo-Json -Depth 6 -Compress
        } elseif ($arguments[0] -ceq 'api' -and $arguments[1].StartsWith('https://uploads.github.com/repos/TahsinFaiyaz30/CloudInlet/releases/42/assets?name=', [StringComparison]::Ordinal)) {
            $file = Get-Item -LiteralPath $arguments[[Array]::IndexOf($arguments, '--input') + 1]
            if ($state.interruptAfter -gt 0 -and $state.uploads -eq $state.interruptAfter) {
                $state.assets.Add(@{id=123; name=$file.Name; size=0; digest=$null; state='starter'})
                throw 'Simulated interrupted draft upload.'
            }
            Assert-True ($arguments -contains 'POST' -and $arguments -contains 'Content-Type: application/octet-stream' -and $arguments[1].EndsWith([Uri]::EscapeDataString($file.Name), [StringComparison]::Ordinal)) 'Binary assets upload to the authoritative release ID with the exact encoded file name.'
            $state.assets.Add(@{ name=$file.Name;size=$file.Length;digest=('sha256:' + (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant());state='uploaded' })
            $state.uploads++
        } elseif ($arguments[0] -ceq 'api' -and $arguments[1] -ceq 'repos/TahsinFaiyaz30/CloudInlet/releases/assets/123' -and $arguments -contains 'DELETE') {
            $starter = @($state.assets | Where-Object { $_.id -eq 123 })
            Assert-True ($state.draft -and $starter.Count -eq 1 -and $starter[0].state -ceq 'starter' -and $starter[0].size -eq 0) 'Recovery deletes only a zero-byte incomplete upload on the unpublished draft.'
            [void]$state.assets.Remove($starter[0]); $state.starterDeletes++
        } else { throw 'Unexpected gh invocation in isolated tests. Network access is forbidden.' }
    }
    $renderedNotesPath = Join-Path $assets 'release-notes.md'
    $renderArguments = @{ Version='1.0.0'; AssetDirectory=$assets; RepositoryRoot=$fixture; ExpectedRevision=$revision; OutputPath=$renderedNotesPath }
    & (Join-Path $PSScriptRoot 'generate-release-notes.ps1') @renderArguments | Out-Null
    $renderedNotes = Get-Content -LiteralPath $renderedNotesPath -Raw
    Assert-True ($renderedNotes.IndexOf('### Release (x64)') -ge 0 -and $renderedNotes.IndexOf('### Debug (x64)') -gt $renderedNotes.IndexOf('### Release (x64)') -and !$renderedNotes.Contains('| Architecture |')) 'Release and Debug use stacked architecture headings without a repeated architecture column.'
    Assert-True ($renderedNotes.Contains('Reliability') -and $renderedNotes.Contains("/commit/$featureRevision") -and $renderedNotes.Contains('/compare/v0.9.0...v1.0.0')) 'Curated categories are chosen for actual changes and link the relevant commit plus the complete comparison.'
    foreach ($asset in $manifest.assets) {
        Assert-True ($renderedNotes.Contains($asset.sha256) -and $renderedNotes.Contains($asset.fileName)) 'Every Release and Debug package has its exact filename link and full copyable final SHA-256.'
    }
    Assert-True ($renderedNotes.Contains('Get-FileHash') -and $renderedNotes.Contains((Get-FileHash -LiteralPath (Join-Path $assets 'SHA256SUMS.txt') -Algorithm SHA256).Hash.ToLowerInvariant())) 'Verification instructions and the checksum index digest are included in the body.'
    Assert-Rejected { & (Join-Path $PSScriptRoot 'generate-release-notes.ps1') @renderArguments -NotesPath (Join-Path $workspace 'missing-notes.json') } 'Missing curated notes cannot silently generate generic release text.' 'Curated release notes are missing'
    $invalidNotesPath = Join-Path $workspace 'invalid-notes.json'
    $baselineRevision = (& git -C $fixture rev-parse v0.9.0).Trim()
    foreach ($scenario in @('WrongVersion', 'OutsideRange', 'NoCommit', 'EmptyCategory', 'UnfinishedText', 'OverlongStoreSummary')) {
        $invalidNotes = $notesSource | ConvertTo-Json -Depth 8 | ConvertFrom-Json
        switch ($scenario) {
            'WrongVersion' { $invalidNotes.version = '1.0.1' }
            'OutsideRange' { $invalidNotes.categories[0].items[0].commits = @($baselineRevision) }
            'NoCommit' { $invalidNotes.categories[0].items[0].commits = @() }
            'EmptyCategory' { $invalidNotes.categories[0].items = @() }
            'UnfinishedText' { $invalidNotes.summary = 'TODO release summary' }
            'OverlongStoreSummary' { $invalidNotes.summary = 'x' * 1500 }
        }
        $invalidNotes | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $invalidNotesPath -Encoding utf8NoBOM
        Assert-Rejected { & (Join-Path $PSScriptRoot 'generate-release-notes.ps1') @renderArguments -NotesPath $invalidNotesPath } "Invalid curated release notes $scenario are rejected."
    }
    $checksumPath = Join-Path $assets 'SHA256SUMS.txt'
    $checksumBytes = [IO.File]::ReadAllBytes($checksumPath)
    ('0' * 64) + '  unpublished-internal.json' | Add-Content -LiteralPath $checksumPath -Encoding ascii
    try {
        Assert-Rejected { & (Join-Path $PSScriptRoot 'generate-release-notes.ps1') @renderArguments } 'Rendered checksums reject internal or unknown public download entries.' 'SHA256SUMS.txt'
    } finally { [IO.File]::WriteAllBytes($checksumPath, $checksumBytes) }
    $sourceNotesBytes = [IO.File]::ReadAllBytes($notesSourcePath)
    Remove-Item -LiteralPath $notesSourcePath
    try {
        Assert-Rejected { & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision } 'Removing required curated source notes blocks publication before tag creation.' 'clean tracked source tree'
    } finally { [IO.File]::WriteAllBytes($notesSourcePath, $sourceNotesBytes) }
    Assert-True ($global:CloudInletReleaseTestState.creations -eq 0 -and $global:CloudInletReleaseTestState.uploads -eq 0 -and @(& git -C $fixture tag --list v1.0.0).Count -eq 0 -and @(& git -C $fixture ls-remote --tags origin refs/tags/v1.0.0).Count -eq 0) 'Failed release-note validation has no local tag, remote tag or GitHub mutation.'
    Assert-Rejected { & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision } 'An interrupted upload leaves a private draft.' 'Simulated interrupted draft upload'
    Assert-True ($global:CloudInletReleaseTestState.draft -and $global:CloudInletReleaseTestState.uploads -eq 2 -and $global:CloudInletReleaseTestState.publications -eq 0) 'Incomplete assets remain unpublished.'
    Assert-True ($global:CloudInletReleaseTestState.creations -eq 1) 'A newly created draft uses the creation response without querying an unavailable list or tag endpoint.'
    Assert-True (@(Get-ChildItem -LiteralPath $assets -Filter '.release-create-*.json').Count -eq 0) 'The temporary release creation request is removed after creation.'
    $global:CloudInletReleaseTestState.interruptAfter = 0
    $global:CloudInletReleaseTestState.blockFreshList = $false
    $url = & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision
    Assert-True ($url -ceq 'https://github.com/TahsinFaiyaz30/CloudInlet/releases/tag/v1.0.0' -and $global:CloudInletReleaseTestState.uploads -eq 8 -and $global:CloudInletReleaseTestState.publications -eq 1) 'A complete release creates one draft, uploads the verified canonical inventory, and publishes once.'
    Assert-True ($global:CloudInletReleaseTestState.starterDeletes -eq 1) 'An interrupted starter asset is recovered before retrying its exact file.'
    Assert-True ($global:CloudInletReleaseTestState.byId -ge 1) 'Draft integrity uses the release ID when the tag endpoint returns 404.'
    & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision | Out-Null
    Assert-True ($global:CloudInletReleaseTestState.uploads -eq 8 -and $global:CloudInletReleaseTestState.publications -eq 1) 'Re-running a published identical release never replaces or re-uploads bytes.'
    $publishedBody = $global:CloudInletReleaseTestState.body
    $global:CloudInletReleaseTestState.body += ' Unexpected manual edit.'
    Assert-Rejected { & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision } 'A changed public release body is not silently overwritten.' 'existing release notes differ'
    Assert-True ($global:CloudInletReleaseTestState.uploads -eq 8 -and $global:CloudInletReleaseTestState.publications -eq 1 -and $global:CloudInletReleaseTestState.body.EndsWith(' Unexpected manual edit.')) 'A notes mismatch makes no public release mutation.'
    $global:CloudInletReleaseTestState.body = $publishedBody
    $global:CloudInletReleaseTestState.assets[0].digest = 'sha256:' + ('0' * 64)
    Assert-Rejected { & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision } 'Different remote bytes are rejected rather than clobbered.'
    Assert-True ($global:CloudInletReleaseTestState.uploads -eq 8) 'Immutable mismatch performs no asset replacement.'
    Assert-True ($global:CloudInletReleaseTestState.starterDeletes -eq 1) 'Different uploaded bytes are never deleted during recovery.'

    # Exercise the same optional group emitted by the Store workflow and merged into
    # the publisher's asset folder. This separate mock release preserves the original
    # desktop-only publication, retry and immutability coverage above.
    $storeBase = 'CloudInlet-1.0.0-win-x64-release-store'
    $storeNames = @("$storeBase.msix", "$storeBase.msixupload", "$storeBase-package-info.json")
    $storeMetadata = @{
        version='1.0.0'; sourceRevision=$revision; localValidationIdentity=$false
        packageIdentityName='Production.Identity'; resourceIndexName='Production.Identity'; publisher='CN=Production'; signed=$false
        msix="$storeBase.msix"; msixupload="$storeBase.msixupload"
    }
    [IO.File]::WriteAllText((Join-Path $assets $storeNames[0]), 'isolated production Store package')
    [IO.File]::WriteAllText((Join-Path $assets $storeNames[1]), 'isolated production Store upload')
    $storeMetadataPath = Join-Path $assets $storeNames[2]
    $storeMetadata | ConvertTo-Json | Set-Content -LiteralPath $storeMetadataPath -Encoding utf8NoBOM
    & (Join-Path $PSScriptRoot 'generate-update-manifest.ps1') -Version '1.0.0' -AssetDirectory $assets | Out-Null
    $manifest = Get-Content -LiteralPath (Join-Path $assets 'updates-v2.json') -Raw | ConvertFrom-Json
    Assert-True ($manifest.assets.Count -eq 6 -and !($manifest.assets.fileName -match 'store|msix')) 'Optional Store packages never become desktop updater choices.'
    $checksumInventory = @(Get-Content -LiteralPath (Join-Path $assets 'SHA256SUMS.txt'))
    Assert-True ($checksumInventory.Count -eq 8) 'Checksums cover only the six desktop packages, public MSIX and schema 2.'
    foreach ($name in $storeNames) {
        $hashLine = (Get-FileHash -LiteralPath (Join-Path $assets $name) -Algorithm SHA256).Hash.ToLowerInvariant() + '  ' + $name
        Assert-True (($checksumInventory -ccontains $hashLine) -eq ($name -ceq "$storeBase.msix")) 'Only the public MSIX appears in checksums; Partner Center upload and metadata remain internal.'
    }
    $global:CloudInletReleaseTestState = @{ exists=$false; draft=$true; assets=[Collections.Generic.List[object]]::new(); uploads=0; publications=0; lookups=0; byId=0; creations=0; starterDeletes=0; blockFreshList=$true; interruptAfter=0; expectedRevision=$revision; expectedAssetCount=9 }
    foreach ($name in $storeNames) {
        $path = Join-Path $assets $name
        $bytes = [IO.File]::ReadAllBytes($path)
        Remove-Item -LiteralPath $path
        try {
            Assert-Rejected { & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision } "Missing optional Store group member $name blocks publication." 'Store release assets must include'
        } finally { [IO.File]::WriteAllBytes($path, $bytes) }
    }
    foreach ($mismatch in @(
        @{field='version'; value='1.0.1'},
        @{field='sourceRevision'; value=('0' * 40)},
        @{field='localValidationIdentity'; value=$true},
        @{field='msix'; value='other-package.msix'},
        @{field='msixupload'; value='other-package.msixupload'}
    )) {
        $changedMetadata = $storeMetadata.Clone()
        $changedMetadata[$mismatch.field] = $mismatch.value
        $changedMetadata | ConvertTo-Json | Set-Content -LiteralPath $storeMetadataPath -Encoding utf8NoBOM
        try {
            Assert-Rejected { & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision } "Mismatched Store metadata $($mismatch.field) blocks publication." 'Store package metadata'
        } finally { $storeMetadata | ConvertTo-Json | Set-Content -LiteralPath $storeMetadataPath -Encoding utf8NoBOM }
    }
    $unknown = Join-Path $assets 'CloudInlet-1.0.0-win-x64-release-unexpected.zip'
    [IO.File]::WriteAllText($unknown, 'unexpected canonical-looking payload')
    try {
        Assert-Rejected { & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision } 'Unexpected canonical-looking payloads cannot hide among optional Store assets.' 'unexpected asset inventory'
    } finally { Remove-Item -LiteralPath $unknown }
    $storePackagePath = Join-Path $assets $storeNames[0]
    $storePackageBytes = [IO.File]::ReadAllBytes($storePackagePath)
    [IO.File]::WriteAllBytes($storePackagePath, [byte[]]::new(0))
    try {
        Assert-Rejected { & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision } 'Empty optional Store payloads block publication.' 'Invalid release payload'
    } finally { [IO.File]::WriteAllBytes($storePackagePath, $storePackageBytes) }
    Assert-True ($global:CloudInletReleaseTestState.creations -eq 0 -and $global:CloudInletReleaseTestState.uploads -eq 0 -and $global:CloudInletReleaseTestState.publications -eq 0) 'Invalid Store inventories are rejected before any GitHub release mutation.'
    $url = & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision
    Assert-True ($url -ceq 'https://github.com/TahsinFaiyaz30/CloudInlet/releases/tag/v1.0.0' -and $global:CloudInletReleaseTestState.uploads -eq 9 -and $global:CloudInletReleaseTestState.publications -eq 1) 'A complete optional Store group publishes exactly nine immutable public assets.'
    Assert-True (@($global:CloudInletReleaseTestState.assets | Where-Object { $_.name -cin $storeNames }).Count -eq 1 -and @($global:CloudInletReleaseTestState.assets | Where-Object { $_.name -ceq "$storeBase.msix" }).Count -eq 1) 'Only production MSIX from the validated Store group becomes a public asset.'
    & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision | Out-Null
    Assert-True ($global:CloudInletReleaseTestState.uploads -eq 9 -and $global:CloudInletReleaseTestState.publications -eq 1) 'Repeating an identical Store-enabled release does not replace or re-upload bytes.'
    $publishedStore = @($global:CloudInletReleaseTestState.assets | Where-Object { $_.name -ceq "$storeBase.msix" })[0]
    $publishedStore.digest = 'sha256:' + ('0' * 64)
    Assert-Rejected { & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision } 'Published Store package bytes are immutable too.' 'existing release asset differs'
    Assert-True ($global:CloudInletReleaseTestState.uploads -eq 9 -and $global:CloudInletReleaseTestState.starterDeletes -eq 0 -and $global:CloudInletReleaseTestState.publications -eq 1) 'A Store digest mismatch performs no upload, deletion or publication.'

    # Mirror the actual merged workflow payload: each desktop job retains three
    # packages, two installer checksum sidecars and its per-flavor validation.
    # Store contributes its three-file group; the workflow creates the combined
    # validation record before the publisher generates the feed and checksums.
    $installerAssets = @($manifest.assets | Where-Object { $_.installerKind -cin @('Exe', 'Msi') })
    $sidecarNames = @($installerAssets | ForEach-Object { $_.fileName + '.sha256' })
    foreach ($installer in $installerAssets) {
        ($installer.sha256 + '  ' + $installer.fileName) | Set-Content -LiteralPath (Join-Path $assets ($installer.fileName + '.sha256')) -Encoding ascii
    }
    foreach ($configuration in $evidence.configurations) {
        $flavorEvidence = $configuration.Clone()
        $flavorEvidence.version = '1.0.0'
        $flavorEvidence.sourceRevision = $revision
        $flavorEvidence | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $assets ($configuration.configuration + '-build-validation.json')) -Encoding utf8NoBOM
    }
    $combinedEvidence = Get-Content -LiteralPath (Join-Path $assets 'release-validation.json') -Raw | ConvertFrom-Json
    $debugEvidence = Get-Content -LiteralPath (Join-Path $assets 'Debug-build-validation.json') -Raw | ConvertFrom-Json
    $releaseEvidence = Get-Content -LiteralPath (Join-Path $assets 'Release-build-validation.json') -Raw | ConvertFrom-Json
    Assert-True ($combinedEvidence.configurations.Count -eq 2 -and $debugEvidence.configuration -ceq 'Debug' -and $releaseEvidence.configuration -ceq 'Release') 'Combined release evidence remains distinct from both flavor records on case-insensitive Windows filesystems.'
    & (Join-Path $PSScriptRoot 'generate-update-manifest.ps1') -Version '1.0.0' -AssetDirectory $assets | Out-Null
    $manifest = Get-Content -LiteralPath (Join-Path $assets 'updates-v2.json') -Raw | ConvertFrom-Json
    Assert-True ($installerAssets.Count -eq 4 -and $manifest.assets.Count -eq 6 -and @((Get-ChildItem -LiteralPath $assets -File)).Count -eq 19) 'The complete workflow fixture retains packages, sidecars, Store group, validation, schema 2, checksums and rendered notes.'
    $checksumInventory = @(Get-Content -LiteralPath (Join-Path $assets 'SHA256SUMS.txt'))
    Assert-True ($checksumInventory.Count -eq 8) 'Workflow checksums contain only the public six desktop packages, Store MSIX and updater feed.'
    foreach ($name in $sidecarNames) {
        $hashLine = (Get-FileHash -LiteralPath (Join-Path $assets $name) -Algorithm SHA256).Hash.ToLowerInvariant() + '  ' + $name
        Assert-True ($checksumInventory -cnotcontains $hashLine) 'Installer sidecars are validated internally and excluded from the public checksum inventory.'
    }
    $global:CloudInletReleaseTestState = @{ exists=$false; draft=$true; assets=[Collections.Generic.List[object]]::new(); uploads=0; publications=0; lookups=0; byId=0; creations=0; starterDeletes=0; blockFreshList=$true; interruptAfter=0; expectedRevision=$revision; expectedAssetCount=9 }
    $debugEvidencePath = Join-Path $assets 'Debug-build-validation.json'
    $debugEvidenceBytes = [IO.File]::ReadAllBytes($debugEvidencePath)
    Remove-Item -LiteralPath $debugEvidencePath
    try {
        Assert-Rejected { & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision } 'A partial per-flavor validation group blocks publication even though it is internal.' 'Build validation records must include both'
    } finally { [IO.File]::WriteAllBytes($debugEvidencePath, $debugEvidenceBytes) }
    $staleEvidence = [Text.Encoding]::UTF8.GetString($debugEvidenceBytes) | ConvertFrom-Json
    $staleEvidence.sourceRevision = '0' * 40
    $staleEvidence | ConvertTo-Json | Set-Content -LiteralPath $debugEvidencePath -Encoding utf8NoBOM
    try {
        Assert-Rejected { & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision } 'Internal build evidence from another revision cannot authorize publication.' 'Per-flavor release validation'
    } finally { [IO.File]::WriteAllBytes($debugEvidencePath, $debugEvidenceBytes) }
    foreach ($name in $sidecarNames) {
        $path = Join-Path $assets $name
        $bytes = [IO.File]::ReadAllBytes($path)
        Remove-Item -LiteralPath $path
        try {
            Assert-Rejected { & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision } "Missing installer checksum sidecar $name blocks publication." 'Installer checksum sidecars must include'
        } finally { [IO.File]::WriteAllBytes($path, $bytes) }
    }
    $installer = $installerAssets[0]
    $sidecarPath = Join-Path $assets ($installer.fileName + '.sha256')
    $sidecarBytes = [IO.File]::ReadAllBytes($sidecarPath)
    foreach ($invalidSidecar in @((('0' * 64) + '  ' + $installer.fileName), ($installer.sha256 + '  wrong-installer.exe'))) {
        $invalidSidecar | Set-Content -LiteralPath $sidecarPath -Encoding ascii
        try {
            Assert-Rejected { & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision } 'An installer sidecar must contain the exact current package hash and filename.' 'Installer checksum sidecar does not match'
        } finally { [IO.File]::WriteAllBytes($sidecarPath, $sidecarBytes) }
    }
    $installerPath = Join-Path $assets $installer.fileName
    $installerBytes = [IO.File]::ReadAllBytes($installerPath)
    [IO.File]::AppendAllText($installerPath, ' changed final installer bytes')
    try {
        Assert-Rejected { & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision } 'Changing installer bytes after creating sidecars cannot publish stale hashes, including after signing.' 'Installer checksum sidecar does not match'
    } finally { [IO.File]::WriteAllBytes($installerPath, $installerBytes) }
    $unknownSidecar = Join-Path $assets 'CloudInlet-1.0.0-win-x64-release-portable.zip.sha256'
    [IO.File]::WriteAllText($unknownSidecar, 'unexpected checksum sidecar')
    try {
        Assert-Rejected { & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision } 'Allowing known installer sidecars does not admit extra checksum files.' 'unexpected asset inventory'
    } finally { Remove-Item -LiteralPath $unknownSidecar }
    Assert-True ($global:CloudInletReleaseTestState.creations -eq 0 -and $global:CloudInletReleaseTestState.uploads -eq 0 -and $global:CloudInletReleaseTestState.publications -eq 0) 'Malformed workflow sidecars are rejected before any GitHub release mutation.'
    $url = & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision
    Assert-True ($url -ceq 'https://github.com/TahsinFaiyaz30/CloudInlet/releases/tag/v1.0.0' -and $global:CloudInletReleaseTestState.uploads -eq 9 -and $global:CloudInletReleaseTestState.publications -eq 1) 'The actual Store-enabled workflow inventory publishes exactly nine immutable public assets.'
    Assert-True (@($global:CloudInletReleaseTestState.assets | Where-Object { $_.name -cin $sidecarNames }).Count -eq 0 -and @($global:CloudInletReleaseTestState.assets | Where-Object { $_.name -cin @('release-validation.json', 'Debug-build-validation.json', 'Release-build-validation.json', 'release-notes.md') }).Count -eq 0) 'Installer sidecars, release notes and all validation records stay internal.'
    & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision | Out-Null
    Assert-True ($global:CloudInletReleaseTestState.uploads -eq 9 -and $global:CloudInletReleaseTestState.publications -eq 1) 'Repeating the real workflow inventory never replaces or re-uploads published bytes.'
    $publishedChecksums = @($global:CloudInletReleaseTestState.assets | Where-Object { $_.name -ceq 'SHA256SUMS.txt' })[0]
    $publishedChecksums.digest = 'sha256:' + ('0' * 64)
    Assert-Rejected { & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision } 'The public checksum index remains immutable.' 'existing release asset differs'
    Assert-True ($global:CloudInletReleaseTestState.uploads -eq 9 -and $global:CloudInletReleaseTestState.starterDeletes -eq 0 -and $global:CloudInletReleaseTestState.publications -eq 1) 'A remote checksum mismatch performs no upload, deletion or publication.'

    $savedStoreFiles = @{}
    foreach ($name in $storeNames) {
        $path = Join-Path $assets $name
        $savedStoreFiles[$name] = [IO.File]::ReadAllBytes($path)
        Remove-Item -LiteralPath $path
    }
    try {
        $global:CloudInletReleaseTestState = @{ exists=$false; draft=$true; assets=[Collections.Generic.List[object]]::new(); uploads=0; publications=0; lookups=0; byId=0; creations=0; starterDeletes=0; blockFreshList=$true; interruptAfter=0; expectedRevision=$revision; expectedAssetCount=8 }
        $url = & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision
        Assert-True ($url -ceq 'https://github.com/TahsinFaiyaz30/CloudInlet/releases/tag/v1.0.0' -and $global:CloudInletReleaseTestState.uploads -eq 8 -and $global:CloudInletReleaseTestState.publications -eq 1) 'The same desktop workflow without Store publishes eight verified public assets.'
    } finally {
        foreach ($name in $storeNames) { [IO.File]::WriteAllBytes((Join-Path $assets $name), $savedStoreFiles[$name]) }
    }
    # Exercise the version-bump release gate in its own clone so no fixture
    # publication state or retained immutable tag needs to be rewritten.
    $bumpFixture = Join-Path $workspace 'bump-source'
    Invoke-TestGit -Arguments @('clone', '--quiet', $fixture, $bumpFixture)
    Invoke-TestGit -Arguments @('-C', $bumpFixture, 'config', 'user.name', 'CloudInlet release tests')
    Invoke-TestGit -Arguments @('-C', $bumpFixture, 'config', 'user.email', 'release-tests@example.invalid')
    $beforeBumpRevision = (& git -C $bumpFixture rev-parse HEAD).Trim()
    $beforeBumpVersion = Get-Content -LiteralPath (Join-Path $bumpFixture 'version.json') -Raw
    Assert-Rejected { & (Join-Path $PSScriptRoot 'bump-version.ps1') -RepositoryRoot $bumpFixture -Version '1.0.1' -Commit } 'A committed version bump requires reviewed next-release notes first.' 'Prepare and commit docs/releases/1.0.1.json'
    Assert-True ((Get-Content -LiteralPath (Join-Path $bumpFixture 'version.json') -Raw) -ceq $beforeBumpVersion -and (& git -C $bumpFixture rev-parse HEAD).Trim() -ceq $beforeBumpRevision) 'Missing next-release notes leave both the version file and commit unchanged.'
    Invoke-TestGit -Arguments @('-C', $bumpFixture, 'commit', '--quiet', '--allow-empty', '-m', 'Fix a transfer recovery fixture')
    $nextNotes = $notesSource | ConvertTo-Json -Depth 8 | ConvertFrom-Json
    $nextNotes.version = '1.0.1'
    $nextNotes.previousTag = 'v1.0.0'
    $nextNotes.categories[0].items[0].commits = @((& git -C $bumpFixture rev-parse HEAD).Trim())
    $nextNotes | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $bumpFixture 'docs/releases/1.0.1.json') -Encoding utf8NoBOM
    Invoke-TestGit -Arguments @('-C', $bumpFixture, 'add', 'docs/releases/1.0.1.json')
    Invoke-TestGit -Arguments @('-C', $bumpFixture, 'commit', '--quiet', '-m', 'Describe the next release changes before its version bump')
    & (Join-Path $PSScriptRoot 'bump-version.ps1') -RepositoryRoot $bumpFixture -Version '1.0.1' -Commit | Out-Null
    $bumped = & (Join-Path $PSScriptRoot 'get-release-version.ps1') -RepositoryRoot $bumpFixture
    Assert-True ($bumped.version -ceq '1.0.1' -and @(& git -C $bumpFixture status --porcelain).Count -eq 0) 'Committed, validated notes permit a clean version-bump commit without manual release-page editing.'
    Invoke-TestGit -Arguments @('-C', $fixture, 'commit', '--quiet', '--allow-empty', '-m', 'Simulate newer main while release is building')
    Invoke-TestGit -Arguments @('-C', $fixture, 'push', '--quiet', 'origin', 'main')
    Invoke-TestGit -Arguments @('-C', $fixture, 'checkout', '--quiet', '--detach', $revision)
    Assert-Rejected { & (Join-Path $PSScriptRoot 'publish-github-release.ps1') -RepositoryRoot $fixture -AssetDirectory $assets -ExpectedRevision $revision } 'A superseded CI source cannot publish over newer main.'
    Remove-Item Function:/global:gh
    $env:CLOUDINLET_STORE_CLIENT_SECRET = $null
    Assert-Rejected { & (Join-Path $PSScriptRoot 'submit-store-package.ps1') -PackagePath (Join-Path $workspace 'absent.msix') } 'Unconfigured Store publishing stops before authentication or mutation.'
    Assert-Rejected { & (Join-Path $PSScriptRoot 'build-store-package.ps1') -AppFolder $workspace -Version '1.0.0' -OutputDirectory (Join-Path $workspace 'store') -PackageIdentityName '' -Publisher '' -PublisherDisplayName '' } 'Missing Partner Center identity cannot silently produce a production Store package.'
    Assert-Rejected { & (Join-Path $PSScriptRoot 'build-store-package.ps1') -AppFolder $workspace -Version '1.0.0' -OutputDirectory (Join-Path $workspace 'store') -LocalValidationIdentity -PackageIdentityName 'Production.Identity' } 'Local sample and production Store identities cannot be mixed.'
    $sampleFolder = Join-Path $workspace 'sample-manifest'
    New-Item -ItemType Directory -Path $sampleFolder | Out-Null
    '<Package><Identity Name="CloudInlet.LocalValidation" Publisher="CN=CloudInlet Local Validation" ProcessorArchitecture="x64" /></Package>' | Set-Content -LiteralPath (Join-Path $sampleFolder 'AppxManifest.xml') -Encoding utf8NoBOM
    $renamedSample = Join-Path $workspace 'production.msix'
    [IO.Compression.ZipFile]::CreateFromDirectory($sampleFolder, $renamedSample)
    $env:CLOUDINLET_STORE_CLIENT_SECRET = 'fixture-not-a-credential'
    Assert-Rejected {
        & (Join-Path $PSScriptRoot 'submit-store-package.ps1') -PackagePath $renamedSample -ApplicationId 'ABC123456789' -TenantId '11111111-1111-1111-1111-111111111111' -ClientId '22222222-2222-2222-2222-222222222222' -PackageIdentityName 'Production.Identity' -Publisher 'CN=Production'
    } 'Renaming a local Store sample cannot bypass the actual embedded identity check.' '^Provide the production Store package matching'

    $expectedNotes = & (Join-Path $PSScriptRoot 'generate-release-notes.ps1') -Version '1.0.0' -RepositoryRoot $fixture -ExpectedRevision $revision -StoreListing
    Assert-True ($expectedNotes.StartsWith('Version 1.0.0') -and $expectedNotes.Contains($notesSource.summary) -and $expectedNotes.Contains('• Recover interrupted transfers safely.') -and $expectedNotes.EndsWith('/releases/tag/v1.0.0')) 'Store customers see the tagged version, summary, complete changes and full changelog link.'
    $longNotes = $notesSource | ConvertTo-Json -Depth 8 | ConvertFrom-Json -AsHashtable
    $longNotes.summary = 'Summary from later main.'
    $longNotes.categories[0].items = @(@{ text=('a' * 1500); commits=@($featureRevision) }, @{ text='A small change that fits.'; commits=@($featureRevision) })
    $longNotes.categories += @{ title='Build details'; collapsed=$true; items=@(@{ text='Internal detail.'; commits=@($featureRevision) }) }
    $longNotes | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $notesSourcePath -Encoding utf8NoBOM
    Invoke-TestGit -Arguments @('-C', $fixture, 'commit', '-qam', 'Exercise long and collapsed Store note sections')
    $preview = & (Join-Path $PSScriptRoot 'generate-release-notes.ps1') -Version '1.0.0' -RepositoryRoot $fixture -ExpectedRevision (git -C $fixture rev-parse HEAD) -StoreListing
    Assert-True ($preview.Length -le 1500 -and $preview.Contains('A small change that fits.') -and !$preview.Contains('aaaa') -and !$preview.Contains('Internal detail.') -and $preview.EndsWith('/releases/tag/v1.0.0')) 'Store rendering skips oversized or collapsed items and preserves short complete bullets and the release link.'

    # A message handler replaces HTTPS transport so the complete Store request graph can be tested without credentials or network access.
    if (!('CloudInlet.ReleaseTests.StoreHandler' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
namespace CloudInlet.ReleaseTests {
    public sealed class StoreHandler : HttpMessageHandler {
        public string Scenario = "Success";
        public int RootGets, Creates, Updates, Uploads, Commits, StatusGets;
        public string UpdatedJson = "";
        public string Snapshot, PublishedJson;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) {
            var uri = request.RequestUri;
            string json = "{}";
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (uri.Host == "login.microsoftonline.com") json = "{\"access_token\":\"fixture-bearer\"}";
            else if (uri.Host == "fixture.blob.core.windows.net") Uploads++;
            else if (uri.Host != "manage.devcenter.microsoft.com") throw new InvalidOperationException("Test attempted an unexpected network destination.");
            else if (request.Method == HttpMethod.Get && uri.AbsolutePath.EndsWith("/ABC123456789")) {
                RootGets++;
                if (Scenario == "LongCooldown" || Scenario == "LongDateCooldown") {
                    response.StatusCode = (HttpStatusCode)429;
                    response.Headers.RetryAfter = Scenario == "LongDateCooldown"
                        ? new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddSeconds(120))
                        : new RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
                } else json = Scenario == "Pending" ? "{\"pendingApplicationSubmission\":{\"id\":\"1\"}}" : "{\"lastPublishedApplicationSubmission\":{\"id\":\"122\"}}";
            } else if (request.Method == HttpMethod.Get && uri.AbsolutePath.EndsWith("/submissions/122")) {
                json = PublishedJson ?? Snapshot.Replace("SUBMISSIONID", "122");
            } else if (request.Method == HttpMethod.Post && uri.AbsolutePath.EndsWith("/submissions")) {
                Creates++;
                if (Scenario == "Mutation503") response.StatusCode = HttpStatusCode.ServiceUnavailable;
                else json = Snapshot.Replace("SUBMISSIONID", "123");
            } else if (request.Method == HttpMethod.Put && uri.AbsolutePath.EndsWith("/submissions/123")) {
                Updates++;
                UpdatedJson = request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            } else if (request.Method == HttpMethod.Get && uri.AbsolutePath.EndsWith("/submissions/123")) {
                json = Scenario == "StaleReadback" ? Snapshot.Replace("SUBMISSIONID", "123") : UpdatedJson;
            } else if (request.Method == HttpMethod.Post && uri.AbsolutePath.EndsWith("/commit")) Commits++;
            else if (request.Method == HttpMethod.Get && uri.AbsolutePath.EndsWith("/status")) { StatusGets++; json = "{\"status\":\"Certification\"}"; }
            else throw new InvalidOperationException("Unexpected Store test request.");
            response.Content = new StringContent(json);
            return Task.FromResult(response);
        }
    }
}
'@
    }
    '<Package><Identity Name="Production.Identity" Publisher="CN=Production" ProcessorArchitecture="x64" Version="1.0.0.0" /></Package>' | Set-Content -LiteralPath (Join-Path $sampleFolder 'AppxManifest.xml') -Encoding utf8NoBOM
    $productionFixture = Join-Path $workspace 'matching-production.msix'
    [IO.Compression.ZipFile]::CreateFromDirectory($sampleFolder, $productionFixture)
    function New-StoreHandler([string]$Version = '0.9.0.0') {
        $handler = [CloudInlet.ReleaseTests.StoreHandler]::new()
        $handler.Snapshot = @{
            id='SUBMISSIONID'; fileUploadUrl='https://fixture.blob.core.windows.net/package?sig=fixture-sas'; targetPublishMode='Immediate'
            applicationPackages=@(@{ id='999'; fileName='old.msix'; fileStatus='Uploaded'; version=$Version; architecture='X64' })
            listings=@{
                'en-us'=@{ baseListing=@{ description='Existing listing'; releaseNotes='Old notes.' }; platformOverrides=@{ Windows10=@{ releaseNotes='Old platform notes.' }; Windows81=@{ description='Other platform description' } } }
                'en-gb'=@{ baseListing=@{ description='Existing UK listing' } }
                'fr-fr'=@{ baseListing=@{ description='Description'; releaseNotes='Texte français' } }
            }
            notesForCertification='Reviewer instructions'
        } | ConvertTo-Json -Depth 10 -Compress
        return $handler
    }
    $submissionArguments = @{ PackagePath=$productionFixture;RepositoryRoot=$fixture;ApplicationId='ABC123456789';TenantId='11111111-1111-1111-1111-111111111111';ClientId='22222222-2222-2222-2222-222222222222';PackageIdentityName='Production.Identity';Publisher='CN=Production' }
    $handler = New-StoreHandler
    Assert-Rejected { & (Join-Path $PSScriptRoot 'submit-store-package.ps1') @submissionArguments -ExpectedVersion '1.0.1' -HttpHandler $handler } 'A mismatched release version is rejected before contacting Partner Center.' 'selected release version'
    $result = & (Join-Path $PSScriptRoot 'submit-store-package.ps1') @submissionArguments -ExpectedVersion '1.0.0' -HttpHandler $handler
    Assert-True ($handler.RootGets -eq 1 -and $handler.Creates -eq 1 -and $handler.Updates -eq 1 -and $handler.Uploads -eq 1 -and $handler.Commits -eq 0 -and $result -match 'Commit was not requested') 'Preparing a Store draft follows the API request graph without committing implicitly.'
    $updated = $handler.UpdatedJson | ConvertFrom-Json
    Assert-True ($updated.targetPublishMode -ceq 'Manual' -and $updated.applicationPackages[0].fileStatus -ceq 'PendingDelete' -and $updated.applicationPackages[1].fileStatus -ceq 'PendingUpload' -and $updated.listings.'en-us'.baseListing.description -ceq 'Existing listing') 'Store updates replace packages while preserving the listing description and explicit publication mode.'
    Assert-True ($updated.listings.'en-us'.baseListing.releaseNotes -ceq $expectedNotes -and $updated.listings.'en-gb'.baseListing.releaseNotes -ceq $expectedNotes -and $updated.listings.'en-us'.platformOverrides.Windows10.releaseNotes -ceq $expectedNotes) 'Existing English locales and explicit platform notes use the released revision even on a newer checkout.'
    Assert-True ($null -eq $updated.listings.'en-us'.platformOverrides.Windows81.releaseNotes -and $updated.listings.'fr-fr'.baseListing.releaseNotes -ceq 'Texte français' -and $updated.notesForCertification -ceq 'Reviewer instructions') 'Inherited platform text, other languages and reviewer instructions are preserved.'
    $handler = New-StoreHandler
    & (Join-Path $PSScriptRoot 'submit-store-package.ps1') @submissionArguments -HttpHandler $handler -CommitSubmission | Out-Null
    Assert-True ($handler.Commits -eq 1 -and $handler.StatusGets -eq 1) 'Explicit submission commits exactly once and confirms processing status.'
    $handler = New-StoreHandler '1.0.0.0'
    & (Join-Path $PSScriptRoot 'submit-store-package.ps1') @submissionArguments -HttpHandler $handler -CommitSubmission | Out-Null
    $metadata = $handler.UpdatedJson | ConvertFrom-Json
    Assert-True ($handler.Uploads -eq 0 -and $handler.Commits -eq 1 -and $metadata.applicationPackages.Count -eq 1 -and $metadata.applicationPackages[0].id -ceq '999' -and $metadata.applicationPackages[0].fileStatus -ceq 'Uploaded') 'A live release with stale notes receives a listing-only submission with the same package.'
    $current = New-StoreHandler '1.0.0.0'
    $metadata.id = '122'
    $metadata.listings.'en-us'.baseListing.releaseNotes = $expectedNotes.ReplaceLineEndings([string][char]10)
    $current.PublishedJson = $metadata | ConvertTo-Json -Depth 10 -Compress
    $result = & (Join-Path $PSScriptRoot 'submit-store-package.ps1') @submissionArguments -HttpHandler $current -CommitSubmission
    Assert-True ($result -match 'already current' -and $current.Creates -eq 0 -and $current.Commits -eq 0) 'Replaying a published, synchronized changelog performs no mutation, including after newline normalization.'
    $handler = New-StoreHandler '1.0.1.0'
    Assert-Rejected { & (Join-Path $PSScriptRoot 'submit-store-package.ps1') @submissionArguments -HttpHandler $handler -CommitSubmission } 'An old release cannot overwrite a later release or its notes.' 'Store already contains newer'
    Assert-True ($handler.Creates -eq 0) 'An older tag cannot open a draft.'
    $handler = New-StoreHandler
    $handler.Scenario = 'StaleReadback'
    Assert-Rejected { & (Join-Path $PSScriptRoot 'submit-store-package.ps1') @submissionArguments -HttpHandler $handler -CommitSubmission } 'A draft with stale notes fails readback.' 'Store draft readback'
    Assert-True ($handler.Updates -eq 1 -and $handler.Uploads -eq 0 -and $handler.Commits -eq 0) 'A failed notes readback stops before upload or certification.'
    foreach ($scenario in @('Pending','Mutation503','LongCooldown','LongDateCooldown')) {
        $handler = New-StoreHandler; $handler.Scenario = $scenario
        Assert-Rejected { & (Join-Path $PSScriptRoot 'submit-store-package.ps1') @submissionArguments -HttpHandler $handler -CommitSubmission } "Store scenario $scenario stops with a controlled error." '^(Partner Center already|Store API returned|Store requested a long)'
        Assert-True ($handler.Creates -le 1 -and $handler.Uploads -eq 0 -and $handler.Commits -eq 0) "Store scenario $scenario performs no duplicate mutation or premature cooldown retry."
    }
    [ordered]@{ assertions=$script:assertions; passed=$true; fixture=$workspace; networkUsed=$false } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $workspace 'results.json') -Encoding utf8NoBOM
    Write-Output "Release automation passed $script:assertions assertions. Fixtures: $workspace"
} finally {
    if (Test-Path Function:/global:gh) { Remove-Item Function:/global:gh }
    Remove-Variable -Name CloudInletReleaseTestState -Scope Global -ErrorAction SilentlyContinue
    $env:GITHUB_OUTPUT = $savedOutput
    $env:GH_TOKEN = $savedToken
    $env:CLOUDINLET_STORE_CLIENT_SECRET = $savedStoreSecret
    $env:CLOUDBAY_STORE_CLIENT_SECRET = $savedLegacyStoreSecret
}
