# Shared setup for Universal-Package-Provenance.Tests.ps1.
# Dot-sourced from each Describe block's BeforeAll: Pester runs every
# container in a separate session state, so functions and variables defined
# at file scope are not visible inside It blocks.

$ErrorActionPreference = 'Stop'

$script:RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$script:SourceProvenanceScript = Join-Path $script:RepoRoot 'scripts\omp\source-provenance.ps1'
$script:ExportScript = Join-Path $script:RepoRoot 'scripts\omp\export-universal-package.ps1'
$script:ArtifactPackageScript = Join-Path $script:RepoRoot 'scripts\deployment\new-omp-artifact-package.ps1'
$script:ObjectBuilderScript = Join-Path $script:RepoRoot 'scripts\omp\build-repository-objects.ps1'

function Invoke-ProvenanceGit {
    <#
    .SYNOPSIS
    Runs git for the provenance fixtures and judges the result by the exit
    code. A bare '& git' call under the harness Stop preference turns any
    line git writes to stderr (a hint, a CRLF advisory, a version-specific
    notice) into a terminating error, and a nonzero exit without an explicit
    check passes silently -- both shapes depend on the machine's git version
    and global/system config instead of on the fixture. Capturing stderr as
    output text and failing only on the exit code makes the fixture behave
    the same on a developer machine and in a pristine CI child process.
    The repo-local identity and line-ending config the fixture sets still
    decide how git behaves; this wrapper only decides how its answer is read.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][AllowEmptyCollection()][string[]]$Arguments
    )

    # The harness runs with $ErrorActionPreference = 'Stop', under which a
    # Windows PowerShell 5.1 native-command stderr line becomes a
    # terminating error -- even through 2>&1. Drop the preference for the
    # native call alone and judge it by $LASTEXITCODE, keeping the output
    # for the throw message.
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = @(& git -C $Root @Arguments 2>&1)
    }
    finally {
        $ErrorActionPreference = $previous
    }
    if ($LASTEXITCODE -ne 0) {
        throw "git $($Arguments -join ' ') failed for the provenance fixture in '$Root' (exit $($LASTEXITCODE)): $(($output | ForEach-Object { "$_" }) -join "`n")"
    }
    return @($output | ForEach-Object { "$_" })
}

function Add-ProvenanceRepoState {
    <#
    .SYNOPSIS
    Applies the working-tree switches of New-ProvenanceRepo to an existing
    fixture repository: the same mutations, without another git init/commit.
    Used both when the template is built and when a test copies it.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [switch]$DirtyEdit,
        [switch]$UntrackedFile,
        [switch]$CrlfOnlyChange,
        [switch]$AutoCrlf,
        [switch]$StagedEdit,
        [switch]$TouchOnly
    )

    $utf8 = New-Object System.Text.UTF8Encoding($false)
    $tracked = Join-Path $Root 'notes.txt'

    if ($AutoCrlf) {
        Invoke-ProvenanceGit -Root $Root -Arguments @('config', 'core.autocrlf', 'true')
    }

    if ($StagedEdit) {
        [System.IO.File]::AppendAllText($tracked, "staged edit`n", $utf8)
        Invoke-ProvenanceGit -Root $Root -Arguments @('add', 'notes.txt')
    }

    if ($TouchOnly) {
        # Same bytes, newer timestamp: file-system state changes, content does not.
        [System.IO.File]::SetLastWriteTimeUtc($tracked, [DateTime]::UtcNow.AddMinutes(5))
    }

    if ($DirtyEdit) {
        [System.IO.File]::AppendAllText($tracked, "uncommitted edit`n", $utf8)
    }

    if ($UntrackedFile) {
        [System.IO.File]::WriteAllText((Join-Path $Root 'scratch.txt'), "untracked`n", $utf8)
    }

    if ($CrlfOnlyChange) {
        $bytes = [System.IO.File]::ReadAllBytes($tracked)
        $text = [System.Text.Encoding]::UTF8.GetString($bytes)
        $crlf = $text.Replace("`r`n", "`n").Replace("`n", "`r`n")
        [System.IO.File]::WriteAllBytes($tracked, [System.Text.Encoding]::UTF8.GetBytes($crlf))
    }
}

