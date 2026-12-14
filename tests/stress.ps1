# Pruebas de casos difíciles: nombres con caracteres especiales, árboles de carpetas, sobrescrituras, robocopy.
# Uso: powershell -File tests\stress.ps1 -Rclone <ruta a rclone.exe> -Work <carpeta de trabajo vacía>
param([Parameter(Mandatory)] [string]$Rclone, [Parameter(Mandatory)] [string]$Work, [string]$Drive = "Y:")
$ErrorActionPreference = 'Continue'
$srv = Join-Path $Work "srv"; $src = Join-Path $Work "src"; $back = Join-Path $Work "back"
foreach ($d in $srv, $src, $back) { if (Test-Path $d) { Remove-Item $d -Recurse -Force }; New-Item -ItemType Directory -Force $d | Out-Null }
Remove-Item (Join-Path $Work 'fs.log') -ErrorAction SilentlyContinue
$results = @()
function Check($name, $ok, $detail) { $script:results += [pscustomobject]@{ Prueba = $name; OK = [bool]$ok; Detalle = "$detail" } }
function Hash-Tree($root) { Get-ChildItem $root -Recurse -File | Sort-Object FullName | ForEach-Object { $_.FullName.Substring($root.Length) + "=" + (Get-FileHash $_.FullName -Algorithm MD5).Hash } }

# Árbol de origen: carpetas anidadas, tamaños variados (incluido 0 bytes y > 2 MB), nombres con acentos
$rnd = New-Object Random 11
1..6 | ForEach-Object { $d = "$src\carpeta $_\sub ñ $_"; New-Item -ItemType Directory -Force $d | Out-Null
    1..20 | ForEach-Object { $size = @(0, 17, 4096, 70000, 300000, 1100000)[$rnd.Next(0, 6)]; $b = New-Object byte[] $size; $rnd.NextBytes($b); [IO.File]::WriteAllBytes("$d\archivo $_ áé.dat", $b) } }
$b = New-Object byte[] (5MB); $rnd.NextBytes($b); [IO.File]::WriteAllBytes("$src\grande 5MB.bin", $b)

