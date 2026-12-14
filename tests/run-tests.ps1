# Prueba de extremo a extremo con un servidor WebDAV local (rclone serve webdav) limitado en velocidad.
# Uso: powershell -File tests\run-tests.ps1 -Rclone <ruta a rclone.exe> -Work <carpeta de trabajo vacía>
param([Parameter(Mandatory)] [string]$Rclone, [Parameter(Mandatory)] [string]$Work, [string]$Drive = "Y:", [string]$BwLimit = "2M")
$ErrorActionPreference = 'Continue'
$here = $PSScriptRoot
$srv = Join-Path $Work "srv"; $src = Join-Path $Work "src"
New-Item -ItemType Directory -Force $srv, $src | Out-Null
$results = @()
function Check($name, $ok, $detail) { $script:results += [pscustomobject]@{ Prueba = $name; OK = [bool]$ok; Detalle = $detail } }

$big = Join-Path $src "big.bin"
if (-not (Test-Path $big)) { $b = New-Object byte[] (20MB); (New-Object Random 42).NextBytes($b); [IO.File]::WriteAllBytes($big, $b) }
$hash = (Get-FileHash $big).Hash

$server = Start-Process $Rclone -ArgumentList "serve webdav `"$srv`" --addr 127.0.0.1:8099 --user t --pass p --bwlimit $BwLimit" -WindowStyle Hidden -PassThru
Start-Sleep 2
$psi = New-Object Diagnostics.ProcessStartInfo (Join-Path $here "MountTest.exe"), "http://127.0.0.1:8099 $Drive t p `"$(Join-Path $Work 'fs.log')`""
$psi.UseShellExecute = $false; $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.CreateNoWindow = $true
$mount = [Diagnostics.Process]::Start($psi)
$line = $mount.StandardOutput.ReadLine()
try {
    Check "Montar unidad" ($line -eq "MOUNTED" -and (Test-Path "$Drive\")) $line

    # 1) Copia como el Explorador (CopyFile): debe terminar cuando el NAS ya tiene el archivo
    $job = Start-Job { param($a, $b) $sw = [Diagnostics.Stopwatch]::StartNew(); try { [IO.File]::Copy($a, $b, $true); "OK" } catch { "ERR " + $_.Exception.InnerException.Message } } -ArgumentList $big, "$Drive\copia.bin"
    $sw = [Diagnostics.Stopwatch]::StartNew(); $done = $null; $srvAt = $null
    while ($sw.Elapsed.TotalSeconds -lt 120) {
        if ($srvAt -eq $null -and (Test-Path "$srv\copia.bin") -and (Get-Item "$srv\copia.bin").Length -eq 20MB) { $srvAt = $sw.Elapsed.TotalSeconds }
        if ($job.State -ne 'Running') { $done = $sw.Elapsed.TotalSeconds; break }
        Start-Sleep -Milliseconds 100
    }
    if ($srvAt -eq $null -and (Test-Path "$srv\copia.bin") -and (Get-Item "$srv\copia.bin").Length -eq 20MB) { $srvAt = $done }
    $r = Receive-Job $job -Wait; Remove-Job $job
    Check "Copia sin errores" ($r -eq "OK") "$r"
    Check "Copia termina cuando el NAS ya lo tiene" ($srvAt -ne $null -and $srvAt -le $done + 0.2) ("copia {0:N1}s, en NAS {1}" -f $done, $(if ($srvAt) { "{0:N1}s" -f $srvAt } else { "NO" }))
    Check "Velocidad real de red (no instantánea)" ($done -gt 5) ("{0:N1}s para 20 MB a $BwLimit/s" -f $done)
    Check "Archivo íntegro en el NAS" ((Get-FileHash "$srv\copia.bin").Hash -eq $hash) ""

    # Permisos: la unidad solo debe ser accesible para quien la monta (más SYSTEM y administradores)
    $me = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $sddl = (Get-Acl "$Drive\copia.bin").Sddl
    Check "Unidad privada del usuario (sin acceso para Todos)" (($sddl -match [regex]::Escape($me)) -and ($sddl -notmatch ';(WD|AU|BU)\)')) ($sddl -replace 'S-1-5-21-[\d-]+','<yo>')

    # 2) Listado y lectura de vuelta
    Check "Aparece en el listado" ((Get-ChildItem "$Drive\" | ? Name -eq "copia.bin").Length -eq 20MB) ""
    Check "Lectura desde la unidad íntegra" ((Get-FileHash "$Drive\copia.bin").Hash -eq $hash) ""

    # 3) Carpetas, renombrar y borrar
    New-Item -ItemType Directory "$Drive\Carpeta Ñ" | Out-Null
    Check "Crear carpeta (con acentos)" (Test-Path "$srv\Carpeta Ñ") ""
    Move-Item "$Drive\copia.bin" "$Drive\Carpeta Ñ\movido.bin"
    Check "Mover/renombrar" ((Test-Path "$srv\Carpeta Ñ\movido.bin") -and -not (Test-Path "$srv\copia.bin")) ""
    Check "Rutas con mayúsculas reales (NAS Linux)" ((Get-Content (Join-Path $Work 'fs.log') -Encoding UTF8 | Select-String -SimpleMatch 'Renombrado: \copia.bin -> \Carpeta Ñ\movido.bin') -ne $null) ""
    Remove-Item "$Drive\Carpeta Ñ\movido.bin"
    Check "Borrar archivo" (-not (Test-Path "$srv\Carpeta Ñ\movido.bin")) ""
    Remove-Item "$Drive\Carpeta Ñ"
    Check "Borrar carpeta" (-not (Test-Path "$srv\Carpeta Ñ")) ""

    # 4) Escritura aleatoria (tipo Office): se sube al cerrar, y al cerrar ya está en el NAS
    $fs = [IO.File]::Open("$Drive\doc.dat", 'Create', 'ReadWrite')
    $buf = [Text.Encoding]::ASCII.GetBytes("ABCDEFGHIJ" * 1000)
    $fs.Write($buf, 0, $buf.Length); $fs.Position = 5000; $fs.Write([byte[]](1..10), 0, 10); $fs.Position = 0; $fs.Write([byte[]](65, 65), 0, 2)
    $fs.Close()
    $exp = [byte[]]$buf.Clone(); [Array]::Copy([byte[]](1..10), 0, $exp, 5000, 10); $exp[0] = 65; $exp[1] = 65
    $got = [IO.File]::ReadAllBytes("$srv\doc.dat")
    Check "Escritura aleatoria correcta en el NAS al cerrar" ([Convert]::ToBase64String($got) -eq [Convert]::ToBase64String($exp)) "$($got.Length) bytes"

    # 5) Editar un archivo existente (añadir al final)
    Add-Content "$Drive\doc.dat" "FIN" -NoNewline
    Check "Editar archivo existente" (([IO.File]::ReadAllText("$srv\doc.dat")).EndsWith("FIN")) ""
    Remove-Item "$Drive\doc.dat"

    # 7) Precarga de archivos pequeños: leer varios seguidos activa la descarga anticipada de los siguientes.
    #    Tras modificar uno ya precargado, hay que leer el contenido NUEVO, nunca el de la precarga.
    New-Item -ItemType Directory "$Drive\serie" | Out-Null
    1..12 | ForEach-Object { [IO.File]::WriteAllText("$Drive\serie\f$_.txt", "contenido original $_ ") }
    Start-Sleep -Seconds 4   # deja caducar el listado para que los siguientes accesos partan del servidor
    $leidos = 1..5 | ForEach-Object { [IO.File]::ReadAllText("$Drive\serie\f$_.txt") }
    Start-Sleep -Milliseconds 800   # tiempo para que se precarguen f6..f11
    [IO.File]::WriteAllText("$Drive\serie\f7.txt", "CONTENIDO CAMBIADO 7 ")   # mismo tamaño que el original
    $todo = 1..12 | ForEach-Object { [IO.File]::ReadAllText("$Drive\serie\f$_.txt") }
    $esperado = 1..12 | ForEach-Object { if ($_ -eq 7) { "CONTENIDO CAMBIADO 7 " } else { "contenido original $_ " } }
    Check "Lectura seguida de archivos pequeños correcta" (($leidos -join '|') -eq ((1..5 | ForEach-Object { "contenido original $_ " }) -join '|')) ""
    Check "Precarga: nunca devuelve contenido antiguo" (($todo -join '|') -eq ($esperado -join '|')) "f7 = $($todo[6])"
    Remove-Item "$Drive\serie" -Recurse

    # 8) Lecturas simultáneas y con saltos sobre un archivo grande (varios lectores a la vez)
    [IO.File]::Copy($big, "$Drive\saltos.bin", $true)
    $jobs = 1..4 | ForEach-Object { Start-Job { param($d, $ref, $seed)
        $a = [IO.File]::OpenRead($d); $b = [IO.File]::OpenRead($ref); $x = New-Object byte[] 200000; $y = New-Object byte[] 200000; $r = New-Object Random $seed; $ok = $true
        1..40 | ForEach-Object { $p = $r.Next(0, 20MB - 200000); $a.Position = $p; $b.Position = $p; $k = 0; while ($k -lt $x.Length) { $n = $a.Read($x, $k, $x.Length - $k); if ($n -le 0) { break }; $k += $n }; [void]$b.Read($y, 0, $y.Length)
            if ([Convert]::ToBase64String($x) -ne [Convert]::ToBase64String($y)) { $ok = $false } }
        $a.Close(); $b.Close(); $ok } -ArgumentList "$Drive\saltos.bin", $big, $_ }
    $oks = $jobs | Receive-Job -Wait; $jobs | Remove-Job
    Check "Lecturas simultáneas con saltos correctas" (($oks | Where-Object { $_ -ne $true }).Count -eq 0 -and $oks.Count -eq 4) "$($oks -join ',')"
    Remove-Item "$Drive\saltos.bin"

    # 6) Archivo vacío
    New-Item -ItemType File "$Drive\vacio.txt" | Out-Null
    Check "Crear archivo vacío" ((Test-Path "$srv\vacio.txt") -and (Get-Item "$srv\vacio.txt").Length -eq 0) ""
    Remove-Item "$Drive\vacio.txt"
}
finally {
    $mount.StandardInput.Close(); $mount.WaitForExit(10000) | Out-Null
    if (-not $mount.HasExited) { $mount.Kill() }
    Stop-Process -Id $server.Id -Force -ErrorAction SilentlyContinue
}
$results | Format-Table -AutoSize | Out-String -Width 200
if ($results | ? { -not $_.OK }) { exit 1 }

