#Requires -Version 5.1
<#
.SYNOPSIS
    Source provenance for OMP package builds: commit SHA and clean-tree verdict.

.DESCRIPTION
    Package builds stamp every artifact manifest and the universal package
    manifest with the source commit the bytes were built from, plus whether the
    working tree was clean. A build from a dirty tree can otherwise ship the
    same component version with different content and leave no trace of it.

    Clean-tree method: the same three questions the release tooling asks in
    Get-GitChangedFiles (scripts/omp/validate-component-versions.helpers.ps1):

      git diff --name-only                        worktree vs index
      git diff --cached --name-only               index vs HEAD
      git ls-files --others --exclude-standard    untracked, not ignored

    Any path in any of the three answers makes the tree dirty. The verdict is
    about content, not file-system state: git diff compares the worktree after
    git's own clean conversion (core.autocrlf, .gitattributes eol/text), so a
    file that only looks changed -- for example a CRLF checkout under
    core.autocrlf=true, which `git status --porcelain` can still list as
    modified -- is clean, while a byte change git itself records (a CRLF
    rewrite with no normalization configured, a missing trailing newline) is
    dirty. That is deliberate: those bytes are what the build would ship.
    Any git error fails closed (throws), so an unknown state is never stamped
    as clean.

    This file is dot-sourced; it must never call exit.
#>

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Invoke-SourceProvenanceGit {
    <#
    .SYNOPSIS
        Runs git and captures stdout lines plus the exit code without letting
        Windows PowerShell 5.1 turn stderr into a terminating RemoteException.
        Lines holds stdout only, so a git warning (for example about CRLF) is
        never read as a changed path. ErrorText holds stderr, for messages.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [Parameter(Mandatory = $true)][string[]]$Arguments
    )

    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        # Paths outside ASCII are otherwise printed as quoted escape sequences.
        $output = @(& git -c core.quotepath=off -C $RepositoryRoot @Arguments 2>&1)
        $exitCode = $LASTEXITCODE
        # 2>&1 delivers stderr as ErrorRecord objects and stdout as strings.
        $errorLines = @($output | Where-Object { $_ -is [System.Management.Automation.ErrorRecord] })
        return [pscustomobject]@{
            ExitCode  = $exitCode
            Lines     = @($output | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] } | ForEach-Object { "$_" })
            ErrorText = ($errorLines -join "`n").Trim()
        }
    }
    finally {
        $ErrorActionPreference = $previous
    }
}

function Test-OmpOwnUniversalPackage {
    <#
    .SYNOPSIS
        True when a file is a universal package that this repository exported
        earlier: a zip whose package manifest names the repository and lists
        exactly the files in the zip. Anything else, or a file that cannot be
        read, is not, so it still makes the tree dirty.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [Parameter(Mandatory = $true)][string]$Path
    )

    if ([System.IO.Path]::GetExtension($Path) -ne '.zip') {
        return $false
    }

    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    try {
        $components = [System.IO.File]::ReadAllText((Join-Path $RepositoryRoot 'omp-components.json')) | ConvertFrom-Json
        $archive = [System.IO.Compression.ZipFile]::OpenRead($Path)
        try {
            $entryNames = @($archive.Entries | ForEach-Object { $_.FullName } | Sort-Object)
            $entry = $archive.GetEntry('omp-universal-package.json')
            if ($null -eq $entry) {
                return $false
            }
            $reader = [System.IO.StreamReader]::new($entry.Open())
            try {
                $package = $reader.ReadToEnd() | ConvertFrom-Json
            }
            finally {
                $reader.Dispose()
            }
        }
        finally {
            $archive.Dispose()
        }

        $repositoryKey = [string]$components.repositoryKey
        $listedNames = @(@($package.items | ForEach-Object { [string]$_.path }) + 'omp-universal-package.json' | Sort-Object)
        return $repositoryKey -ne '' -and
            $listedNames.Count -gt 1 -and
            ($entryNames -join '|') -ceq ($listedNames -join '|') -and
            [string]$package.objectType -eq 'universal-module-package' -and
            [string]$package.sourceRepositoryKey -eq $repositoryKey
    }
    catch {
        return $false
    }
}

