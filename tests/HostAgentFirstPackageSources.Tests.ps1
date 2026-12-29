# Pester assertions are supplied by the repository's pinned module.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

Describe 'HostAgent-first package content' {
    BeforeAll {
        $repositoryRoot = Split-Path -Parent $PSScriptRoot
        $sourcePath = Join-Path $repositoryRoot 'scripts\deployment\package-hostagent-first.ps1'
        $tokens = $null
        $errors = $null
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($sourcePath, [ref]$tokens, [ref]$errors)
        $errors.Count | Should -Be 0

        # Load declarations only; the packaging body never runs.
        $functionText = @($ast.EndBlock.Statements |
                Where-Object { $_ -is [System.Management.Automation.Language.FunctionDefinitionAst] } |
                ForEach-Object { $_.Extent.Text }) -join [Environment]::NewLine
        . ([scriptblock]::Create($functionText))
        . (Join-Path $repositoryRoot 'scripts\bootstrap-secret-fields.ps1')

        # The statements that turn the configuration into the JSON that is shipped.
        $serializeText = @($ast.EndBlock.Statements |
                Where-Object {
                    $_ -is [System.Management.Automation.Language.AssignmentStatementAst] -and
                    $_.Left.Extent.Text -match '^\$bootstrapConfig(\.|Json$)'
                } | ForEach-Object { $_.Extent.Text }) -join [Environment]::NewLine
        $serializeText | Should -Not -BeNullOrEmpty

        function Add-SourceRepository {
            param([string]$Path, [string]$RepositoryKey, [string]$DefinitionName, [string]$Sql)

            [void](New-Item -ItemType Directory -Path (Join-Path $Path 'sql') -Force)
            [System.IO.File]::WriteAllText((Join-Path $Path 'omp-components.json'),
                ('{"repositoryKey":"' + $RepositoryKey + '","moduleDefinitions":[{"path":"' + $DefinitionName + '"}]}'))
            [System.IO.File]::WriteAllText((Join-Path $Path $DefinitionName), '{"sqlScripts":[{"path":"sql/1-setup.sql"}]}')
            [System.IO.File]::WriteAllText((Join-Path $Path 'sql\1-setup.sql'), $Sql)
        }
    }

    BeforeEach {
        $workspace = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
        $platformRoot = Join-Path $workspace 'Platform'
        $viewerRoot = Join-Path $workspace 'Viewer'
        Add-SourceRepository -Path $platformRoot -RepositoryKey 'platform' -DefinitionName 'platform.json' -Sql 'SELECT 1;'
        Add-SourceRepository -Path $viewerRoot -RepositoryKey 'viewer' -DefinitionName 'viewer.json' -Sql 'SELECT 2;'
    }

    It 'ships no configured secret in the sample bootstrap config' {
        $bootstrapConfig = [ordered]@{
            security = [ordered]@{
                portableEncryptionKey = 'synthetic-secret-key'
                portableEncryptionKeyEnvironmentVariable = 'SAMPLE_KEY'
            }
            sql = [ordered]@{ server = 'localhost'; password = 'synthetic-secret-sql' }
            hostAgent = [ordered]@{
                serviceAccountPassword = 'synthetic-secret-service'
                serviceAppPassword = 'synthetic-secret-app'
                iisAppPoolPassword = 'synthetic-secret-pool'
                iisAppPoolOverrides = @{ sample_web = @{ UserName = 'DOMAIN\Web'; Password = 'synthetic-secret-web' } }
                serviceAppIdentityOverrides = @{ sample_job = @{ UserName = 'DOMAIN\Job'; Password = 'synthetic-secret-job' } }
            }
        }

        . ([scriptblock]::Create($serializeText))

        $bootstrapConfigJson | Should -Not -Match 'synthetic-secret'
        $shipped = $bootstrapConfigJson | ConvertFrom-Json
        $shipped.sql.server | Should -Be 'localhost'
        $shipped.security.portableEncryptionKeyEnvironmentVariable | Should -Be 'SAMPLE_KEY'
        $shipped.hostAgent.iisAppPoolOverrides.sample_web.UserName | Should -Be 'DOMAIN\Web'
        $shipped.hostAgent.serviceAppIdentityOverrides.sample_job.Password | Should -Be ''
    }

    It 'uses only the platform, viewer and configured repositories' {
        Add-SourceRepository -Path (Join-Path $workspace 'Configured') -RepositoryKey 'configured' -DefinitionName 'configured.json' -Sql 'SELECT 3;'
        Add-SourceRepository -Path (Join-Path $workspace 'Private') -RepositoryKey 'private' -DefinitionName 'private.json' -Sql 'SELECT 4;'

        $roots = @(Get-DeveloperSourceRoots -ConfiguredRootsText '..\Configured' -ConfigDirectory $platformRoot -RepositoryRoot $platformRoot -OpenDocViewerRoot $viewerRoot)

        ($roots | ForEach-Object { Split-Path -Leaf $_ }) -join ',' | Should -Be 'Platform,Viewer,Configured'
    }

    It 'warns about unselected sibling repositories without packaging them' {
        Add-SourceRepository -Path (Join-Path $workspace 'Extra') -RepositoryKey 'extra' -DefinitionName 'extra.json' -Sql 'SELECT 3;'

        $result = @(Get-DeveloperSourceRoots -ConfiguredRootsText '' -ConfigDirectory $platformRoot -RepositoryRoot $platformRoot -OpenDocViewerRoot $viewerRoot 3>&1)
        $roots = @($result | Where-Object { $_ -is [string] })
        $warnings = @($result | Where-Object { $_ -is [System.Management.Automation.WarningRecord] })

        ($roots | ForEach-Object { Split-Path -Leaf $_ }) -join ',' | Should -Be 'Platform,Viewer'
        @($warnings).Count | Should -Be 1
        [string]$warnings[0] | Should -Match 'Extra'
        [string]$warnings[0] | Should -Match 'DeveloperSource\.SourceRoot'
        [string]$warnings[0] | Should -Match '-AdditionalSourceRoots'
    }

    It 'does not warn when every sibling repository is selected' {
        Add-SourceRepository -Path (Join-Path $workspace 'Extra') -RepositoryKey 'extra' -DefinitionName 'extra.json' -Sql 'SELECT 3;'

        $result = @(Get-DeveloperSourceRoots -ConfiguredRootsText '..\Extra' -ConfigDirectory $platformRoot -RepositoryRoot $platformRoot -OpenDocViewerRoot $viewerRoot 3>&1)
        $roots = @($result | Where-Object { $_ -is [string] })
        $warnings = @($result | Where-Object { $_ -is [System.Management.Automation.WarningRecord] })

        ($roots | ForEach-Object { Split-Path -Leaf $_ }) -join ',' | Should -Be 'Platform,Viewer,Extra'
        @($warnings).Count | Should -Be 0
    }

    It 'adds the repositories passed on the command line to the configured ones' {
        Add-SourceRepository -Path (Join-Path $workspace 'Configured') -RepositoryKey 'configured' -DefinitionName 'configured.json' -Sql 'SELECT 3;'
        Add-SourceRepository -Path (Join-Path $workspace 'Extra') -RepositoryKey 'extra' -DefinitionName 'extra.json' -Sql 'SELECT 4;'
        $selectText = @($ast.EndBlock.Statements |
                Where-Object {
                    $_ -is [System.Management.Automation.Language.AssignmentStatementAst] -and
                    $_.Left.Extent.Text -eq '$developerSourceRoots'
                } | ForEach-Object { $_.Extent.Text }) -join [Environment]::NewLine
        $RepositoryRoot = $platformRoot
        $OpenDocViewerRoot = $viewerRoot
        $configDirectory = $platformRoot
        $developerSourceRootText = '..\Configured'
        $AdditionalSourceRoots = Join-Path $workspace 'Extra'

        . ([scriptblock]::Create($selectText))

        ($developerSourceRoots | ForEach-Object { Split-Path -Leaf $_ }) -join ',' | Should -Be 'Platform,Viewer,Configured,Extra'
    }

    It 'keeps the requested repository when a second checkout of it is configured' {
        Add-SourceRepository -Path (Join-Path $workspace 'PlatformOld') -RepositoryKey 'platform' -DefinitionName 'platform.json' -Sql 'SELECT 0;'

        $result = @(Get-DeveloperSourceRoots -ConfiguredRootsText '..\PlatformOld' -ConfigDirectory $platformRoot -RepositoryRoot $platformRoot -OpenDocViewerRoot $viewerRoot 3>&1)
        $roots = @($result | Where-Object { $_ -is [string] })
        $warnings = @($result | Where-Object { $_ -is [System.Management.Automation.WarningRecord] })

        ($roots | ForEach-Object { Split-Path -Leaf $_ }) -join ',' | Should -Be 'Platform,Viewer'
        $warnings.Count | Should -Be 1
        [string]$warnings[0] | Should -Match "Skipping source root '.*PlatformOld'"
    }

    It 'names a sibling repository whose manifest cannot be read' {
        $null = New-Item -ItemType Directory -Path (Join-Path $workspace 'Broken')
        [System.IO.File]::WriteAllText((Join-Path $workspace 'Broken\omp-components.json'), '{ broken')

        $result = @(Get-DeveloperSourceRoots -ConfiguredRootsText '' -ConfigDirectory $platformRoot -RepositoryRoot $platformRoot -OpenDocViewerRoot $viewerRoot 3>&1)
        $warnings = @($result | Where-Object { $_ -is [System.Management.Automation.WarningRecord] })

        $warnings.Count | Should -Be 1
        [string]$warnings[0] | Should -Match 'were not selected.*Broken'
    }

    It 'stops when two repositories supply different SQL under the same package path' {
        $destination = Join-Path $workspace 'package'
        Copy-ModuleDefinitionsFromManifest -ManifestPath (Join-Path $platformRoot 'omp-components.json') -RepositoryRoot $platformRoot -Destination $destination

        { Copy-ModuleDefinitionsFromManifest -ManifestPath (Join-Path $viewerRoot 'omp-components.json') -RepositoryRoot $viewerRoot -Destination $destination } |
            Should -Throw '*different content*1-setup.sql*'
        [System.IO.File]::ReadAllText((Join-Path $destination 'sql\1-setup.sql')) | Should -Be 'SELECT 1;'
    }

    It 'accepts the same content from two repositories' {
        [System.IO.File]::WriteAllText((Join-Path $viewerRoot 'sql\1-setup.sql'), 'SELECT 1;')
        $destination = Join-Path $workspace 'package'
        foreach ($root in @($platformRoot, $viewerRoot)) {
            Copy-ModuleDefinitionsFromManifest -ManifestPath (Join-Path $root 'omp-components.json') -RepositoryRoot $root -Destination $destination
        }

        Test-Path -LiteralPath (Join-Path $destination 'viewer.json') | Should -BeTrue
    }
}
