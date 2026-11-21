param(
    [string]$SourceDir = "C:\zanburak\local-video-processor\publish",
    [string]$DistDir = "C:\zanburak\local-video-processor\dist",
    [string]$ZipName = "ZanburakVideoProcessor-v1.0.0-Portable.zip"
)

Add-Type -AssemblyName System.IO.Compression.FileSystem

if (!(Test-Path $DistDir)) {
    New-Item -ItemType Directory -Path $DistDir -Force | Out-Null
}

$destZip = Join-Path $DistDir $ZipName
if (Test-Path $destZip) {
    Remove-Item $destZip -Force
}

Write-Host "Creating zip archive from: $SourceDir"
[System.IO.Compression.ZipFile]::CreateFromDirectory($SourceDir, $destZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

$sizeMb = [Math]::Round(((Get-Item $destZip).Length / 1MB), 2)
Write-Host "Success! Portable archive created: $destZip ($sizeMb MB)"
