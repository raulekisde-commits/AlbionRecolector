# Configuracion inicial (correr una sola vez):
#  1. Mueve la skill a .claude/skills/
#  2. Crea el repo git y hace el primer commit
#  3. Si le pasas -Remote, conecta GitHub y sube
#
# Uso:  .\scripts\setup.ps1
#       .\scripts\setup.ps1 -Remote https://github.com/TU_USUARIO/AlbionRecolector.git
param([string]$Remote)

$ErrorActionPreference = "Stop"
Set-Location (Join-Path $PSScriptRoot "..")

# 1. Skill
$pend = "skill-pendiente\albion-sync-protocolo-red"
if (Test-Path $pend) {
    New-Item -ItemType Directory -Force -Path ".claude\skills" | Out-Null
    Move-Item -Force $pend ".claude\skills\"
    Remove-Item -Recurse -Force "skill-pendiente"
    Write-Host "Skill instalada en .claude\skills\albion-sync-protocolo-red"
}

# 2. Git
if (-not (Test-Path ".git")) {
    git init -q -b main
    git config core.autocrlf true
    git add -A
    git commit -qm "Estructura inicial: contexto, protocol-map y skill de sincronizacion"
    Write-Host "Repo git creado con el primer commit"
}

# 3. GitHub
if ($Remote) {
    git remote add origin $Remote
    git push -u origin main
}

git log --oneline -1
