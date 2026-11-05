<#
.SYNOPSIS
    Regenerates the synthetic sample drawings: sample-drawing.pdf (both sheets),
    part1.pdf and part2.pdf. Plain PDF 1.4 written by hand: no tools needed.

.EXAMPLE
    .\samples\make-sample-pdfs.ps1
#>
param([string]$OutDir = $PSScriptRoot)
$ErrorActionPreference = 'Stop'

function Sheet([string]$title, [string]$hole, [double]$r, [string]$note) {
    $k = [math]::Round(0.5523 * $r, 2)
    $cx = 220; $cy = 350
    $e = $cx + $r; $w = $cx - $r; $n = $cy + $r; $s = $cy - $r
    $inv = [Globalization.CultureInfo]::InvariantCulture
    $text = @"
1 w 20 20 752 572 re S
0.5 w 552 20 220 90 re S 552 50 m 772 50 l S
BT /F1 13 Tf 562 88 Td (SPEED MODELING CONTEST) Tj ET
BT /F1 10 Tf 562 70 Td ($title) Tj ET
BT /F1 9 Tf 562 56 Td (Units: mm    Material: 6061 Alloy) Tj ET
BT /F1 8 Tf 562 32 Td (Synthetic sample sheet) Tj ET
BT /F1 16 Tf 60 540 Td ($title) Tj ET
1.5 w 120 300 200 100 re S
$e $cy m $e $($cy + $k) $($cx + $k) $n $cx $n c $($cx - $k) $n $w $($cy + $k) $w $cy c $w $($cy - $k) $($cx - $k) $s $cx $s c $($cx + $k) $s $e $($cy - $k) $e $cy c S
0.4 w [8 3 2 3] 0 d $($cx - $r - 12) $cy m $($cx + $r + 12) $cy l S $cx $($cy - $r - 12) m $cx $($cy + $r + 12) l S [] 0 d
0.5 w 120 295 m 120 258 l S 320 295 m 320 258 l S 120 266 m 320 266 l S
120 266 m 129 269 l 129 263 l f 320 266 m 311 269 l 311 263 l f
BT /F1 11 Tf 210 270 Td (200) Tj ET
0.5 w 115 300 m 78 300 l S 115 400 m 78 400 l S 86 300 m 86 400 l S
86 300 m 83 309 l 89 309 l f 86 400 m 83 391 l 89 391 l f
BT /F1 11 Tf 58 346 Td (100) Tj ET
0.5 w $($cx + 0.7 * $r) $($cy + 0.7 * $r) m 300 450 l 360 450 l S
BT /F1 11 Tf 304 454 Td ($hole) Tj ET
1.5 w 420 300 40 100 re S
0.75 w [6 3] 0 d 420 $s m 460 $s l S 420 $n m 460 $n l S [] 0 d
0.5 w 420 295 m 420 258 l S 460 295 m 460 258 l S 420 266 m 460 266 l S
420 266 m 429 269 l 429 263 l f 460 266 m 451 269 l 451 263 l f
BT /F1 11 Tf 433 248 Td (40) Tj ET
BT /F1 10 Tf 120 220 Td (FRONT) Tj ET BT /F1 10 Tf 418 220 Td (RIGHT) Tj ET
BT /F1 11 Tf 60 150 Td ($note) Tj ET
"@
    # Decimal points, not commas, whatever the PC's locale.
    return ($text -replace "`r", '') -replace '(\d),(\d)', '$1.$2'
}

function Write-Pdf([string]$path, [string[]]$pages) {
    $objs = New-Object System.Collections.Generic.List[string]
    $objs.Add('<< /Type /Catalog /Pages 2 0 R >>')
    $kids = (0..($pages.Count - 1) | ForEach-Object { "$(3 + 2 * $_) 0 R" }) -join ' '
    $objs.Add("<< /Type /Pages /Kids [$kids] /Count $($pages.Count) >>")
    $font = 3 + 2 * $pages.Count
    foreach ($p in $pages) {
        $objs.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 792 612] /Resources << /Font << /F1 $font 0 R >> >> /Contents $($objs.Count + 2) 0 R >>")
        $objs.Add("<< /Length $($p.Length) >>`nstream`n$p`nendstream")
    }
    $objs.Add('<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>')

    $sb = New-Object System.Text.StringBuilder
    [void]$sb.Append("%PDF-1.4`n")
    $offsets = @()
    for ($i = 0; $i -lt $objs.Count; $i++) {
        $offsets += $sb.Length
        [void]$sb.Append("$($i + 1) 0 obj`n$($objs[$i])`nendobj`n")
    }
    $xref = $sb.Length
    [void]$sb.Append("xref`n0 $($objs.Count + 1)`n0000000000 65535 f `n")
    foreach ($o in $offsets) { [void]$sb.Append(('{0:D10} 00000 n ' -f $o) + "`n") }
    [void]$sb.Append("trailer`n<< /Size $($objs.Count + 1) /Root 1 0 R >>`nstartxref`n$xref`n%%EOF`n")
    [IO.File]::WriteAllText($path, $sb.ToString(), [Text.Encoding]::ASCII)
    "wrote $path"
}

$p1 = Sheet 'PART 1' 'DIA 50 THRU' 25 'Extrude the plate 40 mm, cut the hole through all.'
$p2 = Sheet 'PART 2 - CHANGE' 'DIA 30 THRU' 15 'Change: hole diameter 50 -> 30. Everything else unchanged.'
Write-Pdf (Join-Path $OutDir 'sample-drawing.pdf') @($p1, $p2)
Write-Pdf (Join-Path $OutDir 'part1.pdf') @($p1)
Write-Pdf (Join-Path $OutDir 'part2.pdf') @($p2)
