#!/usr/bin/env pwsh
# Checks that RedStar's framework packages are aligned as one set (see ../SKILL.md):
#   - every Microsoft.Extensions.* package (other than Microsoft.Extensions.AI*) has one version across projects;
#   - Microsoft.Agents.AI* share one MAF release (major.minor.patch, ignoring a prerelease suffix);
#   - Microsoft.Extensions.AI* and Microsoft.Extensions.* are at least what the restored MAF packages depend on;
#   - A2A.AspNetCore is exactly the A2A version Microsoft.Agents.AI.A2A depends on.
# Reads the .csproj files under src/ and the restored packages' .nuspec files in the NuGet cache, so run a
# restore first for the dependency checks. Exits 1 when a rule is broken. PowerShell 7+.
[CmdletBinding()]
param(
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../../../..')).Path,
    [string]$TargetFramework = 'net10.0'
)

$ErrorActionPreference = 'Stop'
$failures = [System.Collections.Generic.List[string]]::new()
$cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget/packages' }

function Get-SemVer([string]$text) { [System.Management.Automation.SemanticVersion]::Parse($text) }

# --- Direct references in every project ---------------------------------------------------------------------
$refs = foreach ($proj in Get-ChildItem (Join-Path $RepoRoot 'src') -Filter *.csproj -Recurse | Where-Object FullName -NotMatch '[\\/](bin|obj)[\\/]') {
    $xml = [xml](Get-Content -Raw $proj.FullName)
    foreach ($ref in $xml.SelectNodes('//PackageReference[@Include and @Version]')) {
        [pscustomobject]@{ Project = $proj.BaseName; Package = $ref.Include; Version = $ref.Version }
    }
}

$isMaf = { $_.Package -like 'Microsoft.Agents.AI*' }
$isMeai = { $_.Package -like 'Microsoft.Extensions.AI*' }
$isMex = { $_.Package -like 'Microsoft.Extensions.*' -and $_.Package -notlike 'Microsoft.Extensions.AI*' }
$set = $refs | Where-Object { (& $isMaf) -or (& $isMeai) -or (& $isMex) -or $_.Package -in 'A2A.AspNetCore', 'System.Text.Json' }

Write-Host 'Framework package set:'
$set | Sort-Object Package, Project | Format-Table Package, Version, Project -AutoSize | Out-String | Write-Host

# --- One version per group ----------------------------------------------------------------------------------
$mex = @($set | Where-Object $isMex | Select-Object -ExpandProperty Version -Unique)
if ($mex.Count -gt 1) {
    $failures.Add("Microsoft.Extensions.* packages use several versions ($($mex -join ', ')); use one everywhere (NU1605 otherwise).")
}

$meai = @($set | Where-Object $isMeai | Select-Object -ExpandProperty Version -Unique)
if ($meai.Count -gt 1) {
    $failures.Add("Microsoft.Extensions.AI* packages use several versions ($($meai -join ', ')).")
}

$mafReleases = @($set | Where-Object $isMaf | ForEach-Object { $v = Get-SemVer $_.Version; "$($v.Major).$($v.Minor).$($v.Patch)" } | Select-Object -Unique)
if ($mafReleases.Count -gt 1) {
    $failures.Add("Microsoft.Agents.AI* packages span several MAF releases ($($mafReleases -join ', ')).")
}

# --- Against the restored MAF packages' own dependencies ----------------------------------------------------
function Get-Dependencies([string]$package, [string]$version) {
    $nuspec = Get-ChildItem (Join-Path $cache "$($package.ToLowerInvariant())/$($version.ToLowerInvariant())") -Filter *.nuspec -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if (-not $nuspec) { return $null }
    $xml = [xml](Get-Content -Raw $nuspec.FullName)
    $ns = @{ n = $xml.DocumentElement.NamespaceURI }
    $group = Select-Xml -Xml $xml -Namespace $ns -XPath "//n:group[@targetFramework='$TargetFramework']"
    if (-not $group) { $group = Select-Xml -Xml $xml -Namespace $ns -XPath '//n:group[1]' }
    foreach ($dep in $group.Node.ChildNodes | Where-Object LocalName -EQ 'dependency') {
        [pscustomobject]@{ Package = $dep.id; Version = ($dep.version -replace '[\[\]\(\)]', '').Split(',')[0] }
    }
}

foreach ($maf in $set | Where-Object $isMaf | Sort-Object Package -Unique) {
    $deps = Get-Dependencies $maf.Package $maf.Version
    if ($null -eq $deps) {
        Write-Warning "$($maf.Package) $($maf.Version) is not in the NuGet cache ($cache); run 'dotnet restore' to check its dependencies."
        continue
    }

    Write-Host "$($maf.Package) $($maf.Version) depends on:"
    foreach ($dep in $deps | Where-Object { $_.Package -like 'Microsoft.Extensions.*' -or $_.Package -eq 'A2A' }) {
        Write-Host "  $($dep.Package) >= $($dep.Version)"
        $ours = $set | Where-Object Package -EQ $dep.Package | Select-Object -First 1
        if ($dep.Package -eq 'A2A') {
            $sdk = $set | Where-Object Package -EQ 'A2A.AspNetCore' | Select-Object -First 1
            if ($sdk -and $sdk.Version -ne $dep.Version) {
                $failures.Add("A2A.AspNetCore is $($sdk.Version) but $($maf.Package) $($maf.Version) uses A2A $($dep.Version); they must match.")
            }
        }
        elseif ($ours -and (Get-SemVer $ours.Version) -lt (Get-SemVer $dep.Version)) {
            $failures.Add("$($dep.Package) is $($ours.Version) but $($maf.Package) needs >= $($dep.Version).")
        }
    }
}

# --- Result -------------------------------------------------------------------------------------------------
if ($failures.Count -gt 0) {
    Write-Host ''
    Write-Host 'FAILED:' -ForegroundColor Red
    $failures | ForEach-Object { Write-Host "  - $_" -ForegroundColor Red }
    exit 1
}

Write-Host ''
Write-Host 'OK: the framework package set is aligned.' -ForegroundColor Green
exit 0
