param(
    [switch]$IncludeCredentials,
    [string]$CredentialsPath = (Join-Path $env:APPDATA "RevitDriveConnector\credentials.json")
)

$ErrorActionPreference = "Stop"
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $ScriptDir

$DotnetCmd = "dotnet"
if (Test-Path "$env:USERPROFILE\.dotnet\dotnet.exe") {
    $DotnetCmd = "$env:USERPROFILE\.dotnet\dotnet.exe"
}

if ($IncludeCredentials) {
    if (-not (Test-Path $CredentialsPath)) {
        throw "File credentials.json non trovato in '$CredentialsPath'."
    }
    try {
        $credsRaw = Get-Content -Path $CredentialsPath -Raw -Encoding UTF8
        $credsObj = $credsRaw | ConvertFrom-Json
    }
    catch {
        throw "Il file '$CredentialsPath' non è un JSON valido: $($_.Exception.Message)"
    }
    $clientNode = if ($credsObj.PSObject.Properties['installed']) { $credsObj.installed } elseif ($credsObj.PSObject.Properties['web']) { $credsObj.web } else { $null }
    if ($null -eq $clientNode -or [string]::IsNullOrWhiteSpace($clientNode.client_id) -or [string]::IsNullOrWhiteSpace($clientNode.client_secret)) {
        throw "Il file '$CredentialsPath' non contiene credenziali OAuth Google valide (installed/web con client_id e client_secret)."
    }
}

Write-Host "--- 1. Arresto processi RevitDriveConnector di sfondo ---" -ForegroundColor Cyan
Get-Process -Name "*RevitDriveConnector*" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -like "*Setup*" -and $_.Path -like "*RevitDriveConnector*" } | Stop-Process -Force -ErrorAction SilentlyContinue

Write-Host "--- 2. Compilazione Progetti di Base (Core, Addin .NET 8/10 - Serverless) ---" -ForegroundColor Cyan
$binDir = if ($IncludeCredentials) { Join-Path $root "dist\payload_private\bin" } else { Join-Path $root "dist\payload\bin" }
if (Test-Path $binDir) { Remove-Item $binDir -Force -Recurse }
New-Item -ItemType Directory -Path $binDir -Force | Out-Null
$binNet8Dir = Join-Path $binDir "net8"
$binNet10Dir = Join-Path $binDir "net10"
New-Item -ItemType Directory -Path $binNet8Dir -Force | Out-Null
New-Item -ItemType Directory -Path $binNet10Dir -Force | Out-Null

& $DotnetCmd build "$root\RevitDriveConnector.slnx" -c Release
if ($LASTEXITCODE -ne 0) { throw "Errore durante la compilazione di RevitDriveConnector.slnx!" }

Copy-Item "$root\src\RevitDriveConnector.Core\bin\Release\net8.0\*" $binDir -Force -Recurse
Copy-Item "$root\src\RevitDriveConnector.Addin\bin\Release\net10.0-windows\*" $binDir -Force -Recurse
Copy-Item "$root\src\RevitDriveConnector.Addin\bin\Release\net10.0-windows\*" $binNet10Dir -Force -Recurse
Copy-Item "$root\src\RevitDriveConnector.Addin\bin\Release\net8.0-windows\*" $binNet8Dir -Force -Recurse

# Rimuove eventuali credentials.json spuri dai binari compilati
Get-ChildItem -Path $binDir -Filter "credentials.json" -Recurse | Remove-Item -Force -ErrorAction SilentlyContinue

