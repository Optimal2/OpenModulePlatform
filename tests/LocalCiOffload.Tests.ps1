# Exercise the Tests step without running the surrounding build or cache writer.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

Describe 'Local CI test offload' {
    BeforeAll {
        $source = Split-Path -Parent $PSScriptRoot
        . (Join-Path $source 'scripts/local-ci-telemetry.ps1')
        $ast = (Get-Command (Join-Path $source 'scripts/local-ci.ps1')).ScriptBlock.Ast
        $step = $ast.Find({
            param($node)
            $node -is [Management.Automation.Language.CommandAst] -and
                $node.GetCommandName() -eq 'New-GateStep' -and $node.CommandElements[1].Value -eq 'Tests'
        }, $true).CommandElements[2].ScriptBlock
        # Substitute three fixture projects for the first statement (the project list).
        $runTests = [scriptblock]::Create(($step.EndBlock.Statements | Select-Object -Skip 1) -join "`n")
        $projects = @('Remote', 'Split', 'Full')
        $repoRoot = Join-Path $TestDrive 'sample repository'
        $localCiTrxRoot = Join-Path $repoRoot 'test results'
        $guards = New-Item -ItemType Directory -Path (Join-Path $repoRoot 'scripts/omp') -Force
        Copy-Item (Join-Path $source 'scripts/omp/assert-tests-executed.ps1') $guards.FullName
        foreach ($project in $projects) {
            $null = New-Item -ItemType File -Path (Join-Path $repoRoot "$project/$project.csproj") -Force
        }
        $adapter = Join-Path $repoRoot 'fake adapter.py'
        @'
from pathlib import Path
import json, sys
root, results = map(Path, sys.argv[1:])
assert root == Path.cwd() and results.is_dir() and not list(results.iterdir())
mode = (root / "mode").read_text().strip()
(results / "called").touch()
if mode in ("1", "3", "4"):
    sys.exit(int(mode))
if mode == "missing":
    sys.exit(0)
remote = results / "offload" / "nested"
remote.mkdir(parents=True)
projects = {"Remote": "", "Split": "FullyQualifiedName~Some.Test|" * 900 + "Category=Local"}
for name in projects:
    if mode == "no-remote" and name == "Remote":
        continue
    count = 0 if mode == "zero" and name == "Remote" else 2
    (remote / (name + ".trx")).write_text(f'<TestRun><ResultSummary><Counters total="2" executed="{count}"/></ResultSummary></TestRun>')
if mode == "unknown":
    projects["Other"] = ""
if mode == "null":
    projects["Remote"] = None
data = json.dumps({"projects": projects})
(results / "offload.json").write_text("{" if mode == "broken" else data)
'@ | Set-Content -LiteralPath $adapter -Encoding ascii
        # Alias dotnet to native Python so "test" is the script name and the
        # filter crosses the real Windows process boundary as a single argument.
        @'
from pathlib import Path
import sys
args = sys.argv
results = Path(args[args.index("--results-directory") + 1])
name = args[args.index("--logger") + 1].split("=")[1]
if "--filter" in args:
    assert name == "Split.local.trx"
    assert args[args.index("--filter") + 1] == "FullyQualifiedName~Some.Test|" * 900 + "Category=Local"
else:
    assert name == Path(args[1]).stem + ".trx"
if name == "Full.trx" and Path("mode").read_text().strip() == "no-local":
    name = "unrelated.trx"
(results / name).write_text('<TestRun><ResultSummary><Counters total="1" executed="1"/></ResultSummary></TestRun>')
'@ | Set-Content -LiteralPath (Join-Path $repoRoot 'test') -Encoding ascii
    }

    BeforeEach {
        $savedAdapter = $env:LOCAL_CI_OFFLOAD
        $savedActions = $env:GITHUB_ACTIONS
        $env:LOCAL_CI_OFFLOAD = $adapter
        $env:GITHUB_ACTIONS = $null
        $script:testsOffloaded = $false
        Push-Location $repoRoot
        Set-Alias -Name dotnet -Value python -Scope Local
        Set-Content mode ok -Encoding ascii
    }
    AfterEach {
        Pop-Location
        $env:LOCAL_CI_OFFLOAD = $savedAdapter
        $env:GITHUB_ACTIONS = $savedActions
    }

    It 'combines remote, long-filter local and full local results exactly once' {
        & $runTests
        $suite = Get-LocalCiTrxCounters -ResultsDirectory $localCiTrxRoot -SuiteName probe
        $suite.trx_files | Should -Be 4
        $suite.executed | Should -Be 6
        (Get-ChildItem $localCiTrxRoot -Filter '*.trx').Name | Sort-Object |
            Should -Be @('Full.trx', 'Remote.remote.trx', 'Split.local.trx', 'Split.remote.trx')
    }

    It 'runs all projects locally for <_>' -ForEach @('unset', 'empty', 'actions', '3') {
        $mode = $_
        Set-Content mode $mode -Encoding ascii
        if ($mode -eq 'unset') { $env:LOCAL_CI_OFFLOAD = $null }
        if ($mode -eq 'empty') { $env:LOCAL_CI_OFFLOAD = '' }
        if ($mode -eq 'actions') { $env:GITHUB_ACTIONS = 'true' }
        & $runTests
        (Test-Path (Join-Path $localCiTrxRoot 'called')) | Should -Be ($mode -eq '3')
        (Get-ChildItem $localCiTrxRoot -Filter '*.trx').Name | Sort-Object |
            Should -Be @('Full.trx', 'Remote.trx', 'Split.trx')
    }

    It 'fails before local execution for <_>' -ForEach @('1', '4', 'broken', 'missing', 'unknown', 'null', 'no-remote') {
        Set-Content mode $_ -Encoding ascii
        { & $runTests } | Should -Throw
        Test-Path (Join-Path $localCiTrxRoot 'Full.trx') | Should -BeFalse
    }

    It 'rejects a missing local result even with enough files' {
        Set-Content mode no-local -Encoding ascii
        { & $runTests } | Should -Throw '*Missing local result*'
    }

    It 'rejects a zero-execution remote file even when other files have tests' {
        Set-Content mode zero -Encoding ascii
        { & $runTests } | Should -Throw '*zero-execution gate failed*'
    }
}
