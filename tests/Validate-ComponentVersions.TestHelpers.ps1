# Shared setup for Validate-ComponentVersions.Tests.ps1.
# Dot-sourced from each Describe block's BeforeAll: Pester 6 runs every
# container in a separate session state, so functions and variables defined
# at file scope are not visible inside It blocks.

$ErrorActionPreference = 'Stop'

$scriptPath = Resolve-Path (Join-Path $PSScriptRoot '..\scripts\omp\validate-component-versions.ps1')
$helpersPath = Resolve-Path (Join-Path $PSScriptRoot '..\scripts\omp\validate-component-versions.helpers.ps1')

# Dot-source the helpers so pure functions such as Compare-WebSharedBinaryIdentity
# can be exercised directly without invoking the full validator.
. $helpersPath

function Write-ValidatorRepoFiles {
    <#
    .SYNOPSIS
    Creates the validator script copies, the fake .csproj project, the module
    definition, and omp-components.json inside RootPath. No git spawn: the
    caller either commits afterwards (New-TemporaryTestRepository) or works on
    a file-copy of a committed template (Copy-ValidatorBaseRepo), which keeps
    the template history.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$RootPath,

        [Parameter(Mandatory = $false)]
        [string]$ComponentMinVersion = '1.0.0',

        [Parameter(Mandatory = $false)]
        [string]$ModuleDefinitionVersion = '1.0.0',

        [Parameter(Mandatory = $false)]
        [string]$SqlContent = 'SELECT 1;',

        [Parameter(Mandatory = $false)]
        [string]$ComponentVersion = '1.0.0',

        [Parameter(Mandatory = $false)]
        [string]$ComponentAppKey = 'test_app',

        [Parameter(Mandatory = $false)]
        [string]$CompatibleArtifactMaxVersion = '',

        [Parameter(Mandatory = $false)]
        [string]$CompatibleArtifactMinVersion = ''
    )

    if (-not (Test-Path -LiteralPath $RootPath -PathType Container)) {
        $null = New-Item -ItemType Directory -Path $RootPath -Force
    }

    # Copy the validator so its $repositoryRoot resolves to the temp repo.
    $ompScriptsDir = Join-Path $RootPath 'scripts\omp'
    $null = New-Item -ItemType Directory -Path $ompScriptsDir -Force
    Copy-Item -LiteralPath $scriptPath -Destination (Join-Path $ompScriptsDir 'validate-component-versions.ps1') -Force
    Copy-Item -LiteralPath $helpersPath -Destination (Join-Path $ompScriptsDir 'validate-component-versions.helpers.ps1') -Force

    # Create component project.
    $projectDir = Join-Path $RootPath 'TestApp'
    $null = New-Item -ItemType Directory -Path $projectDir -Force
    $csprojContent = "<Project Sdk=`"Microsoft.NET.Sdk`">`r`n  <PropertyGroup>`r`n    <TargetFramework>net8.0</TargetFramework>`r`n  </PropertyGroup>`r`n</Project>`r`n"
    [System.IO.File]::WriteAllText((Join-Path $projectDir 'TestApp.csproj'), $csprojContent, [System.Text.Encoding]::UTF8)

    # Create module definition and SQL.
    $moduleDir = Join-Path $RootPath 'TestModule'
    $sqlDir = Join-Path $moduleDir 'sql'
    $null = New-Item -ItemType Directory -Path $sqlDir -Force
    [System.IO.File]::WriteAllText((Join-Path $sqlDir 'init.sql'), $SqlContent, [System.Text.Encoding]::UTF8)

    $moduleDefinition = @{
        moduleKey = 'test_module'
        definitionVersion = $ModuleDefinitionVersion
        sqlScripts = @(
            @{
                path = 'TestModule/sql/init.sql'
            }
        )
    }

    $compatibleArtifact = @{}
    if (-not [string]::IsNullOrWhiteSpace($CompatibleArtifactMaxVersion)) {
        $compatibleArtifact['maxVersion'] = $CompatibleArtifactMaxVersion
    }
    if (-not [string]::IsNullOrWhiteSpace($CompatibleArtifactMinVersion)) {
        $compatibleArtifact['minVersion'] = $CompatibleArtifactMinVersion
    }
    if (-not [string]::IsNullOrWhiteSpace($ComponentAppKey) -and $compatibleArtifact.Count -gt 0) {
        $compatibleArtifact['appKey'] = $ComponentAppKey
        $moduleDefinition['compatibleArtifacts'] = @($compatibleArtifact)
    }

    $moduleDefinitionJson = $moduleDefinition | ConvertTo-Json -Depth 10
    [System.IO.File]::WriteAllText((Join-Path $moduleDir 'test.module-definition.json'), $moduleDefinitionJson, [System.Text.Encoding]::UTF8)

    # Create the component manifest.
    $componentEntry = @{
        componentKey = 'test_app'
        version = $ComponentVersion
        projectPath = 'TestApp/TestApp.csproj'
        moduleKey = 'test_module'
        minModuleDefinitionVersion = $ComponentMinVersion
    }
    if (-not [string]::IsNullOrWhiteSpace($ComponentAppKey)) {
        $componentEntry['appKey'] = $ComponentAppKey
    }

    $manifest = @{
        repositoryVersion = '1.0.0'
        moduleDefinitions = @(
            @{
                moduleKey = 'test_module'
                definitionVersion = $ModuleDefinitionVersion
                path = 'TestModule/test.module-definition.json'
            }
        )
        components = @(
            $componentEntry
        )
    }
    $manifestJson = $manifest | ConvertTo-Json -Depth 10
    [System.IO.File]::WriteAllText((Join-Path $RootPath 'omp-components.json'), $manifestJson, [System.Text.Encoding]::UTF8)

    return (Join-Path $ompScriptsDir 'validate-component-versions.ps1')
}

function New-TemporaryTestRepository {
    <#
    .SYNOPSIS
    Creates a temporary repository with the validator script, a minimal
    omp-components.json, a module definition, an owned SQL file, and a
    fake .csproj project.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$RootPath,

        [Parameter(Mandatory = $false)]
        [string]$ComponentMinVersion = '1.0.0',

        [Parameter(Mandatory = $false)]
        [string]$ModuleDefinitionVersion = '1.0.0',

        [Parameter(Mandatory = $false)]
        [string]$SqlContent = 'SELECT 1;',

        [Parameter(Mandatory = $false)]
        [string]$ComponentVersion = '1.0.0',

        [Parameter(Mandatory = $false)]
        [string]$ComponentAppKey = 'test_app',

        [Parameter(Mandatory = $false)]
        [string]$CompatibleArtifactMaxVersion = '',

        [Parameter(Mandatory = $false)]
        [string]$CompatibleArtifactMinVersion = '',

        # Skip git init/commit entirely: the fixture is then a directory that
        # git cannot answer questions about, which is exactly what the
        # fail-loud git-reader tests need.
        [Parameter(Mandatory = $false)]
        [switch]$NoGit
    )

    if (Test-Path -LiteralPath $RootPath -PathType Container) {
        Remove-Item -LiteralPath $RootPath -Recurse -Force
    }

    $null = New-Item -ItemType Directory -Path $RootPath -Force

    $files = @{} + $PSBoundParameters
    $files.Remove('NoGit')
    $validatorPath = Write-ValidatorRepoFiles @files

    # Initialize git repository and create initial commit.
    if (-not $NoGit) {
        $originalLocation = Get-Location
        try {
            Set-Location -LiteralPath $RootPath
            & git -C $RootPath init --quiet
            if ($LASTEXITCODE -ne 0) { throw 'git init failed.' }

            & git -C $RootPath config core.autocrlf false
            if ($LASTEXITCODE -ne 0) { throw 'git config core.autocrlf failed.' }

            & git -C $RootPath config user.email 'test@example.com'
            if ($LASTEXITCODE -ne 0) { throw 'git config user.email failed.' }

            & git -C $RootPath config user.name 'Test User'
            if ($LASTEXITCODE -ne 0) { throw 'git config user.name failed.' }

            & git -C $RootPath add -A
            if ($LASTEXITCODE -ne 0) { throw 'git add failed.' }

            & git -C $RootPath commit -m 'Initial commit' --quiet
            if ($LASTEXITCODE -ne 0) { throw 'git commit failed.' }
        }
        finally {
            Set-Location $originalLocation
        }
    }

    return $validatorPath
}

function Copy-ValidatorTemplateDirectory {
    <#
    .SYNOPSIS
    File-copies a template fixture repository (including its .git directory)
    to a fresh path. Replaces the git init/config/add/commit cycle (7 git
    spawns) with one local copy.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$TemplateRoot,
        [Parameter(Mandatory = $true)][string]$RootPath
    )

    $templateFull = [System.IO.Path]::GetFullPath($TemplateRoot)
    $destinationFull = [System.IO.Path]::GetFullPath($RootPath)
    if (-not (Test-Path -LiteralPath $templateFull -PathType Container)) {
        throw "Validator template was not found: $templateFull"
    }
    if (Test-Path -LiteralPath $destinationFull) {
        throw "Copy-ValidatorTemplateDirectory destination already exists: $destinationFull"
    }
    $null = New-Item -ItemType Directory -Path $destinationFull -Force
    Get-ChildItem -LiteralPath $templateFull -Force |
        Copy-Item -Destination $destinationFull -Recurse -Force
    if (-not (Test-Path -LiteralPath (Join-Path $destinationFull '.git') -PathType Container)) {
        throw "Validator template copy missed the .git directory: $destinationFull"
    }
}

function New-ValidatorBaseTemplate {
    <#
    .SYNOPSIS
    Builds the standard fixture repository once per Describe (in BeforeAll)
    with the default parameters. Each It then copies it with
    Copy-ValidatorBaseRepo instead of running git init/config/add/commit.
    Returns @{ RootPath; ValidatorPath; HeadCommit }.
    #>

    $templateRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('omp-validator-template-' + [Guid]::NewGuid().ToString('N'))
    $validatorPath = New-TemporaryTestRepository -RootPath $templateRoot
    $headCommit = (& git -C $templateRoot rev-parse HEAD).Trim()
    return [pscustomobject]@{
        RootPath = $templateRoot
        ValidatorPath = $validatorPath
        HeadCommit = $headCommit
    }
}

function Copy-ValidatorBaseRepo {
    <#
    .SYNOPSIS
    Copies the base template to a fresh RootPath and applies the same file
    parameters New-TemporaryTestRepository accepts, without any git spawn.
    Tests that assert on commits add their own commit and diff against the
    template HeadCommit. Returns the validator path inside the copy.
    #>
    param(
        [Parameter(Mandatory = $true)][psobject]$Template,
        [Parameter(Mandatory = $true)][string]$RootPath,
        [Parameter(Mandatory = $false)][string]$ComponentMinVersion = '1.0.0',
        [Parameter(Mandatory = $false)][string]$ModuleDefinitionVersion = '1.0.0',
        [Parameter(Mandatory = $false)][string]$SqlContent = 'SELECT 1;',
        [Parameter(Mandatory = $false)][string]$ComponentVersion = '1.0.0',
        [Parameter(Mandatory = $false)][string]$ComponentAppKey = 'test_app',
        [Parameter(Mandatory = $false)][string]$CompatibleArtifactMaxVersion = '',
        [Parameter(Mandatory = $false)][string]$CompatibleArtifactMinVersion = ''
    )

    Copy-ValidatorTemplateDirectory -TemplateRoot $Template.RootPath -RootPath $RootPath
    # Keep the committed bytes intact unless the test supplied overrides.
    $files = @{} + $PSBoundParameters
    $files.Remove('Template')
    if ($files.Count -eq 1) {
        return (Join-Path $RootPath 'scripts\omp\validate-component-versions.ps1')
    }
    return (Write-ValidatorRepoFiles @files)
}

function New-ValidatorCascadeTemplate {
    <#
    .SYNOPSIS
    Builds the Check 7 shared-project fixture once per Describe (in BeforeAll).
    Each It copies it and commits only its delta file. Returns
    @{ RootPath; ValidatorPath; BaseCommit; SharedDirectory }.
    #>
    param(
        [Parameter(Mandatory = $false)][string]$SharedProjectItems = ''
    )

    $templateRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('omp-validator-cascade-' + [Guid]::NewGuid().ToString('N'))
    $repo = New-SharedProjectCascadeTestRepository -RootPath $templateRoot -SharedProjectItems $SharedProjectItems
    return [pscustomobject]@{
        RootPath = $templateRoot
        ValidatorPath = $repo.ValidatorPath
        BaseCommit = $repo.BaseCommit
        SharedDirectory = $repo.SharedDirectory
    }
}

function Copy-ValidatorCascadeRepo {
    <#
    .SYNOPSIS
    Copies the cascade template to a fresh RootPath. The copy keeps the
    template commit history, so BaseCommit stays valid for the delta commit
    the test adds. Returns @{ ValidatorPath; BaseCommit; SharedDirectory }
    rooted at the copy.
    #>
    param(
        [Parameter(Mandatory = $true)][psobject]$Template,
        [Parameter(Mandatory = $true)][string]$RootPath
    )

    Copy-ValidatorTemplateDirectory -TemplateRoot $Template.RootPath -RootPath $RootPath
    return [pscustomobject]@{
        ValidatorPath = (Join-Path $RootPath 'scripts\omp\validate-component-versions.ps1')
        BaseCommit = $Template.BaseCommit
        SharedDirectory = (Join-Path $RootPath 'SharedLib')
    }
}

function New-ValidatorCascadeVariantTemplate {
    <#
    .SYNOPSIS
    Builds a Check 7 shared-project fixture variant from an existing template
    instead of from scratch: file-copies the base template (including its git
    history), rewrites SharedLib/SharedLib.csproj with the given items, and
    commits once. The resulting tree is identical to New-ValidatorCascadeTemplate
    with the same items, at one commit instead of a full init/config/add/commit
    cycle plus the shared-project commit. Returns
    @{ RootPath; ValidatorPath; BaseCommit; SharedDirectory }.
    #>
    param(
        [Parameter(Mandatory = $true)][psobject]$BaseTemplate,
        [Parameter(Mandatory = $false)][string]$SharedProjectItems = ''
    )

    $csprojContent = "<Project Sdk=`"Microsoft.NET.Sdk`">`r`n  <PropertyGroup>`r`n    <TargetFramework>net8.0</TargetFramework>`r`n  </PropertyGroup>`r`n$SharedProjectItems</Project>`r`n"

    $templateRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('omp-validator-cascade-' + [Guid]::NewGuid().ToString('N'))
    Copy-ValidatorTemplateDirectory -TemplateRoot $BaseTemplate.RootPath -RootPath $templateRoot
    [System.IO.File]::WriteAllText((Join-Path $templateRoot 'SharedLib\SharedLib.csproj'), $csprojContent, [System.Text.Encoding]::UTF8)

    & git -C $templateRoot add -A
    if ($LASTEXITCODE -ne 0) { throw 'git add failed.' }
    & git -C $templateRoot commit -m 'Add shared project variant' --quiet
    if ($LASTEXITCODE -ne 0) { throw 'git commit failed.' }
    $baseCommit = (& git -C $templateRoot rev-parse HEAD).Trim()

    return [pscustomobject]@{
        RootPath = $templateRoot
        ValidatorPath = (Join-Path $templateRoot 'scripts\omp\validate-component-versions.ps1')
        BaseCommit = $baseCommit
        SharedDirectory = (Join-Path $templateRoot 'SharedLib')
    }
}

