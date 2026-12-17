param([string] $Root = (Join-Path $PSScriptRoot '../..'))

$ErrorActionPreference = 'Stop'
$Root = (Get-Item -LiteralPath $Root).FullName.TrimEnd('\', '/')
$violations = [Collections.Generic.List[string]]::new()
$warnings = [Collections.Generic.List[string]]::new()
$exceptions = @{}
$exceptionFile = Join-Path $PSScriptRoot 'exceptions.txt'

function Add-Issue([string] $Rule, [string] $File, [int] $Line, [string] $Message) {
    $location = '{0}:{1}' -f $File, $Line
    if ($Rule -eq 'R8') { $warnings.Add("$location — $Rule, проверь вручную: $Message"); return }
    if (!$exceptions.ContainsKey("$Rule|$File")) { $violations.Add("$location — $($Rule): $Message") }
}

if (Test-Path -LiteralPath $exceptionFile) {
    $number = 0
    foreach ($line in [IO.File]::ReadAllLines($exceptionFile)) {
        $number++
        if (!$line.Trim() -or $line.TrimStart().StartsWith('#')) { continue }
        $parts = $line -split '\|', 3
        if ($parts.Count -ne 3 -or $parts[0].Trim() -notmatch '^R[1-7]$' -or
                !$parts[1].Trim() -or !$parts[2].Trim()) {
            Add-Issue 'R0' 'Tests/RepositoryRules/exceptions.txt' $number 'Требуется правило | путь | причина.'
            continue
        }
        $exceptions["$($parts[0].Trim())|$($parts[1].Trim().Replace('\', '/'))"] = $parts[2].Trim()
    }
}

function Source-Files {
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($Root)
    while ($pending.Count -gt 0) {
        $dir = $pending.Pop()
        [IO.Directory]::EnumerateFiles($dir, '*.cs')
        foreach ($child in [IO.Directory]::EnumerateDirectories($dir)) {
            if ((Split-Path $child -Leaf) -in @('Archive', 'obj', 'bin', 'packages', 'Tests', '.git', 'node_modules')) { continue }
            if (([IO.File]::GetAttributes($child) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
            $pending.Push($child)
        }
    }
}

function Line-At([string] $Text, [int] $Offset) {
    return 1 + [regex]::Matches($Text.Substring(0, $Offset), '\n').Count
}

function Mask-Comments([string] $Text) {
    $tokens = '//[^\r\n]*|/\*[\s\S]*?\*/|@"(?:""|[^"])*"|"(?:\\.|[^"\\\r\n])*"|''(?:\\.|[^''\\\r\n])*'''
    return [regex]::Replace($Text, $tokens, [System.Text.RegularExpressions.MatchEvaluator]{
        param($m)
        if ($m.Value.StartsWith('/')) { return [regex]::Replace($m.Value, '[^\r\n]', ' ') }
        return $m.Value
    })
}

function Check-Matches([string] $Code, [string] $File, [string] $Rule, [string] $Pattern, [string] $Description) {
    foreach ($m in [regex]::Matches($Code, $Pattern)) {
        Add-Issue $Rule $File (Line-At $Code $m.Index) $Description
    }
}

function Check-Rounding([string] $Code, [string] $File) {
    foreach ($m in [regex]::Matches($Code, '\bMath\s*\.\s*Round\s*\(')) {
        $depth = 1
        $pos = $m.Index + $m.Length
        for ($i = $pos; $i -lt $Code.Length; $i++) {
            if ($Code[$i] -eq '(') { $depth++ }
            if ($Code[$i] -eq ')') { $depth-- }
            if ($depth -eq 0) { break }
        }
        if ($depth -eq 0 -and $Code.Substring($pos, $i - $pos) -notmatch '\bMidpointRounding\s*\.') {
            Add-Issue 'R6' $File (Line-At $Code $m.Index) 'Для Math.Round укажи MidpointRounding явно.'
        }
    }
}
$compile = @{}
$project = 'PluginForRevit2022.csproj'
$projectText = [IO.File]::ReadAllText((Join-Path $Root $project))
[xml] $xml = $projectText
foreach ($item in $xml.SelectNodes("//*[local-name()='Compile'][@Include]")) {
    $path = $item.Include.Replace('\', '/')
    $compile[$path] = $true
    if (!(Test-Path -LiteralPath (Join-Path $Root $path) -PathType Leaf)) {
        $offset = $projectText.IndexOf($item.Include)
        Add-Issue 'R3' $project (Line-At $projectText ([Math]::Max(0, $offset))) "Compile Include не найден: $path"
    }
}

foreach ($full in (Source-Files | Sort-Object)) {
    $file = $full.Substring($Root.Length + 1).Replace('\', '/')
    if (!$compile.ContainsKey($file)) { Add-Issue 'R3' $file 1 'Файл отсутствует в Compile Include.' }
    $code = Mask-Comments ([IO.File]::ReadAllText($full))
    $leaf = Split-Path $file -Leaf
    if ($file -notin @('Core/RevitIds.cs', 'Core/RevitCompat.cs')) {
        Check-Matches $code $file 'R1' '\.\s*IntegerValue\b|(?:\b(?:Id|ElementId)|\.\s*LevelId)\s*\.\s*Value\b|\bnew\s+ElementId\s*\(\s*(?:[+-]?\d|\(\s*(?:int|long)\s*\))' 'Преобразуй ElementId через RevitIds.'
        Check-Matches $code $file 'R2' '(?m)^\s*#(?:if|elif)\b[^\r\n]*\bREVIT\w*' 'Перенеси условие версии в RevitCompat или RevitIds.'
    }
    if ($file -ne 'Core/RevitTransactions.cs') {
        foreach ($m in [regex]::Matches($code, '(?<receiver>\b[A-Za-z_]\w*)\s*\.\s*(?:Commit|Assimilate)\s*\(\s*\)\s*;')) {
            $prefix = $code.Substring(0, $m.Index)
            $name = [regex]::Escape($m.Groups['receiver'].Value)
            $declarations = [regex]::Matches($prefix, "\b(?:var|ModelTransaction|Transaction|TransactionGroup|SubTransaction)\s+$name\s*=\s*(?<scope>ModelTransaction\.Start\b|[^;\r\n]*)")
            if ($declarations.Count -gt 0 -and $declarations[$declarations.Count - 1].Groups['scope'].Value -eq 'ModelTransaction.Start') { continue }
            if ($prefix -match '(?:\breturn\s*|=>\s*|=\s*)$') { continue }
            Add-Issue 'R5' $file (Line-At $code $m.Index) 'Результат Commit/Assimilate проигнорирован.'
        }
    }
    if ($file -ne 'Core/Rounding.cs' -and ($file.StartsWith('Core/CableJournal/') -or $leaf -match 'Journal|Cable')) {
        Check-Matches $code $file 'R6' '\bMath\s*\.\s*(?:Ceiling|Round)\s*\(' 'Округление КЖ выполняй через Rounding.'
    } else { Check-Rounding $code $file }
    Check-Matches $code $file 'R7' '\bcatch(?:\s*\([^)]*\))?(?:\s+when\s*\([^)]*\))?\s*\{\s*\}' 'Пустой catch, запиши результат обработки в лог или пробрось исключение.'
    if ($file -ne 'Core/LineGrouping.cs') {
        Check-Matches $code $file 'R8' "(?im)^[^\r\n]*\b(?:grouping|группирование)\b[^\r\n]*\.Split\s*\(\s*'\.'" 'Возможный повтор разбора группирования.'
    }
    if ($file -ne 'Core/CommentsKey.cs') {
        Check-Matches $code $file 'R8' '(?im)^[^\r\n]*(?:Комментарии|\bcomments?\b)[^\r\n]*\.(?:Trim|ToUpper|ToLower)(?:Invariant)?\s*\(' 'Возможный повтор нормализации комментариев.'
    }
    if ($file -ne 'Core/DeviceCategories.cs') {
        Check-Matches $code $file 'R8' '(?m)^[^\r\n]*OST_(?:FireAlarmDevices|DataDevices|NurseCallDevices)[^\r\n]*OST_(?:FireAlarmDevices|DataDevices|NurseCallDevices)' 'Возможный повтор списка категорий устройств.'
    }
    if ($file -notin @('Core/ElementLevels.cs', 'Core/CableJournal/Services/RouteLengthCalculator.cs')) {
        Check-Matches $code $file 'R8' '(?im)^[^\r\n]*(?:floor|graphLevel|levelOf)[^\r\n]*\.(?:ProjectElevation|Elevation)\b' 'Проверь, что этаж для графа определяется через ElementLevels.'
    }
}

$executor = 'Mcp/McpCommandExecutor.cs'
$schema = 'McpServer/tools.json'
$registered = [IO.File]::ReadAllText((Join-Path $Root $executor))
$registeredNames = @([regex]::Matches((Mask-Comments $registered), '\bRegister\s*\(\s*"(?<name>[a-zA-Z0-9_]+)"') | ForEach-Object { $_.Groups['name'].Value })
$described = [IO.File]::ReadAllText((Join-Path $Root $schema))
$describedNames = @(($described | ConvertFrom-Json).tools | ForEach-Object { $_.name })
foreach ($name in ($registeredNames | Sort-Object -Unique)) {
    if ($name -cnotin $describedNames) {
        $offset = $registered.IndexOf('"' + $name + '"')
        Add-Issue 'R4' $executor (Line-At $registered $offset) "Инструмент $name отсутствует в tools.json."
    }
}
foreach ($name in ($describedNames | Sort-Object -Unique)) {
    if ($name -cnotin $registeredNames) {
        $offset = $described.IndexOf('"' + $name + '"')
        Add-Issue 'R4' $schema (Line-At $described $offset) "Инструмент $name не зарегистрирован в C#."
    }
}
$warnings | Write-Output
$violations | Write-Output
Write-Output "Нарушений: $($violations.Count). Предупреждений: $($warnings.Count)."
if ($violations.Count -gt 0) { exit 1 }
exit 0
