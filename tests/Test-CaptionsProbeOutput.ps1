#requires -Version 5.1
# Exercise the probe's formatting functions and parameter defaults using invented records. No UI Automation objects.
param([Parameter(Mandatory)][string]$ProbePath)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$tokens = $null
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($ProbePath, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw 'The captions probe did not parse.' }
$initializers = @('$KnownIdentifiers', '$IdentifierBound', '$FluentTokenPattern', '$KnownFrameworks', '$RawMarker', '$ShareWarning')
foreach ($node in $ast.EndBlock.Statements) {
    if ($node -is [Management.Automation.Language.FunctionDefinitionAst] -or
        ($node -is [Management.Automation.Language.AssignmentStatementAst] -and $node.Left.Extent.Text -in $initializers)) {
        . ([scriptblock]::Create($node.Extent.Text))
    }
}

# Bind the actual switch both ways, without evaluating the script's window-discovery body.
$bindTokens = [scriptblock]::Create($ast.ParamBlock.Extent.Text + [char]10 + '[bool]$ShowTokens')
$defaultTokens = & $bindTokens
$explicitTokens = & $bindTokens -ShowTokens
$ShowTokens = $false
$Full = $false
$expectedMarker = 'LOCAL READING ONLY. Tokens may contain names. Share only derived selectors. | '
function Write-Host([string]$Line) { $Line }

$accepted = @('ListBox', 'caption-text-123456789', 'caption-text-01234567-89ab-cdef-0123-456789abcdef',
              'fui-MenuList', 'fui-Button__iconAfter', 'ui-menu__item__icon', 'ui-boxavery')
$expected = @('ListBox', 'caption-text-#', 'caption-text-{guid}', 'fui-MenuList', 'fui-Button__iconAfter', 'ui-menu__item__icon', 'ui-boxavery')
$screening = $true
for ($i = 0; $i -lt $accepted.Count; $i++) {
    if (-not [string]::Equals((Format-ProbeToken $accepted[$i]), $expected[$i], [StringComparison]::Ordinal)) { $screening = $false }
}
$rejected = @('Avery', 'Avery Example', 'avery@example.invalid', ('x' * 65), 'ui-boxAvery', 'Averyfui-Text',
              'caption-text-123456Avery', 'fui-button', 'fui-Text__Icon', 'UI-BOX', ('ui-' + [char]0xad + 'box'),
              ('ui-box' + [char]10), 'fui-Text1')
foreach ($value in $rejected) {
    if ((Format-ProbeToken $value) -cne '<withheld>') { $screening = $false }
}
$classes = (Format-ProbeToken (' fui-Button  Avery' + [char]9 + 'ui-box ') -Class) -ceq 'fui-Button <withheld> ui-box' -and
    (Format-ProbeToken 'Avery Blake ui-box Finley Morgan' -Class) -ceq '<withheld> ui-box <withheld>' -and
    (Format-ProbeToken 'ui-box ui-box' -Class) -ceq 'ui-box ui-box' -and
    (Format-ProbeToken '   ' -Class) -ceq ''
$framework = (Get-KnownFramework 'WPF') -ceq 'WPF' -and (Get-KnownFramework ('WP' + [char]0xad + 'F')) -ceq '<other>' -and
    (Get-KnownFramework 'wpf') -ceq '<other>' -and (Get-KnownFramework 'Invented') -ceq '<other>'

function New-ProbeRow([string]$Path, [string]$Type, [int]$Index, [string]$State) {
    return [pscustomobject]@{
        Path=$Path; Depth=@($Path -split '/').Count - 1; Type=$Type; Kids=$Index; NameLength=100 + $Index
        Id=''; Class=''; Framework=''; Live=''; Offscreen=$false
        Mentions=($State -ceq 'mention'); Changed=($State -ceq 'changed'); New=($State -ceq 'new')
    }
}
$rows = @(
    (New-ProbeRow '' 'Window' 0 'changed')
    (New-ProbeRow '/0' 'Group' 1 '')
    (New-ProbeRow '/0/0' 'Group' 2 'mention')
    (New-ProbeRow '/0/0/0' 'Text' 3 '')
    (New-ProbeRow '/0/0/1' 'Document' 4 'changed')
    (New-ProbeRow '/0/0/2' 'TitleBar' 5 'new')
    (New-ProbeRow '/0/0/3' 'Window' 6 'mention')
    (New-ProbeRow '/1' 'Text' 7 'changed')
    (New-ProbeRow '/2' 'Text' 8 'new')
    (New-ProbeRow '/3' 'Text' 9 '')
)
$lengths = $true
foreach ($Full in @($false,$true)) {
    foreach ($ShowTokens in @($false,$true)) {
        $printed = @(Format-ProbeRows $rows)
        $actual = @($printed | ForEach-Object { if ($_ -match ' name=([0-9]+)ch') { $matches[1] } })
        if (($actual -join ',') -cne '102,103,107,108' -or $printed.Count -ne (9 + [int]$Full)) { $lengths = $false }
    }
}

