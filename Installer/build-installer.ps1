<#
.SYNOPSIS
    Builds the Cantio installer.
.DESCRIPTION
    1. Reads <Version> from Cantio/Cantio.csproj
    2. Verifies Cantio.db exists at repo root
    3. Checks signtool.exe and Installer\certyfikat-podpisu.crt (skipped with -BezPodpisu)
    4. Runs dotnet publish (self-contained)
    5. Signs Cantio.exe, Cantio.dll and Cantio.Core.dll in the publish folder (skipped with -BezPodpisu)
    6. Runs Inno Setup compiler (iscc.exe)
    7. Signs the installer .exe (skipped with -BezPodpisu) and verifies every signed file
    8. Prints path to the produced installer .exe
    Signing uses the Certum smart card in the reader; the PIN is entered in the Certum window.
.PARAMETER Arch
    Target architecture: x64 (default) or x86. Use "both" to build both variants.
.PARAMETER BezPodpisu
    Test build without the signing card: no signing, a warning is printed, the rest of the build runs normally.
.PARAMETER Kontener
    Key container name on the card (see certutil -scinfo). Defaults to the owner's Certum container.
.EXAMPLE
    .\build-installer.ps1
    .\build-installer.ps1 -Arch x86
    .\build-installer.ps1 -Arch both
    .\build-installer.ps1 -BezPodpisu
#>

param(
    [ValidateSet('x64', 'x86', 'both')]
    [string]$Arch = 'x64',
    [switch]$BezPodpisu,
    [string]$Kontener = 'E8159BBB62CAAFEB913422E46AEF4E9D5496256'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# ── Paths ─────────────────────────────────────────────────────────────────────

$RepoRoot   = Resolve-Path "$PSScriptRoot\.."
$CsprojPath = Join-Path $RepoRoot "Cantio\Cantio.csproj"
$SeedDbPath = Join-Path $RepoRoot "Cantio.db"
$IssPath    = Join-Path $PSScriptRoot "cantio.iss"
$IsccExe    = "C:\Program Files (x86)\Inno Setup 6\iscc.exe"
$CertPath   = Join-Path $PSScriptRoot "certyfikat-podpisu.crt"

# ── Step 1: Read version ──────────────────────────────────────────────────────

[xml]$csproj = Get-Content $CsprojPath
$Version = $csproj.Project.PropertyGroup |
    Where-Object { $_.Version } |
    Select-Object -First 1 -ExpandProperty Version

if (-not $Version) {
    Write-Error "Nie znaleziono elementu <Version> w $CsprojPath"
}

Write-Host "Wersja: $Version" -ForegroundColor Cyan

# ── Step 2: Verify seed database ──────────────────────────────────────────────

if (-not (Test-Path $SeedDbPath)) {
    Write-Error "Brak pliku bazy danych: $SeedDbPath`nUmieść Cantio.db w katalogu głównym repozytorium."
}
# base_id nadaje pierwszy start; wspolny z bazy startowej = Pilot mieszalby dane roznych parafii
if ([Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($SeedDbPath)).Contains('base_id')) {
    Write-Error "Baza startowa ma juz nadany identyfikator parafii (base_id): $SeedDbPath"
}

Write-Host "Baza seed: OK ($SeedDbPath)" -ForegroundColor Cyan

# ── Step 3: Inno Setup present? ───────────────────────────────────────────────

if (-not (Test-Path $IsccExe)) {
    Write-Error "Nie znaleziono Inno Setup: $IsccExe`nZainstaluj Inno Setup 6 ze strony https://jrsoftware.org/isinfo.php"
}

if (-not $BezPodpisu) {
    $Signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue |
        Sort-Object FullName | Select-Object -Last 1 -ExpandProperty FullName
    if (-not $Signtool) { Write-Error "signtool.exe not found (Windows SDK). Install the Windows SDK or use -BezPodpisu." }
    if (-not (Test-Path $CertPath)) { Write-Error "Certificate not found: $CertPath" }
}

# ── Helper: Authenticode-sign files (one signtool call, then verify each) ────

function Podpisz([string[]]$Pliki) {
    if ($BezPodpisu) { Write-Warning "Signing skipped (-BezPodpisu): $($Pliki -join ', ')"; return }
    Write-Host "Signing: $($Pliki -join ', ') (enter the card PIN in the Certum window)..." -ForegroundColor Yellow
    & $Signtool sign /f $CertPath /csp 'Microsoft Base Smart Card Crypto Provider' /kc $Kontener `
        /fd sha256 /tr 'http://time.certum.pl' /td sha256 /d 'Cantio' $Pliki
    if ($LASTEXITCODE -ne 0) { throw "signtool sign failed with exit code $LASTEXITCODE." }
    foreach ($plik in $Pliki) {
        & $Signtool verify /pa $plik | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Signature of $plik failed verification (signtool verify /pa)." }
    }
}

# ── Helper: build one architecture ───────────────────────────────────────────

function Build-Arch([string]$TargetArch) {
    $PublishDir = Join-Path $PSScriptRoot "publish$(if ($TargetArch -eq 'x86') { '-x86' })"
    $Rid        = "win-$TargetArch"
    $Suffix     = if ($TargetArch -eq 'x86') { '-x86' } else { '' }

    Write-Host "`nPublikowanie aplikacji ($TargetArch)..." -ForegroundColor Yellow

    dotnet publish $CsprojPath `
        -c Release `
        -r $Rid `
        --self-contained true `
        -o $PublishDir

    if ($LASTEXITCODE -ne 0) {
        Write-Error "dotnet publish nie powiodło się dla $TargetArch (kod: $LASTEXITCODE)"
    }

    Write-Host "Publikowanie $TargetArch`: OK" -ForegroundColor Green

    Podpisz @(
        (Join-Path $PublishDir 'Cantio.exe'),
        (Join-Path $PublishDir 'Cantio.dll'),
        (Join-Path $PublishDir 'Cantio.Core.dll')
    )

    Write-Host "`nKompilowanie instalatora ($TargetArch)..." -ForegroundColor Yellow

    & $IsccExe $IssPath /DAppVersion=$Version /DArch=$TargetArch

    if ($LASTEXITCODE -ne 0) {
        Write-Error "iscc.exe nie powiodło się dla $TargetArch (kod: $LASTEXITCODE)"
    }

    $OutputExe = Join-Path $PSScriptRoot "Output\CantioSetup-$Version$Suffix.exe"
    Podpisz @($OutputExe)
    Write-Host "Instalator gotowy: $OutputExe" -ForegroundColor Green
}

# ── Step 4: Build selected architecture(s) ───────────────────────────────────

if ($Arch -eq 'both') {
    Build-Arch 'x64'
    Build-Arch 'x86'
} else {
    Build-Arch $Arch
}