function New-ProvenanceRepo {
    <#
    .SYNOPSIS
        Creates a small throwaway git repository with one committed text file.
        Switches add each kind of working-tree state the clean-tree verdict
        must judge. The fixture sets core.autocrlf=false explicitly, so a
        CRLF rewrite is a real byte change git records; -AutoCrlf switches it
        to core.autocrlf=true after the baseline commit, which is the Windows
        checkout where the same rewrite is only line-ending noise.
    #>
    param(
        [switch]$DirtyEdit,
        [switch]$UntrackedFile,
        [switch]$CrlfOnlyChange,
        [switch]$AutoCrlf,
        [switch]$StagedEdit,
        [switch]$TouchOnly
    )

    $root = Join-Path ([System.IO.Path]::GetTempPath()) ('omp-provenance-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $root -Force | Out-Null

    Invoke-ProvenanceGit -Root $root -Arguments @('init', '-q')

    Invoke-ProvenanceGit -Root $root -Arguments @('config', 'user.email', 'provenance-fixture@example.local')
    Invoke-ProvenanceGit -Root $root -Arguments @('config', 'user.name', 'Provenance Fixture')
    Invoke-ProvenanceGit -Root $root -Arguments @('config', 'core.autocrlf', 'false')
    Invoke-ProvenanceGit -Root $root -Arguments @('config', 'commit.gpgsign', 'false')

    $tracked = Join-Path $root 'notes.txt'
    [System.IO.File]::WriteAllText($tracked, "line one`nline two`n", (New-Object System.Text.UTF8Encoding($false)))
    Invoke-ProvenanceGit -Root $root -Arguments @('add', 'notes.txt')
    Invoke-ProvenanceGit -Root $root -Arguments @('-c', 'user.name=Provenance Fixture', '-c', 'user.email=provenance-fixture@example.local', '-c', 'commit.gpgsign=false', 'commit', '-q', '-m', 'fixture baseline')

    $head = ((Invoke-ProvenanceGit -Root $root -Arguments @('rev-parse', 'HEAD')) -join "`n").Trim()

    Add-ProvenanceRepoState -Root $root `
        -DirtyEdit:$DirtyEdit -UntrackedFile:$UntrackedFile `
        -CrlfOnlyChange:$CrlfOnlyChange -AutoCrlf:$AutoCrlf `
        -StagedEdit:$StagedEdit -TouchOnly:$TouchOnly

    return @{ Root = $root; Head = $head }
}

function Add-ProvenanceConsumerState {
    <#
    .SYNOPSIS
    Applies the switches of New-ProvenanceConsumer to an existing fixture
    pair: the same mutations, without another git init/commit cycle. Used both
    when the template pair is built and when a test copies it.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$ConsumerRoot,
        [Parameter(Mandatory = $true)][string]$SiblingRoot,
        [switch]$DirtySibling,
        [switch]$UntrackedSiblingElsewhere,
        [switch]$ReusedPackage
    )

    $utf8 = New-Object System.Text.UTF8Encoding($false)

    if ($ReusedPackage) {
        $artifacts = Join-Path $ConsumerRoot 'artifacts'
        New-Item -ItemType Directory -Path $artifacts -Force | Out-Null
        Add-Type -AssemblyName System.IO.Compression
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $zipPath = Join-Path $artifacts 'provmod__provapp__web-app__prov-target__1.0.0.zip'
        $archive = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
        try {
            $entry = $archive.CreateEntry('payload/app.txt')
            $writer = New-Object System.IO.StreamWriter($entry.Open(), $utf8)
            try { $writer.Write('reused') } finally { $writer.Dispose() }
        }
        finally {
            $archive.Dispose()
        }
    }

    if ($DirtySibling) {
        [System.IO.File]::AppendAllText((Join-Path $SiblingRoot 'SharedProject/shared.txt'), "uncommitted shared edit`n", $utf8)
    }
    if ($UntrackedSiblingElsewhere) {
        [System.IO.File]::WriteAllText((Join-Path $SiblingRoot 'scratch.txt'), "untracked elsewhere`n", $utf8)
    }
}

