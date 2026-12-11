param(
    [string]$OpenCvRoot,
    [ValidatePattern('^[0-9]+$')][string]$OpenCvVersion,
    [ValidatePattern('^vc[0-9]+$')][string]$OpenCvToolset,
    [string]$HalconRoot,
    [ValidateSet('Both','Debug','Release')][string]$Configuration = 'Both',
    [switch]$CheckOnly
)
$ErrorActionPreference = 'Stop'
$configPath = Join-Path $PSScriptRoot 'build.local.props'
$config = [xml]'<Project />'
if (Test-Path -LiteralPath $configPath) {
    $config.Load($configPath)
}

# Read the unconditional local settings used by the standard SDK layout.
function Find-Setting([string]$name) {
    $config.SelectSingleNode("(/*[local-name()='Project']/*[local-name()='PropertyGroup' and not(@Condition)]/*[local-name()='$name' and not(@Condition)])[last()]")
}

if (!$OpenCvRoot) { $OpenCvRoot = (Find-Setting 'OpenCvRoot').InnerText }
if (!$OpenCvRoot) { $OpenCvRoot = $env:OPENCV_ROOT }
if (!$OpenCvRoot) {
    throw 'OpenCV SDK path is missing. Run .\setup-opencv.ps1 -OpenCvRoot "<path to the OpenCV C++ SDK>".'
}
if (!$OpenCvVersion) {
    $savedVersion = (Find-Setting 'OpenCvVersion').InnerText
    $OpenCvVersion = if ($savedVersion) { $savedVersion } else { '4120' }
}
if (!$OpenCvToolset) {
    $savedToolset = (Find-Setting 'OpenCvToolset').InnerText
    $OpenCvToolset = if ($savedToolset) { $savedToolset } else { 'vc16' }
}

# Accept either the SDK root or the directory above a stock OpenCV build folder.
$header = 'include\opencv2\opencv.hpp'
if (!(Test-Path -LiteralPath (Join-Path $OpenCvRoot $header) -PathType Leaf)) {
    $nested = Join-Path $OpenCvRoot 'build'
    if (Test-Path -LiteralPath (Join-Path $nested $header) -PathType Leaf) { $OpenCvRoot = $nested }
}
if (Test-Path -LiteralPath $OpenCvRoot -PathType Container) {
    $OpenCvRoot = (Resolve-Path -LiteralPath $OpenCvRoot).Path
}
$expected = @((Join-Path $OpenCvRoot $header))
$libraryRoot = Join-Path $OpenCvRoot "x64\$OpenCvToolset"
$configurations = if ($Configuration -eq 'Both') { 'Debug', 'Release' } else { $Configuration }
foreach ($selected in $configurations) {
    $suffix = if ($selected -eq 'Debug') { 'd' } else { '' }
    $base = "opencv_world$OpenCvVersion$suffix"
    $expected += Join-Path $libraryRoot "lib\$base.lib"
    $expected += Join-Path $libraryRoot "bin\$base.dll"
}
$missing = @($expected | Where-Object { !(Test-Path -LiteralPath $_ -PathType Leaf) })
if ($missing.Count) {
    throw ("OpenCV SDK check failed for $Configuration (x64). Missing files:" +
           [Environment]::NewLine + ($missing -join [Environment]::NewLine))
}
Write-Host "OpenCV SDK check passed for $Configuration (x64): $OpenCvRoot"
if ($CheckOnly) { return }

# Validate before saving and preserve other local options, including HALCON.
function Set-Setting([string]$name, [string]$value) {
    $node = Find-Setting $name
    if (!$node) {
        $group = $config.SelectSingleNode("/*[local-name()='Project']/*[local-name()='PropertyGroup' and not(@Condition)][last()]")
        if (!$group) {
            $group = $config.DocumentElement.AppendChild($config.CreateElement('PropertyGroup', $config.DocumentElement.NamespaceURI))
        }
        $node = $group.AppendChild($config.CreateElement($name, $group.NamespaceURI))
    }
    $node.InnerText = $value
}

Set-Setting 'OpenCvRoot' $OpenCvRoot
Set-Setting 'OpenCvVersion' $OpenCvVersion
Set-Setting 'OpenCvToolset' $OpenCvToolset
if ($PSBoundParameters.ContainsKey('HalconRoot')) { Set-Setting 'HalconRoot' $HalconRoot }
$config.Save($configPath)
Write-Host "Configured: $configPath"
