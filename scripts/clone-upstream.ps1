# Clona o actualiza los repos de referencia en upstream/ (no se versiona).
$ErrorActionPreference = "Stop"
Set-Location (Join-Path $PSScriptRoot "..")
New-Item -ItemType Directory -Force -Path upstream | Out-Null

function Sync-Repo($url, $name) {
    $dir = "upstream/$name"
    if (Test-Path "$dir/.git") {
        git -C $dir fetch --quiet origin
        git -C $dir pull --quiet --ff-only
    } else {
        git clone --quiet --filter=blob:none $url $dir
    }
    $last = git -C $dir log -1 --format="%h %cs %s"
    Write-Host "${name}: $last"
}

Sync-Repo "https://github.com/ao-data/albiondata-client.git" "albiondata-client"
Sync-Repo "https://github.com/Triky313/AlbionOnline-StatisticsAnalysis.git" "StatisticsAnalysis"