function New-ValidatorOverlayTemplate {
    <#
    .SYNOPSIS
    Builds the overlay fixture once per Describe (in BeforeAll). Each It copies
    it and writes only its overlay file (uncommitted, like today). Returns
    @{ RootPath; ValidatorPath; BaseCommit; OverlayPath }.
    #>

    $templateRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('omp-validator-overlay-' + [Guid]::NewGuid().ToString('N'))
    $repo = New-OverlayTestRepository -RootPath $templateRoot
    return [pscustomobject]@{
        RootPath = $templateRoot
        ValidatorPath = $repo.ValidatorPath
        BaseCommit = $repo.BaseCommit
        OverlayPath = $repo.OverlayPath
    }
}

function Copy-ValidatorOverlayRepo {
    <#
    .SYNOPSIS
    Copies the overlay template to a fresh RootPath. Returns
    @{ ValidatorPath; BaseCommit; OverlayPath } rooted at the copy.
    #>
    param(
        [Parameter(Mandatory = $true)][psobject]$Template,
        [Parameter(Mandatory = $true)][string]$RootPath
    )

    Copy-ValidatorTemplateDirectory -TemplateRoot $Template.RootPath -RootPath $RootPath
    return [pscustomobject]@{
        ValidatorPath = (Join-Path $RootPath 'scripts\omp\validate-component-versions.ps1')
        BaseCommit = $Template.BaseCommit
        OverlayPath = (Join-Path $RootPath 'omp-components.external.json')
    }
}

