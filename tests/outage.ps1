# Prueba de cortes de conexión: el NAS desaparece a mitad de una copia y de una lectura, y luego vuelve.
# Lo esperado: el programa recibe un error pronto (no se queda colgado), no quedan archivos a medias dados por buenos,
# y la unidad vuelve a funcionar sola cuando el NAS regresa.
# Uso: powershell -File tests\outage.ps1 -Rclone <ruta a rclone.exe> -Work <carpeta de trabajo vacía>
param([Parameter(Mandatory)] [string]$Rclone, [Parameter(Mandatory)] [string]$Work, [string]$Drive = "Y:")
$ErrorActionPreference = 'Continue'
$srv = Join-Path $Work "srv"; $src = Join-Path $Work "src"
foreach ($d in $srv, $src) { if (Test-Path $d) { Remove-Item $d -Recurse -Force }; New-Item -ItemType Directory -Force $d | Out-Null }
Remove-Item (Join-Path $Work 'fs.log') -ErrorAction SilentlyContinue
$results = @()
function Check($name, $ok, $detail) { $script:results += [pscustomobject]@{ Prueba = $name; OK = [bool]$ok; Detalle = "$detail" } }
function Serve { Start-Process $Rclone -ArgumentList "serve webdav `"$srv`" --addr 127.0.0.1:8092 --user t --pass p --bwlimit 2M" -WindowStyle Hidden -PassThru }

$b = New-Object byte[] (30MB); (New-Object Random 5).NextBytes($b)
[IO.File]::WriteAllBytes("$src\subir.bin", $b); [IO.File]::WriteAllBytes("$srv\bajar.bin", $b)
$hash = (Get-FileHash "$src\subir.bin").Hash

$server = Serve; Start-Sleep 2
$psi = New-Object Diagnostics.ProcessStartInfo (Join-Path $PSScriptRoot "MountTest.exe"), "http://127.0.0.1:8092 $Drive t p `"$(Join-Path $Work 'fs.log')`""
$psi.UseShellExecute = $false; $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.CreateNoWindow = $true
$mount = [Diagnostics.Process]::Start($psi)
$line = $mount.StandardOutput.ReadLine()
try {
    Check "Montar" ($line -eq "MOUNTED") $line

    # 1) Corte a mitad de una copia hacia el NAS
    $job = Start-Job { param($a, $b) $sw = [Diagnostics.Stopwatch]::StartNew(); try { [IO.File]::Copy($a, $b, $true); "OK" } catch { "ERROR: " + $_.Exception.InnerException.Message.Trim() }; $sw.Elapsed.TotalSeconds } -ArgumentList "$src\subir.bin", "$Drive\subir.bin"
    Start-Sleep 5; Stop-Process -Id $server.Id -Force
    $done = Wait-Job $job -Timeout 90
    $r = if ($done) { Receive-Job $job } else { @("COLGADO", 90) }; Remove-Job $job -Force
    Check "Corte al copiar: el programa recibe un error" ("$($r[0])" -like "ERROR*") "$($r[0])"
    Check "Corte al copiar: no se queda colgado" ($done -ne $null -and $r[1] -lt 60) ("{0:N1} s" -f $r[1])

    # 2) Con el NAS caído: los accesos fallan pronto, no cuelgan
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $e = try { [IO.File]::ReadAllBytes("$Drive\bajar.bin").Length } catch { "ERROR" }
    Check "NAS caído: leer falla pronto" ($e -eq "ERROR" -and $sw.Elapsed.TotalSeconds -lt 30) ("{0:N1} s" -f $sw.Elapsed.TotalSeconds)

    # 3) El NAS vuelve: la unidad se recupera sola, sin volver a montar
    $server = Serve; Start-Sleep 3
    $ok = $false; for ($i = 0; $i -lt 20 -and -not $ok; $i++) { try { $ok = (Get-ChildItem "$Drive\" -ErrorAction Stop | Where-Object Name -eq 'bajar.bin') -ne $null } catch { }; if (-not $ok) { Start-Sleep 1 } }
    Check "El NAS vuelve: la unidad se recupera sola" $ok ""
    $part = if (Test-Path "$srv\subir.bin") { (Get-Item "$srv\subir.bin").Length } else { -1 }
    Check "No queda un archivo a medias dado por bueno" ($part -ne 30MB) $(if ($part -lt 0) { "no existe en el NAS" } else { "$part bytes en el NAS" })
    [IO.File]::Copy("$src\subir.bin", "$Drive\subir.bin", $true)
    Check "Repetir la copia tras el corte: íntegra" ((Get-FileHash "$srv\subir.bin").Hash -eq $hash) ""

    # 4) Corte a mitad de una lectura grande
    $job = Start-Job { param($a) $sw = [Diagnostics.Stopwatch]::StartNew(); try { $fs = [IO.File]::OpenRead($a); $buf = New-Object byte[] 1048576; $t = 0; while (($k = $fs.Read($buf, 0, $buf.Length)) -gt 0) { $t += $k }; $fs.Close(); "LEIDO $t" } catch { "ERROR: " + $_.Exception.InnerException.Message.Trim() }; $sw.Elapsed.TotalSeconds } -ArgumentList "$Drive\bajar.bin"
    Start-Sleep 5; Stop-Process -Id $server.Id -Force
    $done = Wait-Job $job -Timeout 120
    $r = if ($done) { Receive-Job $job } else { @("COLGADO", 120) }; Remove-Job $job -Force
    Check "Corte al leer: error, no datos falsos ni cuelgue" ("$($r[0])" -like "ERROR*" -and $r[1] -lt 100) ("$($r[0]) en {0:N1} s" -f $r[1])

    # 5) Vuelve de nuevo: lectura completa e íntegra
    $server = Serve; Start-Sleep 3
    $h2 = $null; for ($i = 0; $i -lt 10 -and -not $h2; $i++) { try { $h2 = (Get-FileHash "$Drive\bajar.bin" -ErrorAction Stop).Hash } catch { Start-Sleep 1 } }
    Check "Tras volver: lectura completa e íntegra" ($h2 -eq $hash) ""
}
finally {
    $mount.StandardInput.Close(); $mount.WaitForExit(15000) | Out-Null
    if (-not $mount.HasExited) { $mount.Kill() }
    Get-Process rclone -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $Rclone } | Stop-Process -Force
}
$results | Format-Table -AutoSize -Wrap | Out-String -Width 200
if ($results | Where-Object { -not $_.OK }) { exit 1 }
