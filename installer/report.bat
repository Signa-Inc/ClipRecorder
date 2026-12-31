<# :
@echo off
chcp 65001 >nul
set "SELF=%~f0"
powershell -NoProfile -ExecutionPolicy Bypass -Command "& ([scriptblock]::Create([IO.File]::ReadAllText($env:SELF, [Text.Encoding]::UTF8)))"
if not defined GC_NOPAUSE pause
exit /b
#>

# Собирает всё нужное для поиска неполадки в один текстовый файл на рабочем столе.
# Ничего не меняет и никуда сам не отправляет. Имя пользователя из текста убирается.

$ErrorActionPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$lines = New-Object System.Collections.Generic.List[string]
# раздел, который не удалось собрать, не должен пропадать молча
function Add-Section($title, [scriptblock]$content) {
    $lines.Add('')
    $lines.Add("===== $title")
    try {
        $found = @(& $content)
        foreach ($line in $found) { if ($null -ne $line) { $lines.Add([string]$line) } }
        if (-not $found.Count) { $lines.Add('(пусто)') }
    }
    catch { $lines.Add("не удалось: $($_.Exception.Message)") }
}

$data = "$env:LOCALAPPDATA\GhostclipData"
$app = "$env:LOCALAPPDATA\Programs\Ghostclip"

Write-Host 'Собираю отчёт...'
Add-Section 'Система' { (Get-Date).ToString('yyyy-MM-dd HH:mm:ss'); $os = Get-CimInstance Win32_OperatingSystem; "$($os.Caption) $($os.Version)" }
Add-Section 'Видеокарты' { Get-CimInstance Win32_VideoController | ForEach-Object { "$($_.Name), драйвер $($_.DriverVersion), $($_.CurrentHorizontalResolution)x$($_.CurrentVerticalResolution) @ $($_.CurrentRefreshRate)" } }
Add-Section '.NET' { Get-ChildItem "$env:ProgramFiles\dotnet\shared\Microsoft.WindowsDesktop.App" | ForEach-Object Name }
Add-Section 'Файлы программы' { if (Test-Path -LiteralPath $app) { Get-ChildItem -LiteralPath $app -Recurse -File | ForEach-Object { "$($_.FullName.Substring($app.Length))  $($_.Length)  $($_.LastWriteTime.ToString('MM-dd HH:mm'))" } } else { 'программа не установлена' } }
Add-Section 'FFmpeg' { if (Test-Path -LiteralPath "$app\ffmpeg\ffmpeg.exe") { & "$app\ffmpeg\ffmpeg.exe" -hide_banner -version | Select-Object -First 1 } }
Add-Section 'Запущенные программы, которые могут мешать' { Get-Process Ghostclip, Ghostclip.Worker, ffmpeg, obs64, 'NVIDIA Overlay', 'NVIDIA Share', nvsphelper64, GameBar, Bandicam, fraps | ForEach-Object { "$($_.Name)  pid $($_.Id)" } }
foreach ($name in 'config.json', 'probe.json', 'status.json') {
    Add-Section $name { if (Test-Path -LiteralPath "$data\$name") { Get-Content -LiteralPath "$data\$name" -Encoding UTF8 } }
}
foreach ($kind in 'worker', 'host') {
    Add-Section "Журнал $kind (последние 200 строк)" {
        $log = Get-ChildItem "$data\Logs\$kind-*.log" | Sort-Object LastWriteTime | Select-Object -Last 1
        if ($log) { Get-Content -LiteralPath $log.FullName -Encoding UTF8 -Tail 200 }
    }
}

$text = $lines -join "`r`n"
$text = $text -replace [regex]::Escape($env:USERPROFILE), 'C:\Users\<user>'
$text = $text -replace [regex]::Escape($env:USERPROFILE.Replace('\', '\\')), 'C:\\Users\\<user>'
$folder = $env:GC_REPORT_DIR
if (-not $folder) { $folder = [Environment]::GetFolderPath('Desktop') }
$report = Join-Path $folder 'ClipRecorder-report.txt'
[IO.File]::WriteAllText($report, $text, (New-Object Text.UTF8Encoding($true)))

Write-Host ''
Write-Host "Готово: $report" -ForegroundColor Green
Write-Host 'Отправь этот файл в бота в Telegram (или перетащи в чат).'
if (-not $env:GC_NOPAUSE) { Start-Process explorer.exe "/select,`"$report`"" }
