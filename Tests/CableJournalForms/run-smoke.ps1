# Проверка экспорта Excel вне Revit. Visual Studio / MSBuild и собранный Release R2022 обязательны.
param([string] $ReleaseBin)
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$msbuild = & $vswhere -latest -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
$csc = Join-Path (Split-Path $msbuild) 'Roslyn\csc.exe'
$testOutput = Join-Path $env:TEMP ('AerBIM-JournalForms-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $testOutput | Out-Null
if (-not $ReleaseBin) { $ReleaseBin = Join-Path $root 'bin\Release R2022' }
Copy-Item -Path (Join-Path $ReleaseBin '*.dll') -Destination $testOutput
& $csc /nologo /target:exe "/out:$testOutput\smoke.exe" "/r:$testOutput\EPPlus.dll" "/r:$testOutput\PluginForRevit2022.dll" /r:System.Drawing.dll /r:System.ComponentModel.DataAnnotations.dll "$PSScriptRoot\FormSmoke.cs"
if ($LASTEXITCODE -ne 0) { throw 'Smoke test compilation failed' }
& "$testOutput\smoke.exe" test "$testOutput\output" $root
if ($LASTEXITCODE -ne 0) { throw 'Smoke tests failed' }
# Изолируем производственный Graph от зависимостей Revit для проверки Дейкстры.
$source = Get-Content (Join-Path $root 'Core\CableJournal\Services\RouteLengthCalculator.cs') -Raw -Encoding UTF8
$graph = [regex]::Match($source, '(?s)        public class Graph\s*\{.*?\r?\n        \}')
if (-not $graph.Success) { throw 'Production Graph class not found' }
$unit = "using System;`nusing System.Collections.Generic;`nusing ARBM.CableJournalExporter.Models;`nnamespace ARBM.CableJournalExporter.Services { public class RouteLengthCalculator {`n" + $graph.Value + "`n} }"
$commonTypes = [regex]::Match($source, '(?ms)^        internal sealed class ShaftFloor.*?(?=^        private void AddTunnels)').Value
$commonRoutes = [regex]::Match($source, '(?ms)^        internal static HashSet<Graph\.Node> Reachable.*?(?=^        internal Dictionary<string, object> DiagnoseRouteJoint)').Value
if (!$commonTypes -or !$commonRoutes) { throw 'Production common-shaft calculation not found' }
$openJoint = [regex]::Match($source, '(?ms)^        internal static IReadOnlyList<\(long First, long Second, double DistanceMm\)> FindNearestOpenJoint.*?^        internal static IReadOnlyList<\(long First, long Second, double DistanceMm\)> RankOpenJointPairs.*?^        \}').Value
if (!$openJoint) { throw 'Production nearest open joint diagnosis not found' }
$unit = 'using System.Linq; using PluginForRevit2022.Core;' + [char]10 + $unit.Substring(0, $unit.LastIndexOf('} }')) + $commonTypes + $commonRoutes + $openJoint + '} }'
$graphSource = Join-Path $testOutput 'ProductionGraph.cs'
Set-Content -LiteralPath $graphSource -Value $unit -Encoding UTF8
$cableWalk = Get-Content (Join-Path $root 'Core\CableWalk.cs') -Raw -Encoding UTF8
$tunnelConstants = [regex]::Matches($cableWalk, '(?m)^        private const double (?:FeetPerMillimeter|PortAmbiguity|SamePort|LaneAlignment) = .*?;').Value
$tunnelHints = [regex]::Match($cableWalk, '(?ms)^    internal enum TunnelHintKind.*?(?=^    internal sealed class TunnelFailure)').Value
$tunnelTypes = [regex]::Match($cableWalk, '(?ms)^        internal sealed class RouteSpan.*?(?=^        internal static bool IsTransition)').Value
$tunnelPlan = [regex]::Match($cableWalk, '(?ms)^        internal static void ConnectShaftLanes.*?(?=^        private static int\? FloorNumber)').Value
$planDistance = [regex]::Match($cableWalk, '(?m)^        private static double Plan\(XYZ a, XYZ b\).*?;').Value
if (!$tunnelPlan -or !$planDistance -or !$tunnelHints -or !$tunnelTypes -or $tunnelConstants.Count -ne 4) { throw 'Production tunnel planner not found' }
$tunnelSource = Join-Path $testOutput 'ProductionTunnelPlanner.cs'
$tunnelUnit = "using System; using System.Linq; using System.Collections.Generic;\nnamespace PluginForRevit2022.Core {\n"
$tunnelUnit = $tunnelUnit.Replace('\n', [string][char]10) + $tunnelHints + "internal static class CableWalk {" + [char]10 + ($tunnelConstants -join [char]10) + [char]10 + $tunnelTypes + $tunnelPlan + $planDistance + ' } }'
Set-Content -LiteralPath $tunnelSource -Value $tunnelUnit -Encoding UTF8
& $csc /nologo /target:exe "/out:$testOutput\graph-smoke.exe" $graphSource $tunnelSource "$PSScriptRoot\GraphSmoke.cs" "$root\Core\ApsAddressBlock.cs" "$root\Core\Rounding.cs" "$root\Core\NaturalOrder.cs" "$root\Core\CableJournal\Models\CableInstallation.cs" "$root\Core\CableJournal\Models\RouteTraceSegment.cs" "$root\Core\CableJournal\Services\ShaftRouteFinder.cs"
if ($LASTEXITCODE -ne 0) { throw 'Graph test compilation failed' }
& "$testOutput\graph-smoke.exe"
if ($LASTEXITCODE -ne 0) { throw 'Graph tests failed' }
Write-Host "Test output: $testOutput\output"
