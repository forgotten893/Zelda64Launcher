# Regenerates the SPIR-V (.spv) files embedded in Zelda64.Platform from the GLSL sources next to this script.
# The .spv files are committed, so building the project needs no shader compiler; run this after editing a .glsl.
# Usage: pwsh src\Zelda64.Platform\Shaders\compile.ps1 [-Glslc <path to glslc>]
param([string]$Glslc = "")

$ErrorActionPreference = "Stop"
if (-not $Glslc) {
    $candidates = @()
    if ($env:VULKAN_SDK) { $candidates += (Join-Path $env:VULKAN_SDK "Bin\glslc.exe"), (Join-Path $env:VULKAN_SDK "bin/glslc") }
    $candidates += "C:\VulkanSDK\1.4.341.1\Bin\glslc.exe"
    $Glslc = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $Glslc) { $Glslc = (Get-Command glslc -ErrorAction SilentlyContinue).Source }
}
if (-not $Glslc) { throw "glslc not found: install the Vulkan SDK or pass -Glslc" }

Get-ChildItem -Path $PSScriptRoot -Filter *.glsl | ForEach-Object {
    # name.stage.glsl -> name.stage.spv (stage = vert / frag / comp ...)
    $stage = [IO.Path]::GetExtension([IO.Path]::GetFileNameWithoutExtension($_.Name)).TrimStart('.')
    $out = Join-Path $PSScriptRoot (([IO.Path]::GetFileNameWithoutExtension($_.Name)) + ".spv")
    & $Glslc "-fshader-stage=$stage" --target-env=vulkan1.3 -O -o $out $_.FullName
    if ($LASTEXITCODE -ne 0) { throw "glslc failed on $($_.Name)" }
    Write-Host "$($_.Name) -> $([IO.Path]::GetFileName($out))"
}
