<#
.SYNOPSIS
  Docker Dashboard release script - build, pack, and publish to GitHub Releases
.EXAMPLE
  .\scripts\release.ps1
  .\scripts\release.ps1 -Notes "fix: xxx"
  .\scripts\release.ps1 -DryRun
#>
param(
    [string]$Notes = "",
    [switch]$DryRun
)

$ErrorActionPreference = "Continue"

function Write-Step([string]$msg) {
    Write-Host ""
    Write-Host ">> $msg" -ForegroundColor Cyan
}
function Write-Ok([string]$msg)   { Write-Host "   OK  $msg" -ForegroundColor Green }
function Write-Fail([string]$msg) { Write-Host "   ERR $msg" -ForegroundColor Red; exit 1 }
function Write-Info([string]$msg) { Write-Host "   ... $msg" -ForegroundColor Gray }

# --- root dir ---
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

$csproj = "src\DockerDashboard\DockerDashboard.csproj"
if (-not (Test-Path $csproj)) {
    Write-Fail "Cannot find $csproj"
}

# --- read version ---
Write-Step "Read version from csproj"
[xml]$proj = Get-Content $csproj -Encoding UTF8
$version = $proj.Project.PropertyGroup.Version
if (-not $version) {
    Write-Fail "No <Version> found in csproj"
}
$tag = "v$version"
Write-Ok "Version: $version  Tag: $tag"

# --- check tools ---
Write-Step "Check required tools"
$tools = if ($DryRun) { @("vpk", "dotnet") } else { @("git", "gh", "vpk", "dotnet") }
foreach ($tool in $tools) {
    $found = Get-Command $tool -ErrorAction SilentlyContinue
    if (-not $found) {
        Write-Fail "$tool not found in PATH (restart PowerShell if just installed)"
    }
    Write-Ok "$tool found"
}

# --- release guards (skipped in DryRun: a dry run only builds locally and must not touch git, GitHub or the csproj) ---
if (-not $DryRun) {
    # The tag is created at HEAD, so HEAD must be exactly the reviewed origin/main with nothing uncommitted
    Write-Step "Check branch and working tree"
    $branch = (git rev-parse --abbrev-ref HEAD).Trim()
    if ($branch -ne "main") {
        Write-Fail "Must release from main (current: $branch)"
    }
    if (git status --porcelain) {
        Write-Fail "Working tree is not clean; commit or stash first"
    }
    git fetch origin main --quiet
    if ($LASTEXITCODE -ne 0) {
        Write-Fail "git fetch origin main failed"
    }
    $headSha = (git rev-parse HEAD).Trim()
    if ($headSha -ne (git rev-parse origin/main).Trim()) {
        Write-Fail "HEAD is not origin/main; pull or push first"
    }
    Write-Ok "main at $headSha, clean"

    # --- gh auth ---
    Write-Step "Check GitHub auth"
    $null = & gh auth status 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Info "Not logged in, running gh auth login..."
        gh auth login
        if ($LASTEXITCODE -ne 0) {
            Write-Fail "GitHub login failed"
        }
    }
    Write-Ok "GitHub authenticated"

    # --- check tag ---
    Write-Step "Check if release tag exists"
    $null = & gh release view $tag 2>&1
    if ($LASTEXITCODE -eq 0) {
        Write-Fail "Release $tag already exists; bump <Version> in $csproj, commit and push to main first"
    }
    Write-Ok "Tag $tag does not exist yet - ready to create"
}

# --- clean old artifacts ---
Write-Step "Clean old publish / Releases folders"
if (Test-Path "publish")  { Remove-Item -Recurse -Force "publish" }
if (Test-Path "Releases") { Remove-Item -Recurse -Force "Releases" }
Write-Ok "Cleaned"

# --- dotnet publish ---
Write-Step "dotnet publish (Release, win-x64)"
dotnet publish src/DockerDashboard -c Release -r win-x64 --self-contained false -p:PublishReadyToRun=true -o publish/
if ($LASTEXITCODE -ne 0) {
    Write-Fail "dotnet publish failed"
}
dotnet publish src/DockerDashboard.Cli -c Release -r win-x64 --self-contained false -o publish/
if ($LASTEXITCODE -ne 0) {
    Write-Fail "dotnet publish (CLI) failed"
}
Write-Ok "Publish done"

# --- vpk pack ---
Write-Step "vpk pack (version $version)"
$vpkArgs = @(
    "pack",
    "--packId",      "DockerDashboard",
    "--packVersion", $version,
    "--packDir",     "publish/",
    "--mainExe",     "DockerDashboard.exe",
    "--channel",     "win"
)
& vpk @vpkArgs
if ($LASTEXITCODE -ne 0) {
    Write-Fail "vpk pack failed"
}
Write-Ok "Pack done"

# --- list output ---
Write-Step "Output files in Releases/"
Get-ChildItem "Releases/" | ForEach-Object {
    $sizeMb = [math]::Round($_.Length / 1MB, 1)
    Write-Info "$($_.Name)  ($sizeMb MB)"
}

# --- dry run exit ---
if ($DryRun) {
    Write-Host ""
    Write-Host "   [DryRun] Skipping GitHub upload" -ForegroundColor Yellow
    exit 0
}

# --- release notes ---
if (-not $Notes) {
    Write-Host ""
    Write-Host "   Enter Release Notes (Enter to use default):" -ForegroundColor Cyan
    $Notes = Read-Host "   Notes"
    if (-not $Notes) {
        $Notes = "Version $version"
    }
}

# --- create release ---
Write-Step "Create GitHub Release $tag"
$files = Get-ChildItem "Releases/" | Select-Object -ExpandProperty FullName
& gh release create $tag @files --target $headSha --title $tag --notes $Notes
if ($LASTEXITCODE -ne 0) {
    Write-Fail "gh release create failed"
}
Write-Ok "Release created successfully"

Write-Host ""
Write-Host "   Done! Version: $tag" -ForegroundColor Green
Write-Host ""
gh release view $tag --web
