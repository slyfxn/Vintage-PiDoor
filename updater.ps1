$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$user = if ($env:GITHUB_USER) { $env:GITHUB_USER.Trim() } else { '' }
$repo = if ($env:GITHUB_REPO) { $env:GITHUB_REPO.Trim() } else { '' }

if ([string]::IsNullOrWhiteSpace($user) -or [string]::IsNullOrWhiteSpace($repo)) {
    Write-Host '[ОШИБКА] Не заданы GITHUB_USER / GITHUB_REPO. Запускайте скрипт через PiDoor-Updater.bat.' -ForegroundColor Red
    exit 1
}

$manifestUrl = "https://github.com/$user/$repo/releases/download/mods/manifest.json"
$regPath = 'HKCU:\Software\VSModUpdater'

# 1. Определяем папку VintagestoryData
$dataPath = Join-Path $env:APPDATA 'VintagestoryData'
if (-not (Test-Path -LiteralPath $dataPath)) {
    if (Test-Path -LiteralPath $regPath) {
        $saved = (Get-ItemProperty -Path $regPath -Name 'DataPath' -ErrorAction SilentlyContinue).DataPath
        if ($saved -and (Test-Path -LiteralPath $saved)) { $dataPath = $saved }
    }
}

if (-not (Test-Path -LiteralPath $dataPath)) {
    Write-Host 'Папка VintagestoryData не найдена по стандартному пути.' -ForegroundColor Yellow
    $inputPath = Read-Host 'Вставьте полный путь к вашей папке VintagestoryData'
    $inputPath = $inputPath.Trim('"').Trim()
    if (-not (Test-Path -LiteralPath $inputPath)) {
        Write-Host '[ОШИБКА] Указанная папка не существует.' -ForegroundColor Red
        exit 1
    }
    $dataPath = $inputPath
    if (-not (Test-Path -LiteralPath $regPath)) { New-Item -Path $regPath -Force | Out-Null }
    Set-ItemProperty -Path $regPath -Name 'DataPath' -Value $dataPath
}

$modsDir = Join-Path $dataPath 'Mods'
$modsByServerDir = Join-Path $dataPath 'ModsByServer'
if (-not (Test-Path -LiteralPath $modsDir)) { New-Item -ItemType Directory -Path $modsDir -Force | Out-Null }

Write-Host "Папка игры: $dataPath" -ForegroundColor Cyan