function New-ProvenanceConsumer {
    <#
    .SYNOPSIS
        Creates a consumer repository whose omp-components.json declares a
        shared dependency on a sibling repository next to it (the layout
        validate-shared-dependencies.ps1 documents). Both are real git
        checkouts. The consumer has two components with project folders:
        provenance-app consumes the sibling, other-app does not. The folders
        hold no project file, so the object builder gets as far as its
        shared-source gate and then skips publishing them. The sibling carries
        a stub scripts/deployment/new-omp-artifact-package.ps1 so the builder
        accepts it as the OpenModulePlatform root. -DirtySibling leaves an
        uncommitted edit inside the consumed SharedProject folder while the
        consumer stays clean; -UntrackedSiblingElsewhere leaves an untracked
        file in the sibling outside every declared projectPath;
        -ReusedPackage puts an existing provenance-app package under the
        consumer's artifacts folder, which the builder reuses.
    #>
    param(
        [switch]$DirtySibling,
        [switch]$UntrackedSiblingElsewhere,
        [switch]$ReusedPackage
    )

    $parent = Join-Path ([System.IO.Path]::GetTempPath()) ('omp-provenance-consumer-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $parent -Force | Out-Null
    $utf8 = New-Object System.Text.UTF8Encoding($false)

    $sibling = Join-Path $parent 'SharedSibling'
    $consumer = Join-Path $parent 'Consumer'
    foreach ($root in @($sibling, $consumer)) {
        New-Item -ItemType Directory -Path $root -Force | Out-Null
        Invoke-ProvenanceGit -Root $root -Arguments @('init', '-q')

        Invoke-ProvenanceGit -Root $root -Arguments @('config', 'user.email', 'provenance-fixture@example.local')
        Invoke-ProvenanceGit -Root $root -Arguments @('config', 'user.name', 'Provenance Fixture')
        Invoke-ProvenanceGit -Root $root -Arguments @('config', 'core.autocrlf', 'false')
        Invoke-ProvenanceGit -Root $root -Arguments @('config', 'commit.gpgsign', 'false')
    }

    New-Item -ItemType Directory -Path (Join-Path $sibling 'SharedProject') -Force | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $sibling 'SharedProject/shared.txt'), "shared`n", $utf8)
    $stubFolder = Join-Path $sibling 'scripts/deployment'
    New-Item -ItemType Directory -Path $stubFolder -Force | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $stubFolder 'new-omp-artifact-package.ps1'), "throw 'stub: the provenance fixture never publishes'`n", $utf8)
    Invoke-ProvenanceGit -Root $sibling -Arguments @('add', '-A')
    Invoke-ProvenanceGit -Root $sibling -Arguments @('-c', 'user.name=Provenance Fixture', '-c', 'user.email=provenance-fixture@example.local', '-c', 'commit.gpgsign=false', 'commit', '-q', '-m', 'sibling baseline')

    $manifest = @'
{
  "repositoryKey": "provenance-consumer",
  "repositoryVersion": "0.0.1",
  "moduleDefinitions": [],
  "sharedDependencies": [
    {
      "repositoryKey": "provenance-sibling",
      "repositoryPathHint": "../SharedSibling",
      "projectPath": "SharedProject",
      "treeId": "0000000000000000000000000000000000000000",
      "consumers": [ "provenance-app" ]
    }
  ],
  "components": [
    {
      "componentKey": "provenance-app",
      "moduleKey": "provmod",
      "appKey": "provapp",
      "packageType": "web-app",
      "targetName": "prov-target",
      "version": "1.0.0",
      "projectPath": "App"
    },
    {
      "componentKey": "other-app",
      "moduleKey": "provmod",
      "appKey": "otherapp",
      "packageType": "web-app",
      "targetName": "other-target",
      "version": "1.0.0",
      "projectPath": "Other"
    }
  ]
}
'@
    [System.IO.File]::WriteAllText((Join-Path $consumer 'omp-components.json'), $manifest.Replace("`r`n", "`n"), $utf8)
    foreach ($folder in @('App', 'Other')) {
        New-Item -ItemType Directory -Path (Join-Path $consumer $folder) -Force | Out-Null
        [System.IO.File]::WriteAllText((Join-Path $consumer "$folder/README.txt"), "no project file`n", $utf8)
    }
    Invoke-ProvenanceGit -Root $consumer -Arguments @('add', '-A')
    Invoke-ProvenanceGit -Root $consumer -Arguments @('-c', 'user.name=Provenance Fixture', '-c', 'user.email=provenance-fixture@example.local', '-c', 'commit.gpgsign=false', 'commit', '-q', '-m', 'consumer baseline')

    $siblingHead = ((Invoke-ProvenanceGit -Root $sibling -Arguments @('rev-parse', 'HEAD')) -join "`n").Trim()

    Add-ProvenanceConsumerState -ConsumerRoot $consumer -SiblingRoot $sibling `
        -DirtySibling:$DirtySibling `
        -UntrackedSiblingElsewhere:$UntrackedSiblingElsewhere `
        -ReusedPackage:$ReusedPackage

    return @{ Parent = $parent; Root = $consumer; Sibling = $sibling; SiblingHead = $siblingHead }
}

function Copy-ProvenanceTemplateDirectory {
    <#
    .SYNOPSIS
    File-copies a template fixture (including its .git directories) to a
    fresh unique path. Replaces git init/config/add/commit cycles with one
    local copy.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$TemplatePath,
        [Parameter(Mandatory = $true)][string]$DestinationPath
    )

    $templateFull = [System.IO.Path]::GetFullPath($TemplatePath)
    $destinationFull = [System.IO.Path]::GetFullPath($DestinationPath)
    if (-not (Test-Path -LiteralPath $templateFull -PathType Container)) {
        throw "Provenance template was not found: $templateFull"
    }
    if (Test-Path -LiteralPath $destinationFull) {
        throw "Copy-ProvenanceTemplateDirectory destination already exists: $destinationFull"
    }
    $null = New-Item -ItemType Directory -Path $destinationFull -Force
    Get-ChildItem -LiteralPath $templateFull -Force |
        Copy-Item -Destination $destinationFull -Recurse -Force
}

function Copy-ProvenanceRepo {
    <#
    .SYNOPSIS
    Copies the clean provenance template repo and applies the same
    working-tree switches New-ProvenanceRepo accepts. The copy keeps the
    template commit history, so Head stays valid without a new commit.
    #>
    param(
        [Parameter(Mandatory = $true)][hashtable]$Template,
        [string]$RootPath = '',
        [switch]$DirtyEdit,
        [switch]$UntrackedFile,
        [switch]$CrlfOnlyChange,
        [switch]$AutoCrlf,
        [switch]$StagedEdit,
        [switch]$TouchOnly
    )

    if ([string]::IsNullOrWhiteSpace($RootPath)) {
        $RootPath = Join-Path ([System.IO.Path]::GetTempPath()) ('omp-provenance-' + [Guid]::NewGuid().ToString('N'))
    }
    Copy-ProvenanceTemplateDirectory -TemplatePath $Template.Root -DestinationPath $RootPath
    Add-ProvenanceRepoState -Root $RootPath `
        -DirtyEdit:$DirtyEdit -UntrackedFile:$UntrackedFile `
        -CrlfOnlyChange:$CrlfOnlyChange -AutoCrlf:$AutoCrlf `
        -StagedEdit:$StagedEdit -TouchOnly:$TouchOnly
    return @{ Root = $RootPath; Head = $Template.Head }
}

