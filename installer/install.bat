<# :
@echo off
chcp 65001 >nul
set "SELF=%~f0"
powershell -NoProfile -ExecutionPolicy Bypass -Command "& ([scriptblock]::Create([IO.File]::ReadAllText($env:SELF, [Text.Encoding]::UTF8)))"
set "RC=%errorlevel%"
if not defined GC_NOPAUSE pause
exit /b %RC%
#>

# Установка программы записи (Ghostclip с доработками).
# Права администратора нужны только самим установщикам .NET и FFmpeg, если их нет.

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

function Find-Ffmpeg {
    $places = @()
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

try {
    Write-Host ''
    Write-Host '=== Установка программы записи ===' -ForegroundColor Cyan
    $source = Join-Path (Split-Path $env:SELF) 'app'
    if (-not (Test-Path -LiteralPath "$source\Ghostclip.exe")) {
        throw 'Рядом нет папки app. Сначала распакуй весь архив: правая кнопка -> "Извлечь всё".'
    }
    $target = $env:GC_TARGET
    if (-not $target) { $target = "$env:LOCALAPPDATA\Programs\Ghostclip" }

    # 1. .NET 10 Desktop Runtime
    if (-not (Test-Path "$env:ProgramFiles\dotnet\shared\Microsoft.WindowsDesktop.App\10.*")) {
        Write-Host 'Ставлю .NET 10 (нужен для запуска программы)...'
        winget install --id Microsoft.DotNet.DesktopRuntime.10 -e --accept-source-agreements --accept-package-agreements
        if (-not (Test-Path "$env:ProgramFiles\dotnet\shared\Microsoft.WindowsDesktop.App\10.*")) { throw '.NET 10 не установился.' }
    }

    # 2. FFmpeg (движок записи)
    $ffmpeg = Find-Ffmpeg
    if (-not $ffmpeg) {
        Write-Host 'Ставлю FFmpeg (движок записи, около 250 МБ)...'
        winget install --id Gyan.FFmpeg -e --accept-source-agreements --accept-package-agreements
        $ffmpeg = Find-Ffmpeg
        if (-not $ffmpeg) { throw 'FFmpeg не найден. Перезагрузи компьютер и запусти install.bat ещё раз.' }
    }
    Write-Host "FFmpeg: $ffmpeg"

    # 3. Закрываем старую копию, если запущена
    $exit = $null
    if ([Threading.EventWaitHandle]::TryOpenExisting('Local\Ghostclip.Exit', [ref]$exit)) {
        $exit.Set() | Out-Null
        $exit.Dispose()
    }
    # ждём до 15 секунд, пока старая копия допишет файлы и закроется сама
    function Get-Running {
        Get-Process Ghostclip, Ghostclip.Worker, ffmpeg, ffprobe -ErrorAction SilentlyContinue |
            Where-Object { $_.Path -and $_.Path.StartsWith("$target\", [StringComparison]::OrdinalIgnoreCase) }
    }
    for ($i = 0; $i -lt 30 -and (Get-Running); $i++) { Start-Sleep -Milliseconds 500 }
    Get-Running | Stop-Process -Force
    Start-Sleep -Seconds 1

    # 4. Копируем программу и FFmpeg
    New-Item -ItemType Directory -Force "$target\ffmpeg" | Out-Null
    Copy-Item "$source\*" $target -Recurse -Force
    Copy-Item -LiteralPath $ffmpeg "$target\ffmpeg\ffmpeg.exe" -Force
    Copy-Item -LiteralPath (Join-Path (Split-Path $ffmpeg) 'ffprobe.exe') "$target\ffmpeg\ffprobe.exe" -Force
    Copy-Item -LiteralPath (Join-Path (Split-Path $env:SELF) 'LICENSE-Ghostclip.txt') $target -Force
    # файлы из интернета Windows помечает как "заблокированные" - снимаем пометку со своей копии
    Get-ChildItem $target -Recurse -File | Unblock-File

    # 5. OBS из прошлого батника занимает те же клавиши - убираем его автозапуск
    $startup = $env:GC_STARTUP
    if (-not $startup) { $startup = [Environment]::GetFolderPath('Startup') }
    if (Test-Path -LiteralPath "$startup\OBS Replay10.lnk") {
        Remove-Item -LiteralPath "$startup\OBS Replay10.lnk"
        Write-Host 'Убрал автозапуск OBS от прошлого батника (у него те же клавиши).' -ForegroundColor Yellow
    }
    if (-not $env:GC_STARTUP -and (Get-Process obs64 -ErrorAction SilentlyContinue)) {
        Write-Host 'Сейчас запущен OBS. Закрой его: значок у часов -> Выход.' -ForegroundColor Yellow
    }

    # 6. Ярлык в меню "Пуск" и запуск
    $menu = $env:GC_STARTMENU
    if (-not $menu) { $menu = [Environment]::GetFolderPath('Programs') }
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut("$menu\Ghostclip.lnk")
    $shortcut.TargetPath = "$target\Ghostclip.exe"
    $shortcut.WorkingDirectory = $target
    $shortcut.Save()
    Start-Process "$target\Ghostclip.exe" -WorkingDirectory $target

    Write-Host ''
    Write-Host 'ГОТОВО. Программа работает в фоне (значок у часов) и запускается вместе с Windows.' -ForegroundColor Green
    Write-Host '  Alt+F1   скриншот всего экрана'
    Write-Host '  Alt+F2   скриншот окна (щелчок) или области (выделить)'
    Write-Host '  Alt+F9   начать / остановить запись'
    Write-Host '  Alt+F10  сохранить последние 10 минут'
    Write-Host "  Файлы:   $([Environment]::GetFolderPath('MyVideos'))\Ghostclip"
    Write-Host ''
    Write-Host 'ВАЖНО: выключи оверлей NVIDIA, у него те же клавиши.' -ForegroundColor Yellow
    Write-Host '  NVIDIA App -> Настройки -> Оверлей NVIDIA -> выключить'
}
catch {
    Write-Host ''
    Write-Host "ОШИБКА: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host "Строка: $($_.InvocationInfo.ScriptLineNumber)"
    exit 1
}
