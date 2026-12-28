param(
    [string]$AppPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'Freak Tools Rendezvous.exe')
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
$originalApp = (Resolve-Path -LiteralPath $AppPath).Path
$work = Join-Path ([IO.Path]::GetTempPath()) ('freak-tools-qc-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$app = Join-Path $work 'Freak Tools Rendezvous.exe'
Copy-Item -LiteralPath $originalApp -Destination $app
$decompiler = Join-Path $repository 'tools\CrowbarCommandLineDecomp.exe'
if (Test-Path -LiteralPath $decompiler -PathType Leaf) {
    $tools = Join-Path $work 'tools'
    New-Item -ItemType Directory -Path $tools | Out-Null
    Copy-Item -LiteralPath $decompiler -Destination $tools
}

function Assert-Output([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw "$Message Test files: $work" }
}

function Material-Folders([string]$QcText) {
    [regex]::Matches($QcText, '(?im)^\s*\$cdmaterials[^\S\r\n]+"([^"\r\n]*)"') |
        ForEach-Object { $_.Groups[1].Value }
}

# The Scout cosmetics in this fixture cover shared, class-specific and Workshop material folders.
$cosmetics = @(116, 722, 451)
$modelPath = 'freak_fortress_2/qc-regression/scout_regression.mdl'
$arguments = '--build scout ' + $modelPath + ' ' + ($cosmetics -join ' ')
$process = Start-Process -FilePath $app -ArgumentList $arguments -WindowStyle Hidden -Wait -PassThru
$progress = Join-Path $work 'progress'
if ($process.ExitCode -ne 0) {
    Get-Content -LiteralPath (Join-Path $progress 'command.log') -Tail 24
    throw "The model build failed. Test files: $work"
}
$run = Get-ChildItem -LiteralPath $progress -Directory | Select-Object -First 1
$sourceQc = [IO.File]::ReadAllText((Join-Path $run.FullName 'player\scout.qc'))
$qc = [IO.File]::ReadAllText((Join-Path $run.FullName 'player\scout_regression.qc'))
$sourceHeader = [regex]::Match($sourceQc, '(?ms)\A.*?(?=^\$modelname\b)').Value
Assert-Output ($qc.StartsWith($sourceHeader, [StringComparison]::Ordinal)) 'The original QC header was moved.'
Assert-Output ($qc -match ('(?m)^\$modelname[ \t]+"' + [regex]::Escape($modelPath) + '"')) 'The generated model name is incorrect.'
$layoutPattern = '(?im)^\$(modelname|upaxis|model|surfaceprop|contents|texturegroup|attachment)\b'
$sourceLayout = ([regex]::Matches($sourceQc, $layoutPattern) | ForEach-Object Value) -join ','
$actualLayout = ([regex]::Matches($qc, $layoutPattern) | ForEach-Object Value) -join ','
Assert-Output ($actualLayout -ceq $sourceLayout) 'Existing QC directives were reordered.'
Assert-Output ($qc -notmatch '(?im)^\s*\$(?:lod|shadowlod)\b') 'The generated QC contains LOD blocks.'
Assert-Output ($qc -notmatch '(?im)^\s*\$body\s+"item_') 'Cosmetic geometry uses $body instead of $bodygroup.'

$cosmeticFolders = foreach ($id in $cosmetics) {
    $importFolder = Join-Path $run.FullName "item_$id"
    $import = Get-ChildItem -LiteralPath $importFolder -Filter '*.qc' -File | Select-Object -First 1
    foreach ($folder in (Material-Folders ([IO.File]::ReadAllText($import.FullName)))) {
        $normalized = ($folder -replace '[\\/]+', '/').Trim('/')
        if ($normalized.Length -gt 0) { $normalized + '/' }
    }

    $group = 'item_{0}_1' -f $id
    $bodyGroup = '(?im)^\s*\$bodygroup\s+"{0}"\s*\{{[^}}]*\bstudio\s+"{0}\.smd"' -f $group
    Assert-Output ($qc -match $bodyGroup) "Missing cosmetic bodygroup for item $id."
}

$expected = @(Material-Folders $sourceQc)
Assert-Output ($expected.Count -gt 0 -and @($cosmeticFolders | Select-Object -Unique).Count -ge 2) 'The fixture needs source and cosmetic folders.'
$known = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($folder in $expected) {
    [void]$known.Add(($folder -replace '[\\/]+', '/').Trim('/'))
}
foreach ($folder in (@('freak_fortress_2/qc-regression/', 'models/effects/') + $cosmeticFolders)) {
    if ($known.Add($folder.Trim('/'))) { $expected += $folder }
}
$actual = @(Material-Folders $qc)
Assert-Output ($actual.Count -eq $expected.Count) 'The material folder list has missing or duplicate entries.'
for ($index = 0; $index -lt $expected.Count; $index++) {
    Assert-Output ($actual[$index] -ceq $expected[$index]) "Unexpected material folder at position $index."
}
$firstMaterial = [regex]::Match($qc, '(?im)^\$cdmaterials\b').Index
$surface = [regex]::Match($qc, '(?im)^\$surfaceprop\b').Index
$skinStart = [regex]::Match($qc, '(?im)^\$texturegroup\b').Index
Assert-Output ($surface -lt $firstMaterial -and $firstMaterial -lt $skinStart) 'The material block was moved.'

$skinBlock = [regex]::Match($qc, '(?ms)^\s*\$texturegroup\s+"skinfamilies"\s*\{(?<rows>.*?)^\}')
$rows = [regex]::Matches($skinBlock.Groups['rows'].Value, '(?m)^[ \t]*\{([^{}\r\n]*)\}')
Assert-Output ($rows.Count -eq 4) 'The QC must have exactly four skin rows.'
$width = [regex]::Matches($rows[0].Groups[1].Value, '"[^"]+"').Count
Assert-Output ($width -gt 0) 'The first skin row is empty.'
Assert-Output ($skinBlock.Value -notmatch '(?i)zombie') 'The QC contains a zombie skin.'
for ($index = 0; $index -lt 4; $index++) {
    $row = $rows[$index].Groups[1].Value.Trim()
    Assert-Output ([regex]::Matches($row, '"[^"]+"').Count -eq $width) "Skin row $index has the wrong width."
}
$redUber = '"scout_red_invun" "scout_head_red_invun" "eyeball_invun" "eyeball_invun" "invulnfx_red" "invulnfx_red" "invulnfx_red"'
$blueUber = '"scout_blue_invun" "scout_head_blue_invun" "eyeball_invun" "eyeball_invun" "invulnfx_blue" "invulnfx_blue" "invulnfx_blue"'
Assert-Output ($rows[2].Groups[1].Value.Trim() -eq $redUber) 'RED Uber must preserve Scout materials and supply cosmetic fallbacks.'
Assert-Output ($rows[3].Groups[1].Value.Trim() -eq $blueUber) 'BLU Uber must preserve Scout materials and supply cosmetic fallbacks.'

$package = Join-Path $work 'output\qc-regression'
$model = Join-Path (Join-Path $package 'models') $modelPath
Assert-Output (!(Test-Path -LiteralPath (Join-Path $work 'output\models'))) 'The build exported files outside the named package.'
$targetMaterials = Join-Path $package 'materials\freak_fortress_2\qc-regression'
Assert-Output (Test-Path -LiteralPath (Join-Path $targetMaterials 'scout_red.vmt') -PathType Leaf) 'Missing the packaged material alias.'
Assert-Output (Test-Path -LiteralPath (Join-Path $package 'materials\models\player\scout\scout_red.vmt') -PathType Leaf) 'Missing the VMT referenced by the material alias.'
Assert-Output (Test-Path -LiteralPath (Join-Path $targetMaterials 'scout_red_invun.vmt') -PathType Leaf) 'Missing the original Scout Uber material in the package.'
Assert-Output (Test-Path -LiteralPath (Join-Path $package 'materials\models\player\scout\scout_head_red_invun.vmt') -PathType Leaf) 'Missing the source VMT for the Uber head.'
foreach ($texture in @(
    'models\player\scout\scout_red.vtf',
    'models\player\scout\scout_normal.vtf',
    'models\player\items\all_class\all_domination_hat_2009_phongmask.vtf',
    'models\workshop\player\items\scout\bonk_mask\bonk_mask_color.vtf',
    'effects\tiledfire\firelayeredslowtiled512.vtf',
    'effects\red.vtf',
    'water\tfwater001_normal.vtf'
)) {
    $asset = Join-Path (Join-Path $package 'materials') $texture
    Assert-Output (Test-Path -LiteralPath $asset -PathType Leaf) "Missing referenced texture '$texture'."
    $bytes = [IO.File]::ReadAllBytes($asset)
    Assert-Output ([Text.Encoding]::ASCII.GetString($bytes, 0, 4) -eq ('VTF' + [char]0)) "Invalid VTF header for '$texture'."
}
$vvd = [IO.Path]::ChangeExtension($model, '.vvd')
Assert-Output (Test-Path -LiteralPath ([IO.Path]::ChangeExtension($model, '.dx90.vtx')) -PathType Leaf) 'Missing compiled VTX.'
$modelBytes = [IO.File]::ReadAllBytes($model)
$vertexBytes = [IO.File]::ReadAllBytes($vvd)
Assert-Output ([BitConverter]::ToInt32($modelBytes, 224) -eq 4) 'The compiled MDL must have exactly four skin families.'
Assert-Output ([BitConverter]::ToInt32($vertexBytes, 12) -eq 1) 'The compiled VVD must have a single LOD.'

Write-Output "QC and compiled model passed. Test files: $work"