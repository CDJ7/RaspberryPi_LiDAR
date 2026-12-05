<#
.SYNOPSIS
    Builds the Canvas submission zip:  .\make-zip.ps1  ->  LidarAgv.zip  (Windows twin of make-zip.sh)

.DESCRIPTION
    Layout inside the zip (course requirement: one folder per program):
      LidarAgv\LidarPi\   the Raspberry Pi program        LidarAgv\LidarPC\   the Windows GUI
      LidarAgv\LidarAgv.sln, Directory.Build.props, README.md, WIRING.md, REQUIREMENTS_MAP.md,
      deploy.ps1, deploy.sh, make-zip.ps1, make-zip.sh, .gitignore
    Left out on purpose: build output (bin\, obj\ - restored and rebuilt from the .csproj files),
    per-user IDE state (.vs\, *.user), the simulator's config with a password hash (LidarPi\data\),
    and the development-only parts (tools\linux-viewer, CLAUDE.md, docs\, .vscode\).

.NOTES
    If PowerShell refuses to run scripts:  powershell -ExecutionPolicy Bypass -File .\make-zip.ps1
#>
$ErrorActionPreference = "Stop"
Set-Location -Path $PSScriptRoot

$zip = Join-Path $PSScriptRoot "LidarAgv.zip"

# Build first: a submission that does not compile is worse than a late one.
Write-Host "==> Checking that the solution builds"
dotnet build LidarAgv.sln --nologo -v quiet -warnaserror
if ($LASTEXITCODE -ne 0) { throw "The solution does not build - fix it before submitting." }

$stage = Join-Path ([System.IO.Path]::GetTempPath()) ("LidarAgv-zip-" + [guid]::NewGuid())
$root = Join-Path $stage "LidarAgv"
New-Item -ItemType Directory -Path $root | Out-Null
try {
    Write-Host "==> Collecting files"
    $items = "LidarPi", "LidarPC", "LidarAgv.sln", "Directory.Build.props", "README.md", "WIRING.md",
             "REQUIREMENTS_MAP.md", "deploy.ps1", "deploy.sh", "make-zip.ps1", "make-zip.sh", ".gitignore"
    foreach ($item in $items) { Copy-Item -Path $item -Destination $root -Recurse }

    # Remove build output and per-user state from the copy (never from the real project).
    Get-ChildItem -Path $root -Recurse -Directory -Force |
        Where-Object { $_.Name -in "bin", "obj", ".vs", "data", "__pycache__" } |
        Sort-Object { $_.FullName.Length } -Descending |
        ForEach-Object { if (Test-Path $_.FullName) { Remove-Item $_.FullName -Recurse -Force } }
    Get-ChildItem -Path $root -Recurse -File -Force -Include "*.user", "*.suo", "*.rsuser" |
        Remove-Item -Force

    if (Test-Path $zip) { Remove-Item $zip }
    Compress-Archive -Path $root -DestinationPath $zip
    $count = (Get-ChildItem -Path $root -Recurse -File -Force).Count
    Write-Host ("==> LidarAgv.zip: {0} files, {1:N1} MB" -f $count, ((Get-Item $zip).Length / 1MB))
}
finally {
    Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
}
