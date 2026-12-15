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
$tools = @("gh", "vpk", "dotnet")
foreach ($tool in $tools) {
    $found = Get-Command $tool -ErrorAction SilentlyContinue
    if (-not $found) {
        Write-Fail "$tool not found in PATH (restart PowerShell if just installed)"
    }
    Write-Ok "$tool found"
}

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
$tagExists = ($LASTEXITCODE -eq 0)
if ($tagExists) {
    Write-Host ""
    Write-Host "   WARN: Release $tag already exists on GitHub" -ForegroundColor Yellow
    Write-Host "   Enter a new version number (e.g. 1.0.1):" -ForegroundColor Cyan
    $newVersion = Read-Host "   New version"
    if (-not $newVersion) {
        Write-Fail "Aborted: no version entered"
    }

    # update csproj
    $csprojContent = Get-Content $csproj -Raw -Encoding UTF8
    $csprojContent = $csprojContent -replace "<Version>$([regex]::Escape($version))</Version>", "<Version>$newVersion</Version>"
    Set-Content $csproj -Value $csprojContent -Encoding UTF8 -NoNewline
    Write-Ok "csproj updated: $version -> $newVersion"

    $version = $newVersion
    $tag = "v$version"
    Write-Ok "New tag: $tag"
} else {
    Write-Ok "Tag $tag does not exist yet - ready to create"
}

# --- clean old artifacts ---
Write-Step "Clean old publish / Releases folders"
if (Test-Path "publish")  { Remove-Item -Recurse -Force "publish" }
if (Test-Path "Releases") { Remove-Item -Recurse -Force "Releases" }
Write-Ok "Cleaned"

# --- dotnet publish ---
Write-Step "dotnet publish (Release, win-x64)"
dotnet publish src/DockerDashboard -c Release -r win-x64 --self-contained false -o publish/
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
& gh release create $tag @files --title $tag --notes $Notes
if ($LASTEXITCODE -ne 0) {
    Write-Fail "gh release create failed"
}
Write-Ok "Release created successfully"

Write-Host ""
Write-Host "   Done! Version: $tag" -ForegroundColor Green
Write-Host ""
gh release view $tag --web