function Remove-ValidatorTemplate {
    <#
    .SYNOPSIS
    Removes a template built by New-ValidatorBaseTemplate,
    New-ValidatorCascadeTemplate, or New-ValidatorOverlayTemplate.
    #>
    param(
        [Parameter(Mandatory = $true)][psobject]$Template
    )

    Remove-TemporaryTestRepository -RootPath $Template.RootPath
}

function Remove-TemporaryTestRepository {
    <#
    .SYNOPSIS
    Removes a temporary test repository created by New-TemporaryTestRepository.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$RootPath
    )

    if (Test-Path -LiteralPath $RootPath -PathType Container) {
        Remove-Item -LiteralPath $RootPath -Recurse -Force
    }
}

function Invoke-Validator {
    <#
    .SYNOPSIS
    Runs the validator in the specified repository and returns its exit code.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$ValidatorPath,
        [Parameter(Mandatory = $false)][string]$BaseCommit = ''
    )

    $exitCode = $null
    try {
        if ([string]::IsNullOrWhiteSpace($BaseCommit)) {
            & $ValidatorPath 2>&1 | Out-String | Out-Null
        }
        else {
            & $ValidatorPath -BaseCommit $BaseCommit 2>&1 | Out-String | Out-Null
        }
    }
    finally {
        $exitCode = $LASTEXITCODE
    }

    return $exitCode
}

