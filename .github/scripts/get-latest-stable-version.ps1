[CmdletBinding()]
param()

# Returns the highest stable version (e.g. 5.10.1) among the published GitHub releases, or $null if there is none. Its line is
# the one whose documentation is published and whose GitHub release is "Latest", so the prereleases (e.g. v6.0.0-alpha.1) and
# the drafts are ignored. The tags aren't enough: a tag is pushed before its release is approved, and it stays when the release
# fails or is abandoned. Needs the GitHub CLI, authenticated (GH_TOKEN in the workflows).

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repository = if ($env:GITHUB_REPOSITORY) { $env:GITHUB_REPOSITORY } else { "{owner}/{repo}" }
$tagNames = & gh api --paginate "repos/$repository/releases" --jq '.[] | select(.draft == false and .prerelease == false) | .tag_name'
if ($LASTEXITCODE -ne 0) {
    throw "Could not list the GitHub releases."
}

$versions = @(
    foreach ($tagName in $tagNames) {
        if ($tagName -match '^v(\d+\.\d+\.\d+)$') {
            [version] $Matches[1]
        }
    }
)

if ($versions.Count -eq 0) {
    return $null
}

return $versions | Sort-Object -Descending | Select-Object -First 1