function Get-ProvenanceChangedPaths {
    <#
    .SYNOPSIS
        Returns every path that makes the tree dirty, each prefixed with the
        question that found it (worktree:, staged:, untracked:). Throws when
        git cannot answer any of the three questions. Callers wrap the result
        in @() so an empty answer counts as zero paths. -Paths limits every
        question to those repository-relative paths; empty means the whole
        tree. -PackageFolder names the folder the package is written to:
        untracked packages directly in it that this repository exported
        earlier are output, not source, and are left out. That applies only
        when its top folder in the repository has no tracked files: a build can
        include files from any folder that holds source.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [string[]]$Paths = @(),
        [string]$PackageFolder = ''
    )

    $ignoredFolder = ''
    if (-not [string]::IsNullOrWhiteSpace($PackageFolder)) {
        $ignoredFolder = [System.IO.Path]::GetFullPath($PackageFolder).TrimEnd('\', '/')
        $relativeFolder = ConvertTo-OmpRepositoryRelativePath -RepositoryRoot $RepositoryRoot -FullPath $ignoredFolder
        if ($relativeFolder -ne '') {
            $topFolder = @($relativeFolder -split '/')[0]
            $tracked = Invoke-SourceProvenanceGit -RepositoryRoot $RepositoryRoot -Arguments @('ls-files', '--', ":(top,literal,icase)$topFolder")
            if ($topFolder -eq '.' -or $tracked.ExitCode -ne 0 -or $tracked.Lines.Count -gt 0) {
                $ignoredFolder = ''
            }
        }
    }

    $questions = @(
        @{ Label = 'worktree';  Arguments = @('diff', '--name-only') },
        @{ Label = 'staged';    Arguments = @('diff', '--cached', '--name-only') },
        @{ Label = 'untracked'; Arguments = @('ls-files', '--others', '--exclude-standard') }
    )

    $pathspec = @()
    $scoped = @($Paths | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($scoped.Count -gt 0 -and -not ($scoped -contains '.')) {
        # ':(top,literal)' keeps each path relative to the repository root and
        # free of glob interpretation.
        $pathspec = @('--') + @($scoped | ForEach-Object { ':(top,literal)' + ([string]$_).Trim().Replace('\', '/') })
    }

    $changed = New-Object System.Collections.Generic.List[string]
    foreach ($question in $questions) {
        $answer = Invoke-SourceProvenanceGit -RepositoryRoot $RepositoryRoot -Arguments (@($question.Arguments) + $pathspec)
        if ($answer.ExitCode -ne 0) {
            throw "Could not determine whether the source tree of '$RepositoryRoot' is clean: 'git $($question.Arguments -join ' ')' exited with $($answer.ExitCode). $($answer.ErrorText) Refusing to stamp an unknown provenance."
        }

        foreach ($line in $answer.Lines) {
            if (-not [string]::IsNullOrWhiteSpace($line)) {
                if ($ignoredFolder -ne '' -and $question.Label -eq 'untracked' -and -not $line.StartsWith('"')) {
                    $file = [System.IO.Path]::GetFullPath((Join-Path $RepositoryRoot $line))
                    if ([string]::Equals((Split-Path -Parent $file), $ignoredFolder, [System.StringComparison]::OrdinalIgnoreCase) -and
                        (Test-OmpOwnUniversalPackage -RepositoryRoot $RepositoryRoot -Path $file)) {
                        continue
                    }
                }

                $changed.Add(('{0}: {1}' -f $question.Label, $line.Trim()))
            }
        }
    }

    return $changed.ToArray()
}

function ConvertTo-OmpRepositoryRelativePath {
    <#
    .SYNOPSIS
        Returns a full path relative to the repository root with forward
        slashes, '.' for the root itself, or '' for a path outside it.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [Parameter(Mandatory = $true)][string]$FullPath
    )

    $rootPrefix = $RepositoryRoot.TrimEnd('\', '/').Replace('\', '/') + '/'
    $candidate = $FullPath.TrimEnd('\', '/').Replace('\', '/') + '/'
    if (-not $candidate.StartsWith($rootPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        return ''
    }

    $relative = $candidate.Substring($rootPrefix.Length).TrimEnd('/')
    if ($relative -eq '') {
        return '.'
    }

    return $relative
}

function Get-OmpBuildInputPaths {
    <#
    .SYNOPSIS
        Expands project paths to every repository-relative path that shapes
        their build output: the paths themselves, the files MSBuild and NuGet
        pick up by location (Directory.Build.props and the like, in every
        folder from the project up to the repository root) and the folders
        those files import from, the files the projects link from outside
        their own folder, and the projects they reference, recursively.

    .DESCRIPTION
        Files picked up by location are returned even when they do not exist,
        so a new untracked one is seen. Values that use an MSBuild property
        other than MSBuildThisFileDirectory are not evaluated. The analyzer
        project that Directory.Build.targets references is left out on
        purpose: it reports diagnostics and adds no bytes to a package.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [Parameter(Mandatory = $true)][string[]]$Paths
    )

    $locatedFileNames = @(
        'Directory.Build.props', 'Directory.Build.targets', 'Directory.Build.rsp', 'Directory.Packages.props',
        'global.json', 'NuGet.config', 'NuGet.Config', 'nuget.config')
    $wildcards = [char[]]@('*', '?')
    $separators = [char[]]@('\', '/')

    $root = [System.IO.Path]::GetFullPath($RepositoryRoot).TrimEnd('\', '/')
    $result = [System.Collections.Generic.List[string]]::new()
    $derived = [System.Collections.Generic.List[string]]::new()
    $pending = [System.Collections.Generic.Queue[string]]::new()
    $seenProjects = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    $scannedFiles = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)

    foreach ($path in $Paths) {
        # The caller's own paths always reach git, which rejects an invalid one.
        $result.Add($path)
        $pending.Enqueue([System.IO.Path]::GetFullPath((Join-Path $root $path.Trim())))
    }

    while ($pending.Count -gt 0) {
        $project = $pending.Dequeue().TrimEnd('\', '/')
        if (-not $seenProjects.Add($project)) {
            continue
        }
        if ((ConvertTo-OmpRepositoryRelativePath -RepositoryRoot $root -FullPath $project) -eq '') {
            continue
        }

        $projectFolder = $project
        $projectFiles = @()
        if (Test-Path -LiteralPath $project -PathType Leaf) {
            $projectFolder = Split-Path -Parent $project
            $projectFiles = @($project)
        }
        elseif (Test-Path -LiteralPath $project -PathType Container) {
            $projectFiles = @(Get-ChildItem -LiteralPath $project -Filter '*.csproj' -File | ForEach-Object { $_.FullName })
        }
        $derived.Add($projectFolder)

        $buildFiles = [System.Collections.Generic.List[string]]::new()
        foreach ($projectFile in $projectFiles) {
            $buildFiles.Add($projectFile)
        }
        $folder = $projectFolder
        while ($true) {
            foreach ($name in $locatedFileNames) {
                $locatedFile = Join-Path $folder $name
                $derived.Add($locatedFile)
                if ($name -like '*.props' -or $name -like '*.targets') {
                    $buildFiles.Add($locatedFile)
                }
            }
            if ($folder.Length -le $root.Length) {
                break
            }
            $folder = Split-Path -Parent $folder
        }

        foreach ($buildFile in $buildFiles) {
            if (-not (Test-Path -LiteralPath $buildFile -PathType Leaf) -or -not $scannedFiles.Add($buildFile)) {
                continue
            }

            $buildFolder = Split-Path -Parent $buildFile
            $text = [string](Get-Content -LiteralPath $buildFile -Raw -Encoding UTF8)

            foreach ($match in [regex]::Matches($text, '<Import\s+[^>]*?Project="(?:\$\(MSBuildThisFileDirectory\))?([^"$*?]+)"')) {
                # An imported file can use others next to it, so its folder counts,
                # except for the repository root, which holds unrelated files.
                $imported = [System.IO.Path]::GetFullPath((Join-Path $buildFolder $match.Groups[1].Value))
                $derived.Add($imported)
                $importedFolder = Split-Path -Parent $imported
                if ((ConvertTo-OmpRepositoryRelativePath -RepositoryRoot $root -FullPath $importedFolder) -ne '.') {
                    $derived.Add($importedFolder)
                }
            }

            foreach ($match in [regex]::Matches($text, '<(ProjectReference|Content|None|Compile|EmbeddedResource)\s+[^>]*?Include="([^"]+)"')) {
                foreach ($value in ($match.Groups[2].Value -split ';')) {
                    $include = $value.Trim()
                    if ($include -eq '' -or $include.Contains('$') -or $include.Contains('@(') -or $include.Contains('%(')) {
                        continue
                    }

                    $wildcardAt = $include.IndexOfAny($wildcards)
                    if ($wildcardAt -ge 0) {
                        $include = $include.Substring(0, $include.LastIndexOfAny($separators, $wildcardAt) + 1)
                    }

                    $target = [System.IO.Path]::GetFullPath((Join-Path $buildFolder $include))
                    if ($match.Groups[1].Value -eq 'ProjectReference' -and $wildcardAt -lt 0) {
                        $pending.Enqueue($target)
                    }
                    elseif ($include.StartsWith('..', [System.StringComparison]::Ordinal)) {
                        $derived.Add($target)
                    }
                }
            }
        }
    }

    foreach ($fullPath in $derived) {
        $relative = ConvertTo-OmpRepositoryRelativePath -RepositoryRoot $root -FullPath $fullPath
        if ($relative -ne '' -and -not $result.Contains($relative)) {
            $result.Add($relative)
        }
    }

    return $result.ToArray()
}

function Get-OmpSourceProvenance {
    <#
    .SYNOPSIS
        Returns the source provenance of a repository checkout: HEAD commit SHA
        and whether the working tree is clean. Throws when git cannot answer,
        so a build never stamps an unknown state as clean. -Paths limits the
        clean-tree verdict to those repository-relative project paths and
        everything else their build reads (Get-OmpBuildInputPaths).
        -PackageFolder leaves out packages this repository exported there
        earlier (Get-ProvenanceChangedPaths).
    #>
    param(
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [string[]]$Paths = @(),
        [string]$PackageFolder = ''
    )

    $root = [System.IO.Path]::GetFullPath($RepositoryRoot)
    $head = Invoke-SourceProvenanceGit -RepositoryRoot $root -Arguments @('rev-parse', 'HEAD')
    if ($head.ExitCode -ne 0) {
        throw "Could not determine the source commit of '$root': $($head.ErrorText). Refusing to stamp an unknown provenance."
    }

    $judgedPaths = @($Paths | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($judgedPaths.Count -gt 0 -and -not ($judgedPaths -contains '.')) {
        $judgedPaths = @(Get-OmpBuildInputPaths -RepositoryRoot $root -Paths $judgedPaths)
    }
    $changedPaths = @(Get-ProvenanceChangedPaths -RepositoryRoot $root -Paths $judgedPaths -PackageFolder $PackageFolder)

    return [pscustomobject]@{
        RepositoryRoot = $root
        CommitSha      = ($head.Lines -join "`n").Trim()
        Dirty          = ($changedPaths.Count -gt 0)
        ChangedPaths   = ($changedPaths -join "`n")
    }
}

function Get-OmpSourceProvenanceOrNull {
    <#
    .SYNOPSIS
        Get-OmpSourceProvenance that returns $null instead of throwing when git
        cannot answer (for example a build from an exported source tree that is
        not a checkout). The package-build gate must fail closed and never use
        this; object builders use it so a non-checkout build omits the stamp
        instead of failing a build whose inputs are otherwise fine.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [string[]]$Paths = @()
    )

    try {
        return Get-OmpSourceProvenance -RepositoryRoot $RepositoryRoot -Paths $Paths
    }
    catch {
        return $null
    }
}

function Assert-OmpSourceTreeClean {
    <#
    .SYNOPSIS
        Fails a package build on a dirty source tree unless -AllowDirtySource
        is passed for local troubleshooting. Returns the provenance either way
        so the caller can stamp it into the package manifests. -Paths limits
        the verdict to those repository-relative project paths and their
        build inputs. -PackageFolder is the folder the package is written to.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [string[]]$Paths = @(),
        [string]$PackageFolder = '',
        [switch]$AllowDirtySource
    )

    $provenance = Get-OmpSourceProvenance -RepositoryRoot $RepositoryRoot -Paths $Paths -PackageFolder $PackageFolder
    if ($provenance.Dirty -and -not $AllowDirtySource) {
        throw ("Refusing to build a package from a dirty source tree in '{0}'. Commit the changes first, or rebuild with -AllowDirtySource for local troubleshooting (the package is then stamped sourceDirty=true). Uncommitted changes:`n{1}" -f $provenance.RepositoryRoot, $provenance.ChangedPaths)
    }

    return $provenance
}

function Get-OmpSharedSourceRoots {
    <#
    .SYNOPSIS
        Resolves the sibling repositories a consumer build compiles against:
        one entry per distinct repository behind the sharedDependencies of the
        consumer's omp-components.json, in the same order Check 14
        (validate-shared-dependencies.ps1) uses -- an explicit root, then the
        OpenModulePlatformRoot environment variable, then each dependency's
        repositoryPathHint relative to the consumer root. Each entry carries
        the union of the dependencies' consumers (component keys); an empty
        list means a dependency declared no consumers and counts for every
        component. Each entry also lists its Dependencies (projectPath plus
        consumers), so a build can judge only the project folders a published
        component compiles against, the way Check 14 does per projectPath.
        -PlatformRoot is the checkout the build selected for the platform. It
        is used for the platform's own dependencies, so the checkout that is
        verified is the one that is compiled against.
        The consumer's own root is never returned. Returns an
        empty array when the manifest is missing or declares no shared
        dependencies.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [string]$ExplicitRoot = '',
        [string]$PlatformRoot = ''
    )

    $root = [System.IO.Path]::GetFullPath($RepositoryRoot)
    $manifestPath = Join-Path $root 'omp-components.json'
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        return @()
    }

    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $property = $manifest.PSObject.Properties['sharedDependencies']
    if ($null -eq $property -or $null -eq $property.Value) {
        return @()
    }

    $byRoot = [ordered]@{}
    foreach ($dependency in @($property.Value)) {
        $siblingRoot = $ExplicitRoot
        $dependencyKey = $dependency.PSObject.Properties['repositoryKey']
        if ([string]::IsNullOrWhiteSpace($siblingRoot) -and $null -ne $dependencyKey -and [string]$dependencyKey.Value -eq 'openmoduleplatform') {
            $siblingRoot = $PlatformRoot
        }
        if ([string]::IsNullOrWhiteSpace($siblingRoot)) {
            $siblingRoot = $env:OpenModulePlatformRoot
        }
        if ([string]::IsNullOrWhiteSpace($siblingRoot)) {
            $hint = $dependency.PSObject.Properties['repositoryPathHint']
            if ($null -eq $hint -or [string]::IsNullOrWhiteSpace([string]$hint.Value)) {
                throw "A sharedDependencies entry in '$manifestPath' has no repositoryPathHint, so the repository it compiles against cannot be verified clean."
            }
            $siblingRoot = Join-Path $root ([string]$hint.Value)
        }
        elseif (-not [System.IO.Path]::IsPathRooted($siblingRoot)) {
            $siblingRoot = Join-Path $root $siblingRoot
        }

        $siblingRoot = [System.IO.Path]::GetFullPath($siblingRoot)
        if ([string]::Equals($siblingRoot.TrimEnd('\', '/'), $root.TrimEnd('\', '/'), [System.StringComparison]::OrdinalIgnoreCase)) {
            continue
        }

        $key = $siblingRoot.ToUpperInvariant()
        if (-not $byRoot.Contains($key)) {
            $keyProperty = $dependency.PSObject.Properties['repositoryKey']
            $byRoot[$key] = [pscustomobject]@{
                RepositoryKey  = $(if ($null -ne $keyProperty) { [string]$keyProperty.Value } else { '' })
                RepositoryRoot = $siblingRoot
                Consumers      = New-Object System.Collections.Generic.List[string]
                AllConsumers   = $false
                Dependencies   = New-Object System.Collections.Generic.List[object]
            }
        }

        $entry = $byRoot[$key]
        $consumersProperty = $dependency.PSObject.Properties['consumers']
        $consumers = @()
        if ($null -ne $consumersProperty -and $null -ne $consumersProperty.Value) {
            $consumers = @($consumersProperty.Value | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) })
        }
        if ($consumers.Count -eq 0) {
            $entry.AllConsumers = $true
        }
        foreach ($consumer in $consumers) {
            $entry.Consumers.Add(([string]$consumer).Trim())
        }

        $projectPathProperty = $dependency.PSObject.Properties['projectPath']
        $entry.Dependencies.Add([pscustomobject]@{
            ProjectPath  = $(if ($null -ne $projectPathProperty) { ([string]$projectPathProperty.Value).Trim() } else { '' })
            Consumers    = @($consumers | ForEach-Object { ([string]$_).Trim() })
            AllConsumers = ($consumers.Count -eq 0)
        })
    }

    return @($byRoot.Values)
}

function Test-OmpSharedSourceConsumedBy {
    <#
    .SYNOPSIS
        True when the component compiles against the shared source: it is
        listed among the dependency consumers, or a dependency on that
        repository declared no consumers at all.
    #>
    param(
        [Parameter(Mandatory = $true)][object]$SharedSource,
        [Parameter(Mandatory = $true)][string]$ComponentKey
    )

    if ($SharedSource.AllConsumers) {
        return $true
    }

    foreach ($consumer in $SharedSource.Consumers) {
        if ([string]::Equals($consumer, $ComponentKey, [System.StringComparison]::OrdinalIgnoreCase)) {
            return $true
        }
    }

    return $false
}

function Get-OmpSharedSourceProjectPaths {
    <#
    .SYNOPSIS
        Returns the projectPath values of the shared dependencies the
        component compiles against, in declaration order and without
        duplicates. A consumed dependency without a projectPath returns '.',
        the whole repository, because nothing narrower is declared.
    #>
    param(
        [Parameter(Mandatory = $true)][object]$SharedSource,
        [Parameter(Mandatory = $true)][string]$ComponentKey
    )

    $paths = New-Object System.Collections.Generic.List[string]
    foreach ($dependency in $SharedSource.Dependencies) {
        $consumed = [bool]$dependency.AllConsumers
        foreach ($consumer in $dependency.Consumers) {
            if ([string]::Equals($consumer, $ComponentKey, [System.StringComparison]::OrdinalIgnoreCase)) {
                $consumed = $true
            }
        }
        if (-not $consumed) {
            continue
        }

        $path = $dependency.ProjectPath
        if ([string]::IsNullOrWhiteSpace($path)) {
            $path = '.'
        }
        if (-not $paths.Contains($path)) {
            $paths.Add($path)
        }
    }

    return $paths.ToArray()
}

function Assert-OmpSharedSourcesClean {
    <#
    .SYNOPSIS
        Applies the dirty-tree gate to the sibling repositories a build
        compiles against. Callers pass only the shared sources consumed by the
        components this invocation actually publishes; a sibling that
        contributes no package bytes is none of the package's business. When
        an entry carries ProjectPaths, only those folders and the files their
        build reads from elsewhere in the sibling are judged: linked source,
        referenced projects, and repository-wide MSBuild and NuGet files. An
        unrelated untracked file is not part of what the component compiles
        against.
        Check 14 only warns about a dirty sibling -- the verification itself
        still succeeds there -- but a package build from one ships the
        uncommitted shared code under the consumer's unchanged version, so the
        package build refuses it exactly like a dirty own tree. A sibling that
        is missing or not a checkout cannot be verified and fails even with
        -AllowDirtySource: the build compiles against it, so its state is part
        of what ships.
    #>
    param(
        [Parameter(Mandatory = $true)][AllowEmptyCollection()][object[]]$SharedSources,
        [switch]$AllowDirtySource
    )

    $results = New-Object System.Collections.Generic.List[object]
    foreach ($shared in $SharedSources) {
        if (-not (Test-Path -LiteralPath $shared.RepositoryRoot -PathType Container)) {
            throw "Shared dependency repository '$($shared.RepositoryRoot)' was not found. The package build compiles against it, so it must be present and verified clean."
        }

        $paths = @()
        $pathsProperty = $shared.PSObject.Properties['ProjectPaths']
        if ($null -ne $pathsProperty -and $null -ne $pathsProperty.Value) {
            $paths = @($pathsProperty.Value)
        }

        $provenance = Assert-OmpSourceTreeClean -RepositoryRoot $shared.RepositoryRoot -Paths $paths -AllowDirtySource:$AllowDirtySource
        $results.Add([pscustomobject]@{
            RepositoryKey  = $shared.RepositoryKey
            RepositoryRoot = $provenance.RepositoryRoot
            CommitSha      = $provenance.CommitSha
            Dirty          = $provenance.Dirty
        })
    }

    return $results.ToArray()
}
