[CmdletBinding()]
param(
    # The version (e.g. 5.7.0 or 6.0.0-alpha.1)
    [Parameter(Mandatory)]
    [string] $Version
)

# Returns whether the version is the latest release: a stable version at least as high as the highest published stable GitHub
# release. Only the latest release deploys the documentation and becomes the latest GitHub release.

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    return $false
}

$latestVersion = & (Join-Path $PSScriptRoot "get-latest-stable-version.ps1")

return $null -eq $latestVersion -or [version] $Version -ge $latestVersion
