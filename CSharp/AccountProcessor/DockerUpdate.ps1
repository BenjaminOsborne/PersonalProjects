# Pulls the latest code for the current git branch, then rebuilds and (re)starts the
# AccountProcessor container so local Docker runs that code.
# Usage: pwsh -File DockerUpdate.ps1

$ErrorActionPreference = 'Stop'

function Invoke-Step {
    param([string]$Description, [scriptblock]$Command)
    Write-Host $Description -ForegroundColor Cyan
    & $Command
    if ($LASTEXITCODE -ne 0) {
        Write-Host "Failed: $Description (exit code $LASTEXITCODE)" -ForegroundColor Red
        exit $LASTEXITCODE
    }
}

Push-Location $PSScriptRoot
try {
    # Check before pulling: AccountProcessor is a Linux image, so the build fails if Docker Desktop is in Windows containers mode
    $dockerOs = "$(docker version --format '{{.Server.Os}}')".Trim()
    if ($LASTEXITCODE -ne 0) {
        Write-Host "Cannot reach Docker - is Docker Desktop running?" -ForegroundColor Red
        exit 1
    }
    if ($dockerOs -ne 'linux') {
        Write-Host "Docker is in '$dockerOs' containers mode, but AccountProcessor needs Linux containers." -ForegroundColor Red
        Write-Host "Right-click the Docker tray icon > 'Switch to Linux containers...', then run this again." -ForegroundColor Yellow
        exit 1
    }

    $branch = (git rev-parse --abbrev-ref HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $branch -eq 'HEAD') {
        Write-Host "Not on a git branch (detached HEAD?) - aborting." -ForegroundColor Red
        exit 1
    }

    Invoke-Step "Fetching latest from origin..." { git fetch origin }

    # --ff-only: never create a surprise merge commit; fails loudly if local and remote have diverged
    Invoke-Step "Pulling latest for branch '$branch'..." { git pull --ff-only origin $branch }

    Invoke-Step "Latest commit:" { git --no-pager log -1 --format="  %C(yellow)%h%C(reset) %s%n  %an, %ad (%ar)" --date=format:"%Y-%m-%d %H:%M" }

    # --build: the compose file builds from the local Dockerfile, so rebuild the image from the pulled code
    Invoke-Step "Rebuilding and starting containers..." { docker compose up -d --build }

    Write-Host "Done. Local Docker is running the latest '$branch'." -ForegroundColor Green
}
finally {
    Pop-Location
}
