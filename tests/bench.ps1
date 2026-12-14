# Mide la velocidad de lectura y de listados contra un servidor WebDAV local (rclone serve webdav).
# Uso: powershell -File tests\bench.ps1 -Rclone <ruta a rclone.exe> -Work <carpeta de trabajo> [-LatencyMs 15] [-Harness MountTest.exe]
#   -LatencyMs N  añade N ms de retardo por sentido con tests\LagProxy.exe (15 = "ping" de 30 ms, como un NAS por Internet).
#                 Sin latencia se mide el caso de red local rápida.
#   -Harness      ejecutable de montaje a medir (para comparar versiones).
param([Parameter(Mandatory)] [string]$Rclone, [Parameter(Mandatory)] [string]$Work, [string]$Drive = "Y:",
      [int]$BigMB = 320, [int]$Files = 3000, [int]$LatencyMs = 0, [string]$Harness = "MountTest.exe")
$ErrorActionPreference = 'Stop'
$srv = Join-Path $Work "srv"; $out = Join-Path $Work "out"
New-Item -ItemType Directory -Force $srv, $out, "$srv\muchos", "$srv\fotos" | Out-Null

$big = "$srv\grande.bin"
if (-not (Test-Path $big) -or (Get-Item $big).Length -ne $BigMB * 1MB) {
    $fs = [IO.File]::Create($big); $b = New-Object byte[] (8MB); $r = New-Object Random 7
    for ($i = 0; $i -lt $BigMB / 8; $i++) { $r.NextBytes($b); $fs.Write($b, 0, $b.Length) }; $fs.Close()
}
if ((Get-ChildItem "$srv\muchos").Count -ne $Files) { 1..$Files | ForEach-Object { [IO.File]::WriteAllText("$srv\muchos\archivo$_.txt", "contenido $_") } }
if ((Get-ChildItem "$srv\fotos").Count -ne 200) { $b = New-Object byte[] (300KB); 1..200 | ForEach-Object { (New-Object Random $_).NextBytes($b); [IO.File]::WriteAllBytes("$srv\fotos\foto$_.jpg", $b) } }
$hash = (Get-FileHash $big).Hash

$procs = @()
$procs += Start-Process $Rclone -ArgumentList "serve webdav `"$srv`" --addr 127.0.0.1:8096 --user t --pass p" -WindowStyle Hidden -PassThru
$port = 8096
if ($LatencyMs -gt 0) {
    $procs += Start-Process (Join-Path $PSScriptRoot "LagProxy.exe") -ArgumentList "8095 8096 $LatencyMs" -WindowStyle Hidden -PassThru
    $port = 8095
}
Start-Sleep 2
$psi = New-Object Diagnostics.ProcessStartInfo (Join-Path $PSScriptRoot $Harness), "http://127.0.0.1:$port $Drive t p -"
$psi.UseShellExecute = $false; $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.CreateNoWindow = $true
$mount = [Diagnostics.Process]::Start($psi)
if ($mount.StandardOutput.ReadLine() -ne "MOUNTED") { throw "no se montó" }
$res = @()
function Measure-Step($name, [scriptblock]$sb) {
    $sw = [Diagnostics.Stopwatch]::StartNew(); $detail = & $sb; $sw.Stop()
    $script:res += [pscustomobject]@{ Prueba = $name; Segundos = [math]::Round($sw.Elapsed.TotalSeconds, 2); Detalle = "$detail" }
}
try {
    Measure-Step "Copiar archivo grande al PC ($BigMB MB)" { [IO.File]::Copy("$Drive\grande.bin", "$out\grande.bin", $true) }
    $last = $script:res[-1]; $last.Detalle = ("{0:N0} MB/s, integro={1}" -f ($BigMB / $last.Segundos), ((Get-FileHash "$out\grande.bin").Hash -eq $hash))
    Measure-Step "Reproducir (leer 64 MB en bloques de 64 KB)" {
        $fs = [IO.File]::OpenRead("$Drive\grande.bin"); $b = New-Object byte[] 65536; $t = 0
        while ($t -lt 64MB) { $k = $fs.Read($b, 0, $b.Length); if ($k -le 0) { break }; $t += $k }; $fs.Close(); "{0:N0} MB" -f ($t / 1MB)
    }
    Measure-Step "100 saltos dentro del archivo grande" {
        $fs = [IO.File]::OpenRead("$Drive\grande.bin"); $b = New-Object byte[] 65536; $r = New-Object Random 3; $ok = $true
        $ref = [IO.File]::OpenRead($big); $b2 = New-Object byte[] 65536
        1..100 | ForEach-Object { $p = [long]$r.Next(0, $BigMB - 1) * 1MB + $r.Next(0, 900000); $fs.Position = $p; $ref.Position = $p; [void]$fs.Read($b, 0, $b.Length); [void]$ref.Read($b2, 0, $b2.Length)
            if ([Convert]::ToBase64String($b) -ne [Convert]::ToBase64String($b2)) { $ok = $false } }
        $fs.Close(); $ref.Close(); "datos correctos=$ok"
    }
    Measure-Step "Listar carpeta de $Files archivos" { "" + [IO.Directory]::GetFiles("$Drive\muchos").Count + " entradas" }
    Measure-Step "Listarla otra vez" { "" + [IO.Directory]::GetFiles("$Drive\muchos").Count + " entradas" }
    Measure-Step "Abrir 300 archivos pequeños" { $n = 0; 1..300 | ForEach-Object { $n += [IO.File]::ReadAllBytes("$Drive\muchos\archivo$_.txt").Length }; "$n bytes" }
    Measure-Step "Leer 200 fotos de 300 KB" { $n = 0; 1..200 | ForEach-Object { $n += [IO.File]::ReadAllBytes("$Drive\fotos\foto$_.jpg").Length }; "{0:N0} MB" -f ($n / 1MB) }
}
finally {
    $mount.StandardInput.Close(); $mount.WaitForExit(15000) | Out-Null
    if (-not $mount.HasExited) { $mount.Kill() }
    $procs | ForEach-Object { Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue }
}
"$Harness, latencia $LatencyMs ms por sentido"
$res | Format-Table -AutoSize | Out-String -Width 200
