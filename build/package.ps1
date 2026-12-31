# Собирает ClipRecorder.zip: программа + install.bat.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$package = Join-Path $root 'artifacts\package'
$zip = Join-Path $root 'artifacts\ClipRecorder.zip'

if (Test-Path -LiteralPath $package) { Remove-Item -LiteralPath $package -Recurse -Force }
foreach ($project in 'Ghostclip.Host', 'Ghostclip.Worker') {
    # ContinuousIntegrationBuild и PathMap: чтобы в файлы не попали пути с компьютера сборщика
    dotnet publish "$root\src\$project\$project.csproj" -c Dist -r win-x64 --self-contained false `
        -p:DebugType=none -p:ContinuousIntegrationBuild=true "-p:PathMap=$root=/src" `
        -o "$package\app" -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "Не собрался $project" }
}

# cmd.exe требует в .bat переводы строк Windows
$bat = [IO.File]::ReadAllText("$root\installer\install.bat") -replace "`r`n", "`n" -replace "`n", "`r`n"
[IO.File]::WriteAllText("$package\install.bat", $bat, (New-Object Text.UTF8Encoding($false)))
$bat = [IO.File]::ReadAllText("$root\installer\report.bat") -replace "`r`n", "`n" -replace "`n", "`r`n"
[IO.File]::WriteAllText("$package\report.bat", $bat, (New-Object Text.UTF8Encoding($false)))
Copy-Item -LiteralPath "$root\LICENSE" "$package\LICENSE-Ghostclip.txt"

Compress-Archive -Path "$package\*" -DestinationPath $zip -Force
Write-Host "Готово: $zip"