function Invoke-ValidatorWithOutput {
    <#
    .SYNOPSIS
    Runs the validator and returns its exit code together with everything it
    wrote, so tests can assert on warnings and summary lines.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$ValidatorPath,
        [Parameter(Mandatory = $false)][string]$BaseCommit = '',
        [Parameter(Mandatory = $false)][switch]$Strict
    )

    $arguments = @{}
    if (-not [string]::IsNullOrWhiteSpace($BaseCommit)) {
        $arguments['BaseCommit'] = $BaseCommit
    }
    if ($Strict) {
        $arguments['Strict'] = $true
    }

    $output = ''
    $exitCode = $null
    try {
        $output = & $ValidatorPath @arguments *>&1 | Out-String -Width 4096
    }
    catch {
        $output += $_.Exception.Message
    }
    finally {
        $exitCode = $LASTEXITCODE
    }

    return [pscustomobject]@{
        ExitCode = $exitCode
        Output = $output
    }
}

function New-SharedProjectCascadeTestRepository {
    <#
    .SYNOPSIS
    Creates a temporary repository whose manifest declares one shared project
    (SharedLib, with Shared.cs and README.md) consumed by 'test_app', commits it,
    and returns the validator path and that commit as the Check 7 baseline. The
    caller then changes files under SharedLib and commits.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$RootPath,
        [Parameter(Mandatory = $false)][string]$SharedProjectItems = ''
    )

    $validatorPath = New-TemporaryTestRepository -RootPath $RootPath

    $sharedDir = Join-Path $RootPath 'SharedLib'
    $null = New-Item -ItemType Directory -Path $sharedDir -Force
    $csprojContent = "<Project Sdk=`"Microsoft.NET.Sdk`">`r`n  <PropertyGroup>`r`n    <TargetFramework>net8.0</TargetFramework>`r`n  </PropertyGroup>`r`n$SharedProjectItems</Project>`r`n"
    [System.IO.File]::WriteAllText((Join-Path $sharedDir 'SharedLib.csproj'), $csprojContent, [System.Text.Encoding]::UTF8)
    [System.IO.File]::WriteAllText((Join-Path $sharedDir 'Shared.cs'), 'class Shared { }', [System.Text.Encoding]::UTF8)
    [System.IO.File]::WriteAllText((Join-Path $sharedDir 'README.md'), "# SharedLib`n", [System.Text.Encoding]::UTF8)

    $manifestPath = Join-Path $RootPath 'omp-components.json'
    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $manifest | Add-Member -NotePropertyName sharedProjects -NotePropertyValue @(
        [pscustomobject]@{
            projectPath = 'SharedLib/SharedLib.csproj'
            consumers = @('test_app')
            externalConsumers = @()
        }
    )
    [System.IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 10), [System.Text.Encoding]::UTF8)

    & git -C $RootPath add -A
    if ($LASTEXITCODE -ne 0) { throw 'git add failed.' }
    & git -C $RootPath commit -m 'Add shared project' --quiet
    if ($LASTEXITCODE -ne 0) { throw 'git commit failed.' }
    $baseCommit = (& git -C $RootPath rev-parse HEAD).Trim()

    return [pscustomobject]@{
        ValidatorPath = $validatorPath
        BaseCommit = $baseCommit
        SharedDirectory = $sharedDir
    }
}

