param(
    [Parameter(Mandatory)][string]$SourceModels,
    [string]$ProjectRoot = $PSScriptRoot
)
$ErrorActionPreference = 'Stop'
$source = (Resolve-Path -LiteralPath $SourceModels).Path
$project = (Resolve-Path -LiteralPath $ProjectRoot).Path
if (!(Test-Path -LiteralPath (Join-Path $project 'app/DataEnhance.csproj') -PathType Leaf)) {
    throw "DataEnhance checkout not found: $project"
}

$sam21 = @('vision_encoder.onnx', 'vision_encoder.onnx_data',
           'prompt_encoder_mask_decoder.onnx', 'prompt_encoder_mask_decoder.onnx_data')
$packages = [ordered]@{
    'SAM2.1-Tiny'  = @{ Destination = 'build/PointPromptModels/SAM2.1-Tiny'; Required = $sam21 }
    'SAM2.1-Small' = @{ Destination = 'build/PointPromptModels/SAM2.1-Small'; Required = $sam21 }
    'SlimSAM'      = @{ Destination = 'build/SlimSAM'; Required = @() }
}

# Validate the entire source before writing. SlimSAM accepts either model variant for each component.
foreach ($name in $packages.Keys) {
    $folder = Join-Path $source $name
    $required = @($packages[$name].Required) + @('LICENSE.txt', 'NOTICE.txt')
    if ($name -eq 'SlimSAM') {
        foreach ($component in 'vision_encoder', 'prompt_encoder_mask_decoder') {
            $quantized = "${component}_quantized.onnx"
            $required += if (Test-Path -LiteralPath (Join-Path $folder $quantized) -PathType Leaf) {
                $quantized
            } else { "$component.onnx" }
        }
    }
    foreach ($file in $required) {
        $path = Join-Path $folder $file
        $item = Get-Item -LiteralPath $path -ErrorAction SilentlyContinue
        if (!$item -or $item.PSIsContainer -or $item.Length -eq 0) {
            throw "Model file missing or empty: $path"
        }
    }
}

foreach ($name in $packages.Keys) {
    $folder = Join-Path $source $name
    $destination = Join-Path $project $packages[$name].Destination
    $null = New-Item -ItemType Directory -Path $destination -Force
    $files = Get-ChildItem -LiteralPath $folder -File | Where-Object Extension -in '.onnx', '.onnx_data', '.txt'
    foreach ($file in $files) {
        $output = Join-Path $destination $file.Name
        if (![string]::Equals($file.FullName, $output, [StringComparison]::OrdinalIgnoreCase)) {
            Copy-Item -LiteralPath $file.FullName -Destination $output -Force
        }
    }
    Write-Host "Staged $name : $destination"
}
