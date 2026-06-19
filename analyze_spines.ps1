param([string]$ClassName = "Deck__x005C__Deck")

Push-Location "d:\iLNMDataImportExportRepo\iModel-Import-Console"
$out = dotnet run --no-build -- trial-validate-imodel --dry-run --class $ClassName 2>&1
Pop-Location

# Pair each "Spine WKT" with the element id that follows it on the next [LINE ] line.
$ids = New-Object System.Collections.ArrayList
$wkts = New-Object System.Collections.ArrayList
for ($k = 0; $k -lt $out.Count; $k++) {
    $line = [string]$out[$k]
    if ($line -match 'Spine WKT\s+:\s+(LINESTRING.*)') {
        $w = $Matches[1]
        for ($j = $k + 1; $j -lt [Math]::Min($k + 8, $out.Count); $j++) {
            if (([string]$out[$j]) -match '\[LINE \]\s+(0x[0-9a-fA-F]+)') {
                [void]$ids.Add($Matches[1]); [void]$wkts.Add($w); break
            }
        }
    }
}

Write-Host ("Parsed {0} deck spine(s)" -f $ids.Count)
Write-Host ("{0,-16} {1,4} {2,8} {3,9} {4,9} {5,9}" -f "elementId","n","len_m","frontTurn","backTurn","maxTurn")
Write-Host ("-" * 64)

for ($e = 0; $e -lt $ids.Count; $e++) {
    $m = [regex]::Matches([string]$wkts[$e], '(-?\d+\.\d+)\s+(-?\d+\.\d+)')
    $n = $m.Count
    if ($n -lt 3) { continue }

    $lat0 = [double]($m[0].Groups[2].Value)
    $cosL = [Math]::Cos($lat0 * [Math]::PI / 180.0)
    $xs = New-Object 'double[]' $n
    $ys = New-Object 'double[]' $n
    for ($i = 0; $i -lt $n; $i++) {
        $lon = [double]($m[$i].Groups[1].Value)
        $lat = [double]($m[$i].Groups[2].Value)
        $xs[$i] = $lon * $cosL * 111320.0
        $ys[$i] = $lat * 111320.0
    }

    function TurnAt([int]$i) {
        $ax = $xs[$i] - $xs[$i-1]; $ay = $ys[$i] - $ys[$i-1]
        $bx = $xs[$i+1] - $xs[$i]; $by = $ys[$i+1] - $ys[$i]
        $la = [Math]::Sqrt($ax*$ax + $ay*$ay); $lb = [Math]::Sqrt($bx*$bx + $by*$by)
        if ($la -lt 1e-6 -or $lb -lt 1e-6) { return 0.0 }
        $dot = ($ax*$bx + $ay*$by) / ($la*$lb)
        $dot = [Math]::Max(-1.0, [Math]::Min(1.0, $dot))
        return [Math]::Acos($dot) * 180.0 / [Math]::PI
    }

    $maxTurn = 0.0
    for ($i = 1; $i -lt $n-1; $i++) { $t = TurnAt $i; if ($t -gt $maxTurn) { $maxTurn = $t } }
    $frontTurn = TurnAt 1
    $backTurn  = TurnAt ($n-2)

    $len = 0.0
    for ($i = 1; $i -lt $n; $i++) {
        $dx = $xs[$i]-$xs[$i-1]; $dy = $ys[$i]-$ys[$i-1]
        $len += [Math]::Sqrt($dx*$dx + $dy*$dy)
    }

    $flag = if ($maxTurn -gt 35) { "  <-- HOOK" } else { "" }
    Write-Host ("{0,-16} {1,4} {2,8:F1} {3,9:F1} {4,9:F1} {5,9:F1}{6}" -f $ids[$e],$n,$len,$frontTurn,$backTurn,$maxTurn,$flag)

    if ($maxTurn -gt 20) {
        Write-Host ("    DUMP {0}: per-vertex (localX, localY, segLen, turnDeg)" -f $ids[$e])
        for ($i = 0; $i -lt $n; $i++) {
            $seg = if ($i -gt 0) { [Math]::Sqrt(([Math]::Pow($xs[$i]-$xs[$i-1],2))+([Math]::Pow($ys[$i]-$ys[$i-1],2))) } else { 0.0 }
            $trn = if ($i -ge 1 -and $i -lt $n-1) { TurnAt $i } else { 0.0 }
            $mk = if ($trn -gt 20) { "  <== kink" } else { "" }
            Write-Host ("      v{0,2}  ({1,8:F2},{2,8:F2})  seg={3,6:F2}  turn={4,6:F1}{5}" -f $i,($xs[$i]-$xs[0]),($ys[$i]-$ys[0]),$seg,$trn,$mk)
        }
    }
}