$server = Start-Process $Rclone -ArgumentList "serve webdav `"$srv`" --addr 127.0.0.1:8094 --user t --pass p" -WindowStyle Hidden -PassThru
Start-Sleep 2
$psi = New-Object Diagnostics.ProcessStartInfo (Join-Path $PSScriptRoot "MountTest.exe"), "http://127.0.0.1:8094 $Drive t p `"$(Join-Path $Work 'fs.log')`""
$psi.UseShellExecute = $false; $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.CreateNoWindow = $true
$mount = [Diagnostics.Process]::Start($psi)
$line = $mount.StandardOutput.ReadLine()
try {
    Check "Montar" ($line -eq "MOUNTED") $line

    # 1) Nombres con caracteres que hay que escapar en una URL
    $names = 'con espacios.txt', 'almohadilla#1.txt', 'porcentaje 100%.txt', '%41 literal.txt', 'ampersand&mas+suma.txt', 'corchetes [1] (2) {3}.txt',
             'comas, punto;coma.txt', "apostrofo's.txt", 'igual=arroba@.txt', 'acentos áéíóú ñ Ç ü.txt', 'emoji 😀 日本語.txt', 'tilde~virgulilla^.txt', 'MAYUS minus.TXT'
    $bad = @()
    foreach ($nm in $names) {
        try {
            [IO.File]::WriteAllText("$Drive\$nm", "contenido de $nm")
            if (-not (Test-Path -LiteralPath "$srv\$nm")) { $bad += "no llegó al NAS: $nm"; continue }
            if ([IO.File]::ReadAllText("$srv\$nm") -ne "contenido de $nm") { $bad += "contenido distinto en NAS: $nm" }
            if ([IO.File]::ReadAllText("$Drive\$nm") -ne "contenido de $nm") { $bad += "lectura distinta: $nm" }
        } catch { $bad += "error con ${nm}: $($_.Exception.InnerException.Message)" }
    }
    Check "Nombres con caracteres especiales (escritura y lectura)" ($bad.Count -eq 0) ($bad -join ' | ')
    $listed = (Get-ChildItem -LiteralPath "$Drive\" -File).Name | Sort-Object
    Check "Se listan con su nombre exacto" (-not (Compare-Object $listed ($names | Sort-Object))) ""
    $bad = @(); foreach ($nm in $names) { try { Rename-Item -LiteralPath "$Drive\$nm" -NewName "r $nm"; if (-not (Test-Path -LiteralPath "$srv\r $nm")) { $bad += $nm } } catch { $bad += "$nm ($($_.Exception.Message))" } }
    Check "Renombrar con caracteres especiales" ($bad.Count -eq 0) ($bad -join ' | ')
    $bad = @(); foreach ($nm in $names) { try { Remove-Item -LiteralPath "$Drive\r $nm"; if (Test-Path -LiteralPath "$srv\r $nm") { $bad += $nm } } catch { $bad += "$nm ($($_.Exception.Message))" } }
    Check "Borrar con caracteres especiales" ($bad.Count -eq 0) ($bad -join ' | ')

    # 2) Árbol completo con robocopy, ida y vuelta
    robocopy $src "$Drive\arbol" /E /R:0 /W:0 /NFL /NDL /NJH /NJS /NP | Out-Null
    $rc1 = $LASTEXITCODE
    $h0 = Hash-Tree $src; $h1 = Hash-Tree "$srv\arbol"
    Check "robocopy al NAS: árbol idéntico" ($rc1 -lt 8 -and -not (Compare-Object $h0 $h1)) "código $rc1, $($h0.Count) archivos"
    robocopy "$Drive\arbol" $back /E /R:0 /W:0 /NFL /NDL /NJH /NJS /NP | Out-Null
    $rc2 = $LASTEXITCODE
    $h2 = Hash-Tree $back
    Check "robocopy desde el NAS: árbol idéntico" ($rc2 -lt 8 -and -not (Compare-Object $h0 $h2)) "código $rc2, $($h2.Count) archivos"

    # 3) Sobrescribir, truncar, mover encima, renombrar carpetas con contenido
    Copy-Item "$src\grande 5MB.bin" "$Drive\arbol\carpeta 1\sub ñ 1\archivo 1 áé.dat" -Force
    Check "Sobrescribir un archivo existente" ((Get-FileHash "$srv\arbol\carpeta 1\sub ñ 1\archivo 1 áé.dat").Hash -eq (Get-FileHash "$src\grande 5MB.bin").Hash) ""
    [IO.File]::WriteAllText("$Drive\arbol\grande 5MB.bin", "corto")
    Check "Truncar al reescribir (5 MB -> 5 bytes)" ((Get-Item "$srv\arbol\grande 5MB.bin").Length -eq 5) "$((Get-Item "$srv\arbol\grande 5MB.bin").Length) bytes"
    [IO.File]::WriteAllText("$Drive\a.txt", "soy A"); [IO.File]::WriteAllText("$Drive\b.txt", "soy B")
    Move-Item "$Drive\a.txt" "$Drive\b.txt" -Force
    Check "Mover encima de otro archivo" ((-not (Test-Path "$srv\a.txt")) -and ([IO.File]::ReadAllText("$srv\b.txt") -eq "soy A")) ""
    Rename-Item "$Drive\arbol\carpeta 2" "Carpeta Renombrada"
    Check "Renombrar carpeta con contenido" ((Test-Path "$srv\arbol\Carpeta Renombrada\sub ñ 2\archivo 1 áé.dat") -and -not (Test-Path "$srv\arbol\carpeta 2")) ""
    Check "La carpeta renombrada se lee bien" ((Get-ChildItem "$Drive\arbol\Carpeta Renombrada" -Recurse -File).Count -eq 20) ""
    Rename-Item "$Drive\b.txt" "B.TXT"
    Check "Cambiar solo mayúsculas del nombre" (((Get-ChildItem "$srv" -File).Name -ccontains "B.TXT")) "$((Get-ChildItem "$srv" -File).Name -join ',')"

    # 4) Añadir al final muchas veces (abrir-escribir-cerrar repetido, como un registro)
    1..30 | ForEach-Object { Add-Content -LiteralPath "$Drive\registro.log" -Value "linea $_" }
    Check "Añadir al final 30 veces" ((Get-Content "$srv\registro.log").Count -eq 30) "$((Get-Content "$srv\registro.log").Count) líneas"

    # 5) Escrituras simultáneas en archivos distintos
    $jobs = 1..6 | ForEach-Object { Start-Job { param($p, $i) $b = New-Object byte[] 800000; (New-Object Random $i).NextBytes($b); [IO.File]::WriteAllBytes($p, $b); (Get-FileHash $p -Algorithm MD5).Hash } -ArgumentList "$Drive\par$_.bin", $_ }
    $hs = $jobs | Receive-Job -Wait; $jobs | Remove-Job
    $ok = $true; 1..6 | ForEach-Object { if ((Get-FileHash "$srv\par$_.bin" -Algorithm MD5).Hash -ne $hs[$_ - 1]) { $ok = $false } }
    Check "6 escrituras simultáneas" $ok ""

    # 6) Lo que no existe debe dar "no existe", no otro error
    $e1 = try { [IO.File]::ReadAllText("$Drive\no-existe.txt"); "sin error" } catch { $_.Exception.InnerException.GetType().Name }
    $e2 = try { [IO.File]::ReadAllText("$Drive\no\existe\ruta.txt"); "sin error" } catch { $_.Exception.InnerException.GetType().Name }
    Check "Errores correctos para rutas inexistentes" ($e1 -eq 'FileNotFoundException' -and $e2 -eq 'DirectoryNotFoundException') "$e1 / $e2"
    Remove-Item "$Drive\arbol" -Recurse -Force
    Check "Borrar árbol completo" (-not (Test-Path "$srv\arbol")) ""
}
finally {
    $mount.StandardInput.Close(); $mount.WaitForExit(15000) | Out-Null
    if (-not $mount.HasExited) { $mount.Kill() }
    Stop-Process -Id $server.Id -Force -ErrorAction SilentlyContinue
}
$results | Format-Table -AutoSize -Wrap | Out-String -Width 220
"Errores en el registro: " + @(Select-String -Path (Join-Path $Work 'fs.log') -Pattern 'ERROR|EXCEPCI' -Encoding UTF8).Count
if ($results | Where-Object { -not $_.OK }) { exit 1 }