function Write-AndCommitTestFile {
    param(
        [Parameter(Mandatory = $true)][string]$RootPath,
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Content
    )

    $directory = Split-Path -Parent $Path
    if (-not (Test-Path -LiteralPath $directory -PathType Container)) {
        $null = New-Item -ItemType Directory -Path $directory -Force
    }

    [System.IO.File]::WriteAllText($Path, $Content, [System.Text.Encoding]::UTF8)
    & git -C $RootPath add -A
    if ($LASTEXITCODE -ne 0) { throw 'git add failed.' }
    & git -C $RootPath commit -m 'Change shared project' --quiet
    if ($LASTEXITCODE -ne 0) { throw 'git commit failed.' }
}

function New-OverlayTestRepository {
    <#
    .SYNOPSIS
    Creates a temporary repository whose manifest declares one shared project
    (SharedLib) with no in-repository consumers, then commits a change to it.
    Returns the validator path and the base commit before the change, so
    Check 7 sees the shared project as changed.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$RootPath
    )

    $validatorPath = New-TemporaryTestRepository -RootPath $RootPath

    $sharedDir = Join-Path $RootPath 'SharedLib'
    $null = New-Item -ItemType Directory -Path $sharedDir -Force
    $csprojContent = "<Project Sdk=`"Microsoft.NET.Sdk`">`r`n  <PropertyGroup>`r`n    <TargetFramework>net8.0</TargetFramework>`r`n  </PropertyGroup>`r`n</Project>`r`n"
    [System.IO.File]::WriteAllText((Join-Path $sharedDir 'SharedLib.csproj'), $csprojContent, [System.Text.Encoding]::UTF8)
    [System.IO.File]::WriteAllText((Join-Path $sharedDir 'Shared.cs'), 'class Shared { }', [System.Text.Encoding]::UTF8)

    $manifestPath = Join-Path $RootPath 'omp-components.json'
    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $manifest | Add-Member -NotePropertyName sharedProjects -NotePropertyValue @(
        [pscustomobject]@{
            projectPath = 'SharedLib/SharedLib.csproj'
            consumers = @()
            externalConsumers = @()
        }
    )
    [System.IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 10), [System.Text.Encoding]::UTF8)

    & git -C $RootPath add -A
    if ($LASTEXITCODE -ne 0) { throw 'git add failed.' }
    & git -C $RootPath commit -m 'Add shared project' --quiet
    if ($LASTEXITCODE -ne 0) { throw 'git commit failed.' }
    $baseCommit = (& git -C $RootPath rev-parse HEAD).Trim()

    [System.IO.File]::WriteAllText((Join-Path $sharedDir 'Shared.cs'), 'class Shared { int x; }', [System.Text.Encoding]::UTF8)
    & git -C $RootPath add -A
    if ($LASTEXITCODE -ne 0) { throw 'git add failed.' }
    & git -C $RootPath commit -m 'Change shared project' --quiet
    if ($LASTEXITCODE -ne 0) { throw 'git commit failed.' }

    return [pscustomobject]@{
        ValidatorPath = $validatorPath
        BaseCommit = $baseCommit
        OverlayPath = (Join-Path $RootPath 'omp-components.external.json')
    }
}

function New-Check11BinaryIdentityTemplate {
    <#
    .SYNOPSIS
    Builds the Check 11 single-build fixture once per Describe (in BeforeAll).
    A minimal but buildable OpenModulePlatform.Web.Shared stub (net10.0, no
    package references so it restores offline) is declared as the shared
    project consumed by 'test_app' and committed; the returned BaseCommit is
    that commit. Each It copies the template and commits only its own delta.
    Returns @{ RootPath; ValidatorPath; BaseCommit; SharedDirectory }.
    #>

    $templateRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('omp-check11-template-' + [Guid]::NewGuid().ToString('N'))
    $validatorPath = New-TemporaryTestRepository -RootPath $templateRoot

    $sharedDir = Join-Path $templateRoot 'OpenModulePlatform.Web.Shared'
    $null = New-Item -ItemType Directory -Path $sharedDir -Force
    $csprojContent = "<Project Sdk=`"Microsoft.NET.Sdk`">`r`n  <PropertyGroup>`r`n    <TargetFramework>net10.0</TargetFramework>`r`n    <Nullable>disable</Nullable>`r`n  </PropertyGroup>`r`n</Project>`r`n"
    [System.IO.File]::WriteAllText((Join-Path $sharedDir 'OpenModulePlatform.Web.Shared.csproj'), $csprojContent, [System.Text.Encoding]::UTF8)
    $markerContent = "namespace OpenModulePlatform.Web.Shared { public static class SharedMarker { public static string Name() { return `"shared`"; } } }`r`n"
    [System.IO.File]::WriteAllText((Join-Path $sharedDir 'SharedMarker.cs'), $markerContent, [System.Text.Encoding]::UTF8)

    $manifestPath = Join-Path $templateRoot 'omp-components.json'
    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $manifest | Add-Member -NotePropertyName sharedProjects -NotePropertyValue @(
        [pscustomobject]@{
            projectPath = 'OpenModulePlatform.Web.Shared/OpenModulePlatform.Web.Shared.csproj'
            consumers = @('test_app')
            externalConsumers = @()
        }
    )
    [System.IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 10), [System.Text.Encoding]::UTF8)

    & git -C $templateRoot add -A
    if ($LASTEXITCODE -ne 0) { throw 'git add failed.' }
    & git -C $templateRoot commit -m 'Add buildable Web.Shared stub' --quiet
    if ($LASTEXITCODE -ne 0) { throw 'git commit failed.' }
    $baseCommit = (& git -C $templateRoot rev-parse HEAD).Trim()

    return [pscustomobject]@{
        RootPath = $templateRoot
        ValidatorPath = $validatorPath
        BaseCommit = $baseCommit
        SharedDirectory = $sharedDir
    }
}

function Copy-Check11Repo {
    <#
    .SYNOPSIS
    Copies the Check 11 template to a fresh RootPath. The copy keeps the
    template commit history, so BaseCommit stays valid for the delta commit
    the test adds. Returns @{ ValidatorPath; BaseCommit; SharedDirectory }
    rooted at the copy.
    #>
    param(
        [Parameter(Mandatory = $true)][psobject]$Template,
        [Parameter(Mandatory = $true)][string]$RootPath
    )

    Copy-ValidatorTemplateDirectory -TemplateRoot $Template.RootPath -RootPath $RootPath
    return [pscustomobject]@{
        ValidatorPath = (Join-Path $RootPath 'scripts\omp\validate-component-versions.ps1')
        BaseCommit = $Template.BaseCommit
        SharedDirectory = (Join-Path $RootPath 'OpenModulePlatform.Web.Shared')
    }
}

function Invoke-Check11Commit {
    <#
    .SYNOPSIS
    Commits all working-tree changes in a Check 11 fixture copy.
    The copy keeps the template git identity, so no per-test config is needed.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$RootPath,
        [Parameter(Mandatory = $true)][string]$Message
    )

    & git -C $RootPath add -A
    if ($LASTEXITCODE -ne 0) { throw 'git add failed.' }
    & git -C $RootPath commit -m $Message --quiet
    if ($LASTEXITCODE -ne 0) { throw 'git commit failed.' }
}

function New-DotnetCallCounter {
    <#
    .SYNOPSIS
    Creates a directory holding a dotnet.cmd shim that appends one line per
    validator-requested call to LogPath. The shim forwards changed build inputs
    to the real dotnet.exe and reuses output only when the archived source bytes
    and stable build arguments are identical. Prepend the returned directory to
    PATH; restore PATH afterwards. The call count still proves the validator's
    one-/two-build branch, while unchanged parent builds avoid repeated compile
    work across the Check 11 fixtures.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$LogPath,
        [Parameter(Mandatory = $true)][string]$CacheRoot
    )

    $realDotnet = @(Get-Command dotnet -CommandType Application | ForEach-Object { $_.Source } | Where-Object { $_ -like '*.exe' } | Select-Object -First 1)
    if ($realDotnet.Count -eq 0) { throw 'dotnet.exe was not found on PATH; the Check 11 build-count probe needs it.' }
    $shimDir = Join-Path ([System.IO.Path]::GetTempPath()) ('omp-dotnet-shim-' + [Guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path $shimDir -Force
    $null = New-Item -ItemType Directory -Path $CacheRoot -Force
    $engineExe = [System.Diagnostics.Process]::GetCurrentProcess().MainModule.FileName

    $cacheScript = @'
$ErrorActionPreference = 'Stop'
$buildArguments = @($args)
if ($buildArguments.Count -lt 2 -or [string]$buildArguments[0] -ne 'build') { throw 'The Check 11 dotnet shim expects dotnet build followed by a project path.' }
$projectPath = [System.IO.Path]::GetFullPath([string]$buildArguments[1])
$projectDirectory = Split-Path -Parent $projectPath
$repositoryRoot = Split-Path -Parent $projectDirectory
$outputRoot = ''
$stableArguments = @('build')
for ($i = 2; $i -lt $buildArguments.Count; $i++) {
    $argument = [string]$buildArguments[$i]
    if ($argument -eq '-o' -or $argument -eq '--output') {
        $i++
        if ($i -ge $buildArguments.Count) { throw 'The Check 11 dotnet shim found an output option without a path.' }
        $outputRoot = [string]$buildArguments[$i]
        continue
    }
    if ($argument.StartsWith('-p:PathMap=', [System.StringComparison]::OrdinalIgnoreCase)) {
        continue
    }
    if ($argument -eq '-p' -and ($i + 1) -lt $buildArguments.Count -and
        [string]$buildArguments[$i + 1] -like 'PathMap=*') {
        $i++
        continue
    }
    $stableArguments += $argument
}
if ([string]::IsNullOrWhiteSpace($outputRoot)) { throw 'The Check 11 dotnet shim requires an explicit output root.' }

# Key every archived input byte, not timestamps or GUID-bearing paths. README
# changes therefore get a real build too, while the identical parent commit is
# served from the cache across independent validator fixtures.
$keyMaterial = New-Object System.Text.StringBuilder
$files = @(Get-ChildItem -LiteralPath $repositoryRoot -Recurse -Force -File | Sort-Object -Property FullName)
foreach ($file in $files) {
    $relative = $file.FullName.Substring($repositoryRoot.Length).TrimStart('\', '/').Replace('\', '/')
    $fileHash = Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256
    [void]$keyMaterial.Append($relative).Append(':').Append($fileHash.Hash).Append("`n")
}
[void]$keyMaterial.Append('ARGS:').Append(($stableArguments -join "`0"))
$sha = [System.Security.Cryptography.SHA256]::Create()
try {
    $keyBytes = [System.Text.Encoding]::UTF8.GetBytes($keyMaterial.ToString())
    $contentKey = ([System.BitConverter]::ToString($sha.ComputeHash($keyBytes))).Replace('-', '').ToLowerInvariant()
}
finally {
    $sha.Dispose()
    $keyMaterial = $null
}
$cacheOutput = Join-Path (Join-Path $env:OMP_TEST_DOTNET_CACHE $contentKey) 'output'
if (Test-Path -LiteralPath (Join-Path $cacheOutput 'OpenModulePlatform.Web.Shared.dll') -PathType Leaf) {
    $null = New-Item -ItemType Directory -Path $outputRoot -Force
    Get-ChildItem -LiteralPath $cacheOutput -Force | Copy-Item -Destination $outputRoot -Recurse -Force
    Write-Host "Check 11 test shim: reusing build output for content key $contentKey"
    exit 0
}

