# Pester assertions are supplied by the repository's pinned module.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

Describe 'Module SQL validator cache identity' {
    BeforeAll {
        $script:IdentitySource = Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\omp\get-module-sql-validator-identity.ps1'

        function Invoke-ValidatorIdentity {
            param([Parameter(Mandatory = $true)][string]$Root)

            $scriptPath = Join-Path $Root 'scripts\omp\get-module-sql-validator-identity.ps1'
            $json = (& $scriptPath | Out-String).Trim()
            if ($LASTEXITCODE -ne 0) { throw "Identity script failed ($LASTEXITCODE): $json" }
            return $json | ConvertFrom-Json
        }

        function New-IdentityFixtureTemplate {
            <#
            .SYNOPSIS
            Builds the committed outer fixture once: the two validator scripts,
            their shared support file and the tool sources, plus one git commit.
            Every It file-copies it (Copy-IdentityFixture) instead of running
            git init/add/commit again.
            #>
            param([Parameter(Mandatory = $true)][string]$TemplateRoot)

            $scripts = Join-Path $TemplateRoot 'scripts\omp'
            $tools = Join-Path $TemplateRoot 'tools\ModuleSqlGuard'
            $null = New-Item -ItemType Directory -Path $scripts -Force
            $null = New-Item -ItemType Directory -Path $tools -Force
            Copy-Item -LiteralPath $script:IdentitySource -Destination (Join-Path $scripts 'get-module-sql-validator-identity.ps1')
            Copy-Item -LiteralPath (Join-Path (Split-Path -Parent $script:IdentitySource) 'module-sql-validator-support.ps1') -Destination $scripts
            [IO.File]::WriteAllText((Join-Path $scripts 'Test-ModuleSqlGuards.ps1'), '# guard v1')
            [IO.File]::WriteAllText((Join-Path $scripts 'validate-module-definitions.ps1'), '# definitions v1')
            [IO.File]::WriteAllText((Join-Path $tools 'Program.cs'), '// validator v1')
            [IO.File]::WriteAllText((Join-Path $tools 'ModuleSqlGuard.csproj'), '<Project Sdk="Microsoft.NET.Sdk" />')
            & git -C $TemplateRoot init --quiet
            & git -C $TemplateRoot add -A
            & git -C $TemplateRoot -c user.name=omp-test -c user.email=omp-test@example.invalid commit --quiet -m 'validator fixture'
            if ($LASTEXITCODE -ne 0) { throw 'Could not create the validator identity fixture.' }
            $head = (& git -C $TemplateRoot rev-parse HEAD).Trim()
            return [pscustomobject]@{ Root = $TemplateRoot; Head = $head }
        }

        function Copy-IdentityFixture {
            <#
            .SYNOPSIS
            File-copies the committed template (including its .git directory,
            which keeps the history, the HEAD commit and the local git config)
            to a fresh root. Replaces the per-It git init/add/commit cycle.
            #>
            param(
                [Parameter(Mandatory = $true)][string]$DestinationRoot
            )

            if (Test-Path -LiteralPath $DestinationRoot) {
                throw "Copy-IdentityFixture destination already exists: $DestinationRoot"
            }
            $null = New-Item -ItemType Directory -Path $DestinationRoot -Force
            Get-ChildItem -LiteralPath $script:identityTemplate.Root -Force |
                Copy-Item -Destination $DestinationRoot -Recurse -Force
            if (-not (Test-Path -LiteralPath (Join-Path $DestinationRoot '.git') -PathType Container)) {
                throw "Identity fixture copy missed the .git directory: $DestinationRoot"
            }
        }

        function New-AloneIdentityTemplate {
            <#
            .SYNOPSIS
            Builds the committed stand-alone fixture once: only the two
            validator stand-ins beside the identity script, plus one git commit.
            Complete-AloneFixture file-copies it per It instead of running git
            init/add/commit again.
            #>
            param([Parameter(Mandatory = $true)][string]$TemplateRoot)

            $aloneScripts = Join-Path $TemplateRoot 'scripts\omp'
            $null = New-Item -ItemType Directory -Path $aloneScripts -Force
            Set-Content -LiteralPath (Join-Path $aloneScripts 'Test-ModuleSqlGuards.ps1') -Value '# guard stand-in' -Encoding ASCII
            Set-Content -LiteralPath (Join-Path $aloneScripts 'validate-module-definitions.ps1') -Value '# definition validator stand-in' -Encoding ASCII
            Copy-Item -LiteralPath $script:IdentitySource -Destination $aloneScripts
            & git -C $TemplateRoot -c init.defaultBranch=main init --quiet
            & git -C $TemplateRoot add -A
            & git -C $TemplateRoot -c user.name=omp-test -c user.email=omp-test@example.invalid commit --quiet -m 'fixture commit'
            if ($LASTEXITCODE -ne 0) { throw 'Could not create the stand-alone identity fixture.' }
            return [pscustomobject]@{ Root = $TemplateRoot }
        }

        $script:identityTemplate = New-IdentityFixtureTemplate -TemplateRoot (Join-Path ([System.IO.Path]::GetTempPath()) ('omp-identity-template-' + [Guid]::NewGuid().ToString('N')))
        $script:aloneTemplate = New-AloneIdentityTemplate -TemplateRoot (Join-Path ([System.IO.Path]::GetTempPath()) ('omp-alone-template-' + [Guid]::NewGuid().ToString('N')))
    }

    AfterAll {
        foreach ($template in @($script:identityTemplate, $script:aloneTemplate)) {
            if ($null -ne $template -and (Test-Path -LiteralPath $template.Root -PathType Container)) {
                Remove-Item -LiteralPath $template.Root -Recurse -Force
            }
        }
    }

    BeforeEach {
        # One local file copy (including .git, which keeps the committed
        # history, the HEAD commit and the local git config) instead of the
        # git init/add/commit cycle.
        $script:Root = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
        Copy-IdentityFixture -DestinationRoot $script:Root
        $script:Scripts = Join-Path $script:Root 'scripts\omp'
        $script:Tools = Join-Path $script:Root 'tools\ModuleSqlGuard'
        $script:Head = $script:identityTemplate.Head
    }

    It 'Returns the resolved checkout and HEAD and is stable without an input change' {
        $first = Invoke-ValidatorIdentity -Root $script:Root
        $second = Invoke-ValidatorIdentity -Root $script:Root

        $first.schemaVersion | Should -Be 1
        $first.platformRoot | Should -Be $script:Root
        $first.headCommit | Should -Be $script:Head
        $first.contentSha256 | Should -Match '^[0-9a-f]{64}$'
        $first.cacheKey | Should -Match '^[0-9a-f]{64}$'
        $second.cacheKey | Should -Be $first.cacheKey
    }

    It 'Changes for uncommitted edits to either validator or the tool source' {
        $original = Invoke-ValidatorIdentity -Root $script:Root
        $inputs = @(
            (Join-Path $script:Scripts 'Test-ModuleSqlGuards.ps1'),
            (Join-Path $script:Scripts 'validate-module-definitions.ps1'),
            (Join-Path $script:Tools 'Program.cs')
        )
        foreach ($input in $inputs) {
            [IO.File]::AppendAllText($input, [Environment]::NewLine + '# uncommitted guard change')
            $changed = Invoke-ValidatorIdentity -Root $script:Root
            $changed.contentSha256 | Should -Not -Be $original.contentSha256
            $changed.cacheKey | Should -Not -Be $original.cacheKey
        }
    }

    It 'Includes untracked tool sources and excludes generated bin and obj content' {
        $original = Invoke-ValidatorIdentity -Root $script:Root
        [IO.File]::WriteAllText((Join-Path $script:Tools 'NewGuard.cs'), '// new uncommitted source')
        $withSource = Invoke-ValidatorIdentity -Root $script:Root
        $withSource.contentSha256 | Should -Not -Be $original.contentSha256

        foreach ($folder in @('bin', 'obj')) {
            $output = Join-Path $script:Tools $folder
            $null = New-Item -ItemType Directory -Path $output -Force
            [IO.File]::WriteAllText((Join-Path $output 'generated.txt'), 'not a validator input')
        }
        $withOutput = Invoke-ValidatorIdentity -Root $script:Root
        $withOutput.contentSha256 | Should -Be $withSource.contentSha256
    }

    Context 'Copied on its own into a consumer fixture' {
        # Consumer test suites build a stand-in platform checkout and copy this one script
        # into it: beside stand-ins for the two validator scripts, with or without a tool
        # folder, and never with module-sql-validator-support.ps1. The script has to work
        # there, so it must not depend on any neighbouring file.
        BeforeEach {
            $script:Alone = Join-Path $TestDrive ('alone-' + [Guid]::NewGuid().ToString('N'))
            $script:AloneScripts = Join-Path $script:Alone 'scripts\omp'

            function Complete-AloneFixture {
                # The committed stand-alone template merged into the fixture
                # dir (an It may have added its own files first) plus one
                # commit when the It added anything, instead of the git
                # init/add/commit cycle. The merge keeps the template history
                # and local git config, and the commit keeps files the It added
                # before this call tracked, so 'git checkout --' keeps working
                # on them. An It that added nothing keeps the template HEAD.
                if (-not (Test-Path -LiteralPath $script:Alone -PathType Container)) {
                    $null = New-Item -ItemType Directory -Path $script:Alone -Force
                }
                Get-ChildItem -LiteralPath $script:aloneTemplate.Root -Force |
                    Copy-Item -Destination $script:Alone -Recurse -Force
                & git -C $script:Alone add -A
                if ($LASTEXITCODE -ne 0) { throw 'Could not stage the stand-alone identity fixture.' }
                $previousPreference = $ErrorActionPreference
                $ErrorActionPreference = 'Continue'
                try {
                    $pending = (& git -C $script:Alone status --porcelain 2>&1 | Out-String)
                    $statusExitCode = $LASTEXITCODE
                }
                finally {
                    $ErrorActionPreference = $previousPreference
                }
                if ($statusExitCode -ne 0) { throw 'Could not read the stand-alone identity fixture status.' }
                if (-not [string]::IsNullOrWhiteSpace($pending)) {
                    & git -C $script:Alone -c user.name=omp-test -c user.email=omp-test@example.invalid commit --quiet -m 'fixture commit'
                    if ($LASTEXITCODE -ne 0) { throw 'Could not create the stand-alone identity fixture.' }
                }
            }
        }

        It 'Produces an identity with only the two validator stand-ins beside it' {
            Complete-AloneFixture
            @(Get-ChildItem -LiteralPath $script:AloneScripts -File).Name | Sort-Object |
                Should -Be @('get-module-sql-validator-identity.ps1', 'Test-ModuleSqlGuards.ps1', 'validate-module-definitions.ps1')

            $identity = Invoke-ValidatorIdentity -Root $script:Alone

            $identity.schemaVersion | Should -Be 1
            $identity.platformRoot | Should -Be $script:Alone
            $identity.contentSha256 | Should -Match '^[0-9a-f]{64}$'
            $identity.cacheKey | Should -Match '^[0-9a-f]{64}$'
            (Invoke-ValidatorIdentity -Root $script:Alone).cacheKey | Should -Be $identity.cacheKey

            [IO.File]::AppendAllText((Join-Path $script:AloneScripts 'Test-ModuleSqlGuards.ps1'), 'dirty')
            (Invoke-ValidatorIdentity -Root $script:Alone).cacheKey | Should -Not -Be $identity.cacheKey
        }

        It 'Produces an identity with a tool folder that has sources but no project file' {
            $tool = Join-Path $script:Alone 'tools\ModuleSqlGuard'
            $null = New-Item -ItemType Directory -Path $tool -Force
            [IO.File]::WriteAllText((Join-Path $tool 'Guard.cs'), 'clean fixture')
            Complete-AloneFixture

            $identity = Invoke-ValidatorIdentity -Root $script:Alone
            $identity.cacheKey | Should -Match '^[0-9a-f]{64}$'

            [IO.File]::AppendAllText((Join-Path $tool 'Guard.cs'), 'dirty')
            (Invoke-ValidatorIdentity -Root $script:Alone).cacheKey | Should -Not -Be $identity.cacheKey
            & git -C $script:Alone checkout -- 'tools/ModuleSqlGuard/Guard.cs'
            (Invoke-ValidatorIdentity -Root $script:Alone).cacheKey | Should -Be $identity.cacheKey
        }

        It 'Has no reference to a neighbouring script file' {
            # The cheap guard against the dependency coming back: no dot-sourcing and no
            # use of its own folder to find another file.
            $source = [IO.File]::ReadAllText($script:IdentitySource)
            $source | Should -Not -Match '(?m)^\s*\.\s+\('
            $source | Should -Not -Match 'Join-Path\s+\$PSScriptRoot\s+''[^''.]'
        }
    }

    Context 'A validator built from referenced projects and linked rule sources' {
        BeforeEach {
            # The shape of the real validator: the tool project references a runtime
            # project, which references a second project and compiles the rule in from a
            # folder that belongs to no project.
            $script:Runtime = Join-Path $script:Root 'Runtime'
            $script:Contracts = Join-Path $script:Root 'Contracts'
            $script:Shared = Join-Path $script:Root 'shared'
            $script:Unrelated = Join-Path $script:Root 'Portal'
            foreach ($folder in @($script:Runtime, $script:Contracts, $script:Shared, $script:Unrelated)) {
                $null = New-Item -ItemType Directory -Path $folder -Force
            }
            [IO.File]::WriteAllText((Join-Path $script:Tools 'ModuleSqlGuard.csproj'),
                '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="../../Runtime/Runtime.csproj" /></ItemGroup></Project>')
            [IO.File]::WriteAllText((Join-Path $script:Runtime 'Runtime.csproj'),
                '<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="..\Contracts\Contracts.csproj" /><Compile Include="..\shared\OwnershipRule.cs" Link="Rules\OwnershipRule.cs" /></ItemGroup></Project>')
            [IO.File]::WriteAllText((Join-Path $script:Runtime 'Service.cs'), '// runtime v1')
            [IO.File]::WriteAllText((Join-Path $script:Contracts 'Contracts.csproj'), '<Project Sdk="Microsoft.NET.Sdk" />')
            [IO.File]::WriteAllText((Join-Path $script:Contracts 'Contract.cs'), '// contract v1')
            [IO.File]::WriteAllText((Join-Path $script:Shared 'OwnershipRule.cs'), '// rule v1')
            [IO.File]::WriteAllText((Join-Path $script:Shared 'NotCompiledIn.cs'), '// not part of the validator')
            [IO.File]::WriteAllText((Join-Path $script:Unrelated 'Page.cs'), '// portal v1')
            [IO.File]::WriteAllText((Join-Path $script:Root 'Directory.Build.props'), '<Project />')
        }

        It 'Changes when <Name> changes' -ForEach @(
            @{ Name = 'the rule source compiled in from outside every project'; Path = 'shared\OwnershipRule.cs' }
            @{ Name = 'a source of the directly referenced project'; Path = 'Runtime\Service.cs' }
            @{ Name = 'a source of a transitively referenced project'; Path = 'Contracts\Contract.cs' }
            @{ Name = 'a referenced project file'; Path = 'Runtime\Runtime.csproj' }
            @{ Name = 'the repository-wide build property file'; Path = 'Directory.Build.props' }
            @{ Name = 'the helper both validator scripts share'; Path = 'scripts\omp\module-sql-validator-support.ps1' }
        ) {
            $original = Invoke-ValidatorIdentity -Root $script:Root
            [IO.File]::AppendAllText((Join-Path $script:Root $Path), ' ')
            $changed = Invoke-ValidatorIdentity -Root $script:Root

            $changed.contentSha256 | Should -Not -Be $original.contentSha256
            $changed.cacheKey | Should -Not -Be $original.cacheKey
        }

        It 'Stays the same when <Name> changes' -ForEach @(
            @{ Name = 'a project the validator does not reference'; Path = 'Portal\Page.cs' }
            @{ Name = 'a file beside the rule that no project compiles in'; Path = 'shared\NotCompiledIn.cs' }
            @{ Name = 'build output of a referenced project'; Path = 'Runtime\obj\generated.cs' }
            @{ Name = 'package output staged below a referenced project'; Path = 'Runtime\artifacts\staged\Copy.cs' }
            @{ Name = 'an editor folder below a referenced project'; Path = 'Runtime\.vs\cache.cs' }
        ) {
            $original = Invoke-ValidatorIdentity -Root $script:Root
            $target = Join-Path $script:Root $Path
            $null = New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force
            [IO.File]::AppendAllText($target, '// changed')
            $changed = Invoke-ValidatorIdentity -Root $script:Root

            $changed.contentSha256 | Should -Be $original.contentSha256
        }

        It 'Fails instead of describing a validator whose project list cannot be followed' {
            Remove-Item -LiteralPath (Join-Path $script:Contracts 'Contracts.csproj')

            { Invoke-ValidatorIdentity -Root $script:Root } | Should -Throw '*references a project that does not exist*'
        }
    }
}
