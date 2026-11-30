# Pester assertions are supplied by the repository's pinned module.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

Describe 'Sentinel installer start settings' {
    BeforeAll {
        $sourcePath = Join-Path $PSScriptRoot '..\scripts\omp\Install-HostAgentSentinel.ps1'
        $tokens = $null
        $errors = $null
        $script:installer = [System.Management.Automation.Language.Parser]::ParseFile($sourcePath, [ref]$tokens, [ref]$errors)
        $errors.Count | Should -Be 0
        $definition = $script:installer.Find({
            param($node)
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
                $node.Name -eq 'Set-SentinelStartSettings'
        }, $true)
        . ([scriptblock]::Create($definition.Extent.Text))
    }

    It 'defaults to enabling three start attempts' {
        $parameters = $script:installer.ParamBlock.Parameters
        ($parameters | Where-Object { $_.Name.VariablePath.UserPath -eq 'StartHostAgentAfterFailedStart' }).DefaultValue.Value |
            Should -BeExactly 'true'
        ($parameters | Where-Object { $_.Name.VariablePath.UserPath -eq 'StartAttempts' }).DefaultValue.Value |
            Should -Be 3
    }

    It 'adds the new settings to an existing configuration and preserves other settings' {
        $configPath = Join-Path $TestDrive 'legacy.exe.config'
        [IO.File]::WriteAllText($configPath, @'
<configuration>
  <appSettings>
    <add key="FaultRecheckSeconds" value="42" />
  </appSettings>
</configuration>
'@)

        Set-SentinelStartSettings -ConfigPath $configPath -StartHostAgentAfterFailedStart 'true' -StartAttempts 3

        $config = New-Object System.Xml.XmlDocument
        $config.Load($configPath)
        $config.SelectSingleNode("//add[@key='StartHostAgentAfterFailedStart']").GetAttribute('value') | Should -BeExactly 'true'
        $config.SelectSingleNode("//add[@key='StartAttempts']").GetAttribute('value') | Should -Be '3'
        $config.SelectSingleNode("//add[@key='FaultRecheckSeconds']").GetAttribute('value') | Should -Be '42'
    }

    It 'replaces the start settings on reinstall without adding duplicates' {
        $configPath = Join-Path $TestDrive 'current.exe.config'
        [IO.File]::WriteAllText($configPath, @'
<configuration>
  <appSettings>
    <add key="starthostagentafterfailedstart" value="true" />
    <add key="StartAttempts" value="3" />
  </appSettings>
</configuration>
'@)

        Set-SentinelStartSettings -ConfigPath $configPath -StartHostAgentAfterFailedStart 'False' -StartAttempts 5

        $config = New-Object System.Xml.XmlDocument
        $config.Load($configPath)
        $config.SelectNodes('/configuration/appSettings/add').Count | Should -Be 2
        $config.SelectSingleNode("//add[@key='StartHostAgentAfterFailedStart']").GetAttribute('value') | Should -BeExactly 'false'
        $config.SelectSingleNode("//add[@key='StartAttempts']").GetAttribute('value') | Should -Be '5'
    }
}
