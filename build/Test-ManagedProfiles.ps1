param(
    [string]$CopperSharpRoot = '',
    [string]$ArtifactRoot = ''
)

# Compile the managed handler inputs of every documented handler profile, so a
# compile break in a conditional profile (SFS2, CSUN, grouped, pool, strict)
# fails CI without a 68k compiler run or a Kickstart ROM.
$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (!$ArtifactRoot) { $ArtifactRoot = Join-Path $repository 'artifacts/managed-profiles' }
$profiles = [ordered]@{
    'sfs' = @{}
    'sfs-strict' = @{ StrictWrites = $true }
    'sfs-csun' = @{ LegacyCsUn = $true }
    'sfs-grouped' = @{ GroupedSfsTrst = $true }
    'sfs-pool' = @{ SharedSfsPool = $true }
    'sfs-autotrim' = @{ AutoTrim = $true }
    'sfs2' = @{ Sfs2 = $true }
    'sfs2-grouped' = @{ Sfs2 = $true; OwnedSfs2 = $false; GroupedSfs2Trst = $true }
    'sfs2-csun' = @{ Sfs2 = $true; Sfs2CsunWrites = $true }
    'ffs' = @{ Ffs = $true }
}
$failed = @()
foreach ($name in $profiles.Keys) {
    $options = $profiles[$name]
    $options.ManagedOnly = $true
    $options.ArtifactRoot = Join-Path $ArtifactRoot $name
    if ($CopperSharpRoot) { $options.CopperSharpRoot = $CopperSharpRoot }
    Write-Output "Profile $name"
    try { & (Join-Path $PSScriptRoot 'Build-Handler.ps1') @options }
    catch { Write-Output "Profile $name failed: $_"; $failed += $name }
}
if ($failed.Count -ne 0) { throw ('Managed handler profiles failed: ' + ($failed -join ', ')) }
Write-Output "All $($profiles.Count) managed handler profiles compiled."