function Copy-ProvenanceConsumer {
    <#
    .SYNOPSIS
    Copies the clean consumer template pair (consumer + sibling checkouts)
    and applies the same switches New-ProvenanceConsumer accepts. Zip creation
    for -ReusedPackage is pure file I/O and also happens on the copy.
    The copy keeps the template commit history, so SiblingHead stays valid.
    #>
    param(
        [Parameter(Mandatory = $true)][hashtable]$Template,
        [string]$ParentPath = '',
        [switch]$DirtySibling,
        [switch]$UntrackedSiblingElsewhere,
        [switch]$ReusedPackage
    )

    if ([string]::IsNullOrWhiteSpace($ParentPath)) {
        $ParentPath = Join-Path ([System.IO.Path]::GetTempPath()) ('omp-provenance-consumer-' + [Guid]::NewGuid().ToString('N'))
    }
    Copy-ProvenanceTemplateDirectory -TemplatePath $Template.Parent -DestinationPath $ParentPath
    $consumerRoot = Join-Path $ParentPath 'Consumer'
    $siblingRoot = Join-Path $ParentPath 'SharedSibling'
    if (-not (Test-Path -LiteralPath (Join-Path $consumerRoot '.git') -PathType Container)) {
        throw "Consumer template copy missed the consumer .git directory: $ParentPath"
    }
    if (-not (Test-Path -LiteralPath (Join-Path $siblingRoot '.git') -PathType Container)) {
        throw "Consumer template copy missed the sibling .git directory: $ParentPath"
    }
    Add-ProvenanceConsumerState -ConsumerRoot $consumerRoot -SiblingRoot $siblingRoot `
        -DirtySibling:$DirtySibling `
        -UntrackedSiblingElsewhere:$UntrackedSiblingElsewhere `
        -ReusedPackage:$ReusedPackage
    return @{ Parent = $ParentPath; Root = $consumerRoot; Sibling = $siblingRoot; SiblingHead = $Template.SiblingHead }
}

function Remove-ProvenanceConsumer {
    param([hashtable]$Consumer)
    try { Remove-Item -LiteralPath $Consumer.Parent -Recurse -Force -ErrorAction Stop } catch { }
}

function Remove-ProvenanceRepo {
    param([hashtable]$Repo)
    try { Remove-Item -LiteralPath $Repo.Root -Recurse -Force -ErrorAction Stop } catch { }
}

function Remove-ProvenanceTemplate {
    <#
    .SYNOPSIS
    Removes a template built by New-ProvenanceRepo or New-ProvenanceConsumer.
    #>
    param([Parameter(Mandatory = $true)][hashtable]$Template)

    if ($Template.ContainsKey('Parent')) {
        Remove-ProvenanceConsumer -Consumer $Template
    }
    else {
        Remove-ProvenanceRepo -Repo $Template
    }
}

function Invoke-ChildScript {
    <#
    .SYNOPSIS
        Runs a packaging script as its own process and measures the exit code.
        Packaging scripts (and the validators they call) terminate with exit,
        which would kill the test session in-process, so the contract under
        test is the process exit code plus the console output.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$ScriptPath,
        [Parameter(Mandatory = $true)][AllowEmptyCollection()][string[]]$Arguments
    )

    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $ScriptPath) + $Arguments
    # A failing child writes its throw to stderr, which arrives here as an
    # ErrorRecord. Under the harness Stop preference that would terminate the
    # measurement instead of letting the exit code speak, so capture it as
    # plain output text (the same reason Invoke-GitCapture restores Continue).
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & powershell.exe @argList 2>&1 | Out-String
        $code = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previous
    }
    return @{ ExitCode = $code; Output = "$output" }
}

function Read-UniversalManifest {
    param(
        [Parameter(Mandatory = $true)][string]$PackagePath
    )

    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($PackagePath)
    try {
        $entry = $archive.Entries |
            Where-Object { $_.FullName -eq 'omp-universal-package.json' } |
            Select-Object -First 1
        if ($null -eq $entry) { throw "omp-universal-package.json missing in $PackagePath" }

        $reader = [System.IO.StreamReader]::new($entry.Open(), [System.Text.Encoding]::UTF8)
        try {
            return $reader.ReadToEnd() | ConvertFrom-Json
        }
        finally {
            $reader.Dispose()
        }
    }
    finally {
        $archive.Dispose()
    }
}

function Read-ArtifactManifest {
    param(
        [Parameter(Mandatory = $true)][string]$PackagePath
    )

    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($PackagePath)
    try {
        $entry = $archive.Entries |
            Where-Object { $_.FullName -eq 'omp-artifact-package.json' } |
            Select-Object -First 1
        if ($null -eq $entry) { throw "omp-artifact-package.json missing in $PackagePath" }

        $reader = [System.IO.StreamReader]::new($entry.Open(), [System.Text.Encoding]::UTF8)
        try {
            return $reader.ReadToEnd() | ConvertFrom-Json
        }
        finally {
            $reader.Dispose()
        }
    }
    finally {
        $archive.Dispose()
    }
}