$Full = $true
$ShowTokens = $true
$rawRow = New-ProbeRow '' 'Group' 0 ''
$rawRow.Id = Format-ProbeToken ('InventedLocal' + [char]13 + [char]10 + [char]27 + '[2K' + [char]0x202e + [char]0x2028 + [char]0x85)
$rawRow.Class = Format-ProbeToken ('LocalClass ' + [char]0xe9 + [char]::ConvertFromUtf32(0x1f642)) -Class
$rawLine = @(Format-ProbeRows @($rawRow))
$rawSafe = $rawLine.Count -eq 1 -and $rawLine[0].Contains("id='InventedLocal\u000D\u000A\u001B[2K\u202E\u2028\u0085'") -and
    $rawLine[0].Contains("class='LocalClass " + [char]0xe9 + [char]::ConvertFromUtf32(0x1f642) + "'") -and
    $rawLine[0] -cnotmatch '[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]'
$rawMarked = $rawLine.Count -eq 1 -and $rawLine[0].StartsWith($expectedMarker, [StringComparison]::Ordinal)
$localWarning = Write-SharingNotice
$ShowTokens = $false
$screenedWarning = Write-SharingNotice
$notice = $localWarning.StartsWith($expectedMarker, [StringComparison]::Ordinal) -and
    $localWarning.Contains('A manual Start-Transcript copies this console output.') -and
    $screenedWarning.Contains('Name lengths and counts can describe meeting size and speakers') -and
    -not $screenedWarning.StartsWith($expectedMarker, [StringComparison]::Ordinal)

# Inspect executable syntax so a warning can name Start-Transcript without registering as a writer.
function Find-ProbeFileWriter([Management.Automation.Language.Ast]$Syntax) {
    $writerType = '^(?:System\.)?IO\.(?:File(?:Stream|Info)?|StreamWriter)$'
    $Syntax.FindAll({
        param($node)
        if ($node -is [Management.Automation.Language.FileRedirectionAst]) {
            $target = $node.Location
            return -not ($target -is [Management.Automation.Language.VariableExpressionAst] -and $target.VariablePath.UserPath -eq 'null')
        }
        if ($node -is [Management.Automation.Language.TypeExpressionAst] -or $node -is [Management.Automation.Language.TypeConstraintAst]) {
            return $node.TypeName.FullName -match $writerType
        }
        if ($node -is [Management.Automation.Language.CommandAst]) {
            $cmd = ($node.GetCommandName() -split '\\')[-1]
            if ($cmd -match '^(?:Out-File|Set-Content|sc|Add-Content|ac|New-Item|ni|Export-.+|epcsv|epclixml|Tee-Object|tee|Start-Transcript)$') { return $true }
            foreach ($arg in $node.CommandElements) {
                if ($arg -is [Management.Automation.Language.CommandParameterAst] -and
                    $arg.ParameterName -in @('OutFile', 'RedirectStandardOutput')) { return $true }
            }
            if ($cmd -eq 'New-Object') {
                foreach ($arg in $node.CommandElements) {
                    if ($arg -is [Management.Automation.Language.StringConstantExpressionAst] -and $arg.Value -match $writerType) { return $true }
                }
            }
        }
        return $false
    }, $true)
}
$writers = @(Find-ProbeFileWriter $ast)
# The sink and the discard differ only in whether $null is a filename or the null variable.
$discard = [scriptblock]::Create('Write-Host value 2>$null').Ast
$fileNamedNull = [scriptblock]::Create('Write-Host value 2>''$null''').Ast
$discardRecognized = @(Find-ProbeFileWriter $discard).Count -eq 0 -and @(Find-ProbeFileWriter $fileNamedNull).Count -eq 1

[pscustomobject]@{
    Screening=$screening; Classes=$classes; Framework=$framework; Lengths=$lengths
    RawOptIn=((-not $defaultTokens) -and $explicitTokens); RawSafe=$rawSafe; RawMarked=$rawMarked; Notice=$notice
    NoFileWriters=($writers.Count -eq 0 -and $discardRecognized)
}