if ($IncludeCredentials) {
    Write-Host "--- 3. Inclusione credentials.json e creazione payload privato ---" -ForegroundColor Cyan
    Copy-Item -Path $CredentialsPath -Destination (Join-Path $binDir "credentials.json") -Force
    $privatePayloadRoot = Join-Path $root "dist\payload_private"
    $privateZip = Join-Path $privatePayloadRoot "payload.zip"
    if (Test-Path $privateZip) {
        Remove-Item $privateZip -Force
    }
    Compress-Archive -Path "$binDir\*" -DestinationPath $privateZip -Force

    Write-Host "--- 4. Creazione Eseguibile Setup Privato Standalone (.NET 8 Compatibility) ---" -ForegroundColor Cyan
    $privateOutDir = Join-Path $root "dist\private"
    New-Item -ItemType Directory -Path $privateOutDir -Force | Out-Null
    if (Test-Path "$privateOutDir\*") { Remove-Item "$privateOutDir\*" -Force -Recurse -ErrorAction SilentlyContinue }
    & $DotnetCmd publish "$root\src\RevitDriveConnector.Installer\RevitDriveConnector.Installer.csproj" -c Release -f net8.0-windows -r win-x64 --self-contained false -p:PublishSingleFile=true -p:PayloadZipPath="$privateZip" -o $privateOutDir
    if ($LASTEXITCODE -ne 0) { throw "Errore durante la pubblicazione dell'installer privato!" }

    $publishedExe = Join-Path $privateOutDir "RevitDriveConnector_Setup.exe"
    $finalPrivateExe = Join-Path $privateOutDir "RevitDriveConnector_Setup_WithCredentials.exe"
    Move-Item -Path $publishedExe -Destination $finalPrivateExe -Force
    $publishedPdb = Join-Path $privateOutDir "RevitDriveConnector_Setup.pdb"
    if (Test-Path $publishedPdb) { Remove-Item $publishedPdb -Force -ErrorAction SilentlyContinue }

    Write-Host "=== PACCHETTO PRIVATO CREATO CON SUCCESSO! ===" -ForegroundColor Green
    Write-Host "Setup EXE Privato (con credentials.json): $finalPrivateExe"
}
else {
    Write-Host "--- 3. Creazione payload.zip per Installer ---" -ForegroundColor Cyan
    $resDir = Join-Path $root "src\RevitDriveConnector.Installer\Resources"
    New-Item -ItemType Directory -Path $resDir -Force | Out-Null
    $zipFile = Join-Path $resDir "payload.zip"
    if (Test-Path $zipFile) {
        Remove-Item $zipFile -Force
    }

    Compress-Archive -Path "$binDir\*" -DestinationPath $zipFile -Force

    Write-Host "--- 4. Creazione Eseguibile Setup Standalone (.NET 8 Compatibility) ---" -ForegroundColor Cyan
    $standaloneDir = Join-Path $root "dist\standalone"
    New-Item -ItemType Directory -Path $standaloneDir -Force | Out-Null
    if (Test-Path "$standaloneDir\*") { Remove-Item "$standaloneDir\*" -Force -Recurse -ErrorAction SilentlyContinue }
    & $DotnetCmd publish "$root\src\RevitDriveConnector.Installer\RevitDriveConnector.Installer.csproj" -c Release -f net8.0-windows -r win-x64 --self-contained false -p:PublishSingleFile=true -o $standaloneDir
    if ($LASTEXITCODE -ne 0) { throw "Errore durante la pubblicazione dell'installer standalone!" }

    # Build standard anche nella cartella dist
    & $DotnetCmd build "$root\src\RevitDriveConnector.Installer\RevitDriveConnector.Installer.csproj" -c Release -o "$root\dist"
    if ($LASTEXITCODE -ne 0) { throw "Errore durante la compilazione dell'installer in dist!" }

    Write-Host "--- 5. Aggiornamento Copia Locale %APPDATA%\RevitDriveConnector\bin ---" -ForegroundColor Cyan
    $appDataBin = Join-Path $env:APPDATA "RevitDriveConnector\bin"
    New-Item -ItemType Directory -Path $appDataBin -Force | Out-Null
    try {
        Copy-Item "$binDir\*" $appDataBin -Force -Recurse -ErrorAction Stop
        Write-Host "Copia in AppData aggiornata con successo." -ForegroundColor Green
    }
    catch {
        Write-Warning "Impossibile aggiornare i file in AppData perché Revit è in esecuzione. Verranno aggiornati al prossimo riavvio di Revit o eseguendo l'installer."
    }

    Write-Host "=== PACCHETTO CREATO CON SUCCESSO! ===" -ForegroundColor Green
    Write-Host "Setup EXE Standalone: $standaloneDir\RevitDriveConnector_Setup.exe"
    Write-Host "Setup EXE Dist: $root\dist\RevitDriveConnector_Setup.exe"
}
