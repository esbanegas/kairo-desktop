param(
    [Parameter(Mandatory = $true)] [string]$BackendRepo,
    [Parameter(Mandatory = $true)] [string]$DesktopRepo,
    [Parameter(Mandatory = $true)] [ValidateSet("alpha", "beta", "production")] [string]$Channel,
    [Parameter(Mandatory = $true)] [string]$Version,
    [Parameter(Mandatory = $true)] [string]$OutFile,
    [switch]$RequireServer
)

# ============================================================
# F2 · Contrato de versiones: calcula la seccion "compat" del manifiesto.
#
#   compat.min_backend_version  version minima del backend del Servidor que
#                               necesita el frontend de este release
#   compat.backend_source       huella del codigo del backend (sha256:...)
#   compat.reason               backend_changed | frontend_only | forced | first_release
#
# Huella: SHA-256 de `git ls-tree -r HEAD` sobre las carpetas que entran en
# backend.zip. Docs, pruebas y scratch no cuentan: un commit solo de
# documentacion no obliga a actualizar el Servidor.
#
# Se detiene (exit 1) si:
#   - enlip-services tiene cambios sin commit en esas carpetas (la huella no
#     representaria lo que se empaqueta);
#   - no se puede comparar con el manifiesto publicado del canal (sin red, o el
#     latest-<canal>.json local esta atrasado respecto de origin/main).
#
# Escribe el resultado en $OutFile (JSON) para que publish.bat lo lea.
# Ver docs/acceso-web-y-servicio/fases/F2-contrato-de-versiones.md
# ============================================================

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

# Lo que entra en backend.zip (ENLIPWebApi y sus referencias) y los archivos de
# compilacion de la raiz. launchSettings.json es solo de desarrollo.
$BackendPaths = @(
    "ENLIPWebApi", "ENLIP.Application", "ENLIP.Common", "ENLIP.Domain",
    "ENLIP.Infrastructure", "Kairo.Hub", "ShieldCore",
    "ENLIPWebApi.sln", "nuget.config", "global.json",
    "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"
)
$ExcludedFiles = @("ENLIPWebApi/Properties/launchSettings.json")

function Fail($message) {
    Write-Host "[ERROR] $message" -ForegroundColor Red
    exit 1
}

function Invoke-Git([string]$repo, [string[]]$arguments) {
    # En PowerShell 5.1 el stderr de un ejecutable redirigido llega como error:
    # con "Stop" una simple advertencia de git abortaria el script.
    $ErrorActionPreference = "Continue"
    $output = & git -C $repo @arguments 2>&1 | ForEach-Object { "$_" }
    return @{ Code = $LASTEXITCODE; Output = ($output | Out-String) }
}

# ── 1. Cambios sin commit en el backend ─────────────────────────────────────
$status = Invoke-Git $BackendRepo (@("status", "--porcelain", "--") + $BackendPaths + ($ExcludedFiles | ForEach-Object { ":(exclude)$_" }))
if ($status.Code -ne 0) { Fail "No se pudo leer el estado de git de $BackendRepo.`n$($status.Output)" }
if ($status.Output.Trim() -ne "") {
    Write-Host "[ERROR] enlip-services tiene cambios sin commit en el codigo del backend:" -ForegroundColor Red
    Write-Host $status.Output
    Write-Host "        Haz commit, guardalos aparte (stash) o compila desde un worktree limpio." -ForegroundColor Red
    Write-Host "        La huella del backend no representaria lo que se empaqueta." -ForegroundColor Red
    exit 1
}

# ── 2. Huella del codigo del backend ─────────────────────────────────────────
$tree = Invoke-Git $BackendRepo (@("ls-tree", "-r", "HEAD", "--") + $BackendPaths)
if ($tree.Code -ne 0 -or $tree.Output.Trim() -eq "") { Fail "No se pudo calcular la huella del backend.`n$($tree.Output)" }
# ls-tree no acepta exclusiones: se filtran aqui. Formato: "<modo> <tipo> <hash>`t<ruta>".
$lines = ($tree.Output -replace "`r", "").Trim() -split "`n" |
    Where-Object { $ExcludedFiles -notcontains ($_ -split "`t", 2)[1] }
$normalized = $lines -join "`n"
$sha = [System.Security.Cryptography.SHA256]::Create()
$hashBytes = $sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($normalized))
$fingerprint = "sha256:" + (($hashBytes | ForEach-Object { $_.ToString("x2") }) -join "")
$head = (Invoke-Git $BackendRepo @("rev-parse", "--short", "HEAD")).Output.Trim()
Write-Host "[F2] Huella del backend: $fingerprint (enlip-services $head)"

# ── 3. Manifiesto publicado del canal ───────────────────────────────────────
$manifestRel = "installer/updates/latest-$Channel.json"
$localManifest = Join-Path $DesktopRepo $manifestRel
$previous = $null

$fetch = Invoke-Git $DesktopRepo @("fetch", "--quiet", "origin", "main")
if ($fetch.Code -ne 0) {
    Fail "No se pudo consultar origin/main de kairo-desktop para leer el manifiesto publicado ($manifestRel).`n$($fetch.Output)`nSin esa comparacion no se sabe si el release es solo de frontend."
}
$remote = Invoke-Git $DesktopRepo @("show", "origin/main:$manifestRel")
if ($remote.Code -eq 0 -and $remote.Output.Trim() -ne "") {
    if (Test-Path $localManifest) {
        $localText = (Get-Content $localManifest -Raw -Encoding UTF8) -replace "`r", ""
        if ($localText.Trim() -ne ($remote.Output -replace "`r", "").Trim()) {
            Fail "El $manifestRel local no coincide con el de origin/main. Ejecuta 'git pull' en kairo-desktop y vuelve a compilar."
        }
    }
    try { $previous = $remote.Output | ConvertFrom-Json } catch { Fail "El manifiesto publicado ($manifestRel) no es JSON valido: $($_.Exception.Message)" }
} else {
    Write-Host "[F2] No hay manifiesto publicado para el canal $Channel."
}

# ── 4. Decision ─────────────────────────────────────────────────────────────
$prevCompat = $null
if ($previous -and ($previous.PSObject.Properties.Name -contains "compat")) { $prevCompat = $previous.compat }

if ($RequireServer) {
    $min = $Version; $reason = "forced"
    $msg = "Forzado (--require-server): los Clientes esperan a que el Servidor tenga $Version."
} elseif (-not $prevCompat -or -not $prevCompat.backend_source -or -not $prevCompat.min_backend_version) {
    $min = $Version; $reason = "first_release"
    $msg = "Primer release con F2 en el canal (el manifiesto anterior no tiene compat): los Clientes esperan a que el Servidor tenga $Version."
} elseif ($prevCompat.backend_source -eq $fingerprint) {
    $min = [string]$prevCompat.min_backend_version; $reason = "frontend_only"
    $msg = "Release solo de frontend (backend igual a v$($previous.app.version)): los Clientes NO esperan al Servidor; basta con que tenga $min."
} else {
    $min = $Version; $reason = "backend_changed"
    $msg = "Release con cambios de backend: los Clientes esperan a que el Servidor tenga $Version."
}

Write-Host "[F2] $msg" -ForegroundColor Cyan
$result = [ordered]@{ min_backend_version = $min; backend_source = $fingerprint; reason = $reason }
$result | ConvertTo-Json | Set-Content -Path $OutFile -Encoding ASCII
exit 0