& $env:OMP_TEST_REAL_DOTNET @buildArguments
$buildExitCode = $LASTEXITCODE
if ($buildExitCode -ne 0) { exit $buildExitCode }
if (-not (Test-Path -LiteralPath (Join-Path $outputRoot 'OpenModulePlatform.Web.Shared.dll') -PathType Leaf)) {
    throw 'The real dotnet build did not emit OpenModulePlatform.Web.Shared.dll.'
}
$null = New-Item -ItemType Directory -Path $cacheOutput -Force
Get-ChildItem -LiteralPath $outputRoot -Force | Copy-Item -Destination $cacheOutput -Recurse -Force
exit 0
'@
    $cacheScriptPath = Join-Path $shimDir 'dotnet-cache-shim.ps1'
    [System.IO.File]::WriteAllText($cacheScriptPath, $cacheScript, [System.Text.UTF8Encoding]::new($false))
    $shim = "@echo off`r`necho call>>`"$LogPath`"`r`nset `"OMP_TEST_DOTNET_CACHE=$CacheRoot`"`r`nset `"OMP_TEST_REAL_DOTNET=$($realDotnet[0])`"`r`n`"$engineExe`" -NoProfile -NonInteractive -File `"$cacheScriptPath`" %*`r`nexit /b %ERRORLEVEL%`r`n"
    [System.IO.File]::WriteAllText((Join-Path $shimDir 'dotnet.cmd'), $shim, [System.Text.Encoding]::ASCII)
    return $shimDir
}