# 2. Загружаем manifest.json
Write-Host 'Загрузка списка модов с GitHub...' -ForegroundColor Cyan
try {
    $wc = New-Object System.Net.WebClient
    $wc.Encoding = [System.Text.Encoding]::UTF8
    $manifestRaw = $wc.DownloadString($manifestUrl).TrimStart([char]0xFEFF)
    $manifest = $manifestRaw | ConvertFrom-Json
} catch {
    Write-Host "[ОШИБКА] Не удалось скачать manifest.json: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}

$serverModsAll = @()
if ($manifest.PSObject.Properties['mods'] -and $manifest.mods) {
    $serverModsAll = @($manifest.mods)
}

$localModsAll = @()
if ($manifest.PSObject.Properties['localMods'] -and $manifest.localMods) {
    $localModsAll = @($manifest.localMods)
}

$keepLocalPatterns = @()
if ($manifest.PSObject.Properties['keepLocal'] -and $manifest.keepLocal) {
    $keepLocalPatterns = @($manifest.keepLocal)
}

# 3. Меню выбора режима
Write-Host ''
Write-Host '=== Режим обновления ===' -ForegroundColor White
Write-Host '  [1] Обновить моды сервера (уже установленные локальные моды не удаляются)'
Write-Host "  [2] Обновить моды сервера + установить/обновить локальные моды (доступно: $($localModsAll.Count))"
Write-Host '  [3] Очистить локальные моды (удалить все локальные/лишние, оставить только серверные)'
Write-Host '  [4] Чистая установка (полностью очистить Mods и скачать всё заново)'

if ($localModsAll.Count -gt 0) {
    $localLabels = @()
    foreach ($lm in $localModsAll) {
        $label = if ($lm.PSObject.Properties['name'] -and $lm.name) { "$($lm.name) ($($lm.fileName))" } else { $lm.fileName }
        $localLabels += $label
    }
    Write-Host "  Локальные моды в сборке: $($localLabels -join ', ')" -ForegroundColor DarkGray
}

Write-Host ''
$mode = (Read-Host 'Выберите режим [1-4, Enter = 1]').Trim()
if ([string]::IsNullOrWhiteSpace($mode)) { $mode = '1' }
if ($mode -notin @('1', '2', '3', '4')) {
    Write-Host '[ОШИБКА] Неверный выбор. Введите число от 1 до 4.' -ForegroundColor Red
    exit 1
}

$includeLocal = $false
$removeLocal = $false
$cleanInstall = $false
$includeServer = $false

switch ($mode) {
    '1' {
        $includeLocal = $false
    }
    '2' {
        $includeLocal = $true
    }
    '3' {
        $removeLocal = $true
    }
    '4' {
        $cleanInstall = $true
        if ($localModsAll.Count -gt 0) {
            $ansLocal = Read-Host 'Установить также локальные моды после очистки? [y/N]'
            $includeLocal = ($ansLocal -match '^(y|yes|д|да)$')
        }
    }
}

if ($mode -ne '3') {
    $ansServer = Read-Host 'Скачивать также серверные (server-only) моды? (обычно не нужно) [y/N]'
    $includeServer = ($ansServer -match '^(y|yes|д|да)$')
}

# 4. Формируем целевой список модов
$targetMods = @()
foreach ($m in $serverModsAll) {
    if ($includeServer -or (-not $m.serverOnly)) {
        $targetMods += $m
    }
}

$localModNames = @{}
foreach ($lm in $localModsAll) {
    $localModNames[$lm.fileName.ToLowerInvariant()] = $true
}

if ($includeLocal) {
    foreach ($lm in $localModsAll) {
        $targetMods += $lm
    }
}

$targetNames = @{}
foreach ($m in $targetMods) {
    $targetNames[$m.fileName.ToLowerInvariant()] = $true
}

# 5. Очистка кэша ModsByServer (убирает конфликты дублей)
if (Test-Path -LiteralPath $modsByServerDir) {
    Write-Host 'Очистка кэша ModsByServer...' -ForegroundColor Yellow
    Get-ChildItem -Path $modsByServerDir -Force | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
}

# 6. Очистка папки Mods в зависимости от режима
$removed = 0
$keptLocal = 0
$localFiles = @(Get-ChildItem -Path $modsDir -File | Where-Object { $_.Extension -in '.zip', '.dll' })

if ($cleanInstall) {
    Write-Host 'Полная очистка папки Mods...' -ForegroundColor Yellow
    foreach ($file in $localFiles) {
        Remove-Item -LiteralPath $file.FullName -Force
        $removed++
    }
    Write-Host "  [-] Удалено файлов: $removed" -ForegroundColor DarkYellow
} elseif ($removeLocal) {
    Write-Host 'Удаление локальных и лишних модов...' -ForegroundColor Yellow
    # Оставляем только серверные моды (и serverOnly, если они были у игрока, не трогаем? Нет, чистим всё, чего нет в серверном списке)
    $allServerNames = @{}
    foreach ($m in $serverModsAll) {
        $allServerNames[$m.fileName.ToLowerInvariant()] = $true
    }
    foreach ($file in $localFiles) {
        $lower = $file.Name.ToLowerInvariant()
        if ($localModNames.ContainsKey($lower) -or (-not $allServerNames.ContainsKey($lower))) {
            Write-Host "  [-] Удалён локальный/лишний мод: $($file.Name)" -ForegroundColor DarkYellow
            Remove-Item -LiteralPath $file.FullName -Force
            $removed++
        }
    }
    Write-Host ''
    Write-Host "Готово! Удалено локальных/лишних модов: $removed" -ForegroundColor Green
    exit 0
} else {
    foreach ($file in $localFiles) {
        $lower = $file.Name.ToLowerInvariant()
        if ($targetNames.ContainsKey($lower)) {
            continue
        }

        # В режиме [1] не удаляем локальные моды из localMods, если игрок их уже ставил ранее
        if ((-not $includeLocal) -and $localModNames.ContainsKey($lower)) {
            Write-Host "  [=] Сохранён локальный мод: $($file.Name)" -ForegroundColor DarkGray
            $keptLocal++
            continue
        }

        # Проверяем маски keepLocal (личные файлы вроде local_*.zip)
        $isProtected = $false
        foreach ($pattern in $keepLocalPatterns) {
            if ($file.Name -like $pattern) {
                $isProtected = $true
                break
            }
        }
        if ($isProtected) {
            Write-Host "  [=] Сохранён по маске keepLocal: $($file.Name)" -ForegroundColor DarkGray
            $keptLocal++
            continue
        }

        Write-Host "  [-] Удалён лишний мод: $($file.Name)" -ForegroundColor DarkYellow
        Remove-Item -LiteralPath $file.FullName -Force
        $removed++
    }
}

# 7. Проверяем SHA256 и докачиваем отсутствующие или изменённые моды
$downloaded = 0
$skipped = 0
$total = $targetMods.Count
$idx = 0

foreach ($m in $targetMods) {
    $idx++
    $dest = Join-Path $modsDir $m.fileName
    $needDownload = $true

    if ((-not $cleanInstall) -and (Test-Path -LiteralPath $dest)) {
        $localHash = (Get-FileHash -LiteralPath $dest -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($localHash -eq $m.sha256.ToLowerInvariant()) {
            $needDownload = $false
            $skipped++
        }
    }

    if ($needDownload) {
        Write-Host "  [$idx/$total] Скачивание: $($m.fileName)..." -ForegroundColor Green
        $tmp = "$dest.tmp"
        Invoke-WebRequest -Uri $m.downloadUrl -OutFile $tmp -UseBasicParsing
        Move-Item -LiteralPath $tmp -Destination $dest -Force
        $downloaded++
    }
}

Write-Host ''
$summary = "Готово! Актуальных: $skipped | Скачано/обновлено: $downloaded | Удалено: $removed"
if ($keptLocal -gt 0) {
    $summary += " | Сохранено локальных: $keptLocal"
}
Write-Host $summary -ForegroundColor Green
