# Общая подготовка для install.bat и мастера Inno Setup.
param(
    [Parameter(Mandatory)][string]$Target,
    [string]$Stage,
    [switch]$StopOnly
)

$ErrorActionPreference = 'Stop'
$Target = [IO.Path]::GetFullPath($Target).TrimEnd('\')

function Find-Ffmpeg {
    $places = @()
    if (Test-Path -LiteralPath "$Target\ffmpeg\ffmpeg.exe") { $places += "$Target\ffmpeg\ffmpeg.exe" }
    $command = Get-Command ffmpeg.exe -ErrorAction SilentlyContinue
    if ($command) { $places += $command.Source }
    $places += Get-ChildItem "$env:LOCALAPPDATA\Microsoft\WinGet\Packages\Gyan.FFmpeg*\*\bin\ffmpeg.exe" -ErrorAction SilentlyContinue | ForEach-Object FullName
    foreach ($path in $places) {
        # ярлык winget разворачиваем до настоящего файла
        $item = Get-Item -LiteralPath $path
        if ($item.LinkType -eq 'SymbolicLink') { $path = @($item.Target)[0] }
        # подходит сборка одним файлом (без соседних DLL), с ffprobe, умеющая
        # снимать экран (ddagrab) и кодировать на видеокарте
        $folder = Split-Path $path
        if (-not (Test-Path -LiteralPath "$folder\ffprobe.exe")) { continue }
        if (Get-ChildItem -LiteralPath $folder -Filter 'avcodec-*.dll') { continue }
        if ((& $path -hide_banner -filters 2>$null | Out-String) -notmatch 'ddagrab') { continue }
        if ((& $path -hide_banner -encoders 2>$null | Out-String) -match 'h264_(nvenc|amf|qsv)') { return $path }
    }
    return $null
}

function Get-Running {
    Get-Process Ghostclip, Ghostclip.Worker, ffmpeg, ffprobe -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and $_.Path.StartsWith("$Target\", [StringComparison]::OrdinalIgnoreCase) }
}

function Stop-Recorder {
    $running = @(Get-Running)
    if (-not $running) { return }
    # Событие общее для сеанса Windows. Не закрываем трей из другой папки.
    $exit = $null
    if (($running.Path -contains "$Target\Ghostclip.exe") -and
        [Threading.EventWaitHandle]::TryOpenExisting('Local\Ghostclip.Exit', [ref]$exit)) {
        $exit.Set() | Out-Null
        $exit.Dispose()
    }
    # Галерея работает отдельным процессом. Даём ей и записи время завершиться.
    foreach ($process in $running) {
        if ($process.ProcessName -eq 'Ghostclip' -and !$process.HasExited) {
            try { $process.CloseMainWindow() | Out-Null } catch [InvalidOperationException] {}
        }
    }
    for ($i = 0; $i -lt 30 -and (Get-Running); $i++) { Start-Sleep -Milliseconds 500 }
    Get-Running | Stop-Process -Force
    Start-Sleep -Seconds 1
}

if ($StopOnly) {
    Stop-Recorder
    return
}

$runtime = "$env:ProgramFiles\dotnet\shared\Microsoft.WindowsDesktop.App\10.*"
if (-not (Test-Path $runtime)) {
    Write-Host 'Ставлю .NET 10 Desktop Runtime...'
    winget install --id Microsoft.DotNet.DesktopRuntime.10 -e --silent --disable-interactivity --accept-source-agreements --accept-package-agreements
    if (-not (Test-Path $runtime)) { throw '.NET 10 Desktop Runtime не установился.' }
}

$ffmpeg = Find-Ffmpeg
if (-not $ffmpeg) {
    Write-Host 'Ставлю FFmpeg (движок записи, около 250 МБ)...'
    winget install --id Gyan.FFmpeg -e --silent --disable-interactivity --accept-source-agreements --accept-package-agreements
    $ffmpeg = Find-Ffmpeg
    if (-not $ffmpeg) { throw 'FFmpeg не найден. Перезагрузи компьютер и повтори установку.' }
}
Write-Host "FFmpeg: $ffmpeg"

Stop-Recorder
[IO.Directory]::CreateDirectory($Stage) | Out-Null
foreach ($name in 'ffmpeg.exe', 'ffprobe.exe') {
    $file = Join-Path (Split-Path $ffmpeg) $name
    $destination = Join-Path $Stage $name
    if ($file -ne $destination) { Copy-Item -LiteralPath $file -Destination $destination -Force }
}
