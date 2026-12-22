[CmdletBinding()]
param(
    # The number of the pull request
    [Parameter(Mandatory)]
    [int] $PullRequest,

    # The head commit of the pull request that was inspected
    [Parameter(Mandatory)]
    [string] $Commit,

    # The Markdown report of inspect.ps1. If the file doesn't exist, the inspection is reported as not completed.
    [Parameter(Mandatory)]
    [string] $InspectionReportPath,

    # The Markdown report of line-length.ps1. The file doesn't exist if there are no long lines.
    [Parameter(Mandatory)]
    [string] $LineLengthReportPath
)

# Creates or updates the pull request comment with the result of the inspect job. Runs in GitHub Actions only and needs GH_TOKEN,
# with write access to the pull requests.

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repository = $env:GITHUB_REPOSITORY
$runUrl = "$env:GITHUB_SERVER_URL/$repository/actions/runs/$env:GITHUB_RUN_ID"
$marker = "<!-- silverback-inspection -->"

# Of each of the two reports, to keep the comment readable and below GitHub's limit of 65536 characters
$maxReportLines = 60
$maxReportLength = 30000

function Invoke-GitHubApi {
    $output = & gh api @args
    if ($LASTEXITCODE -ne 0) {
        throw "Command failed: gh api $($args -join ' ')"
    }

    return $output
}

function Read-Report {
    param([string] $Path)

    $lines = (Get-Content -LiteralPath $Path -Raw).Trim() -split "\r?\n"
    $report = [Text.StringBuilder]::new()
    $count = 0
    foreach ($line in $lines) {
        if ($count -eq $maxReportLines -or $report.Length + $line.Length -gt $maxReportLength) {
            $report.Append("`nThe list is truncated: see the [full list]($runUrl).") | Out-Null
            break
        }

        $report.Append("$line`n") | Out-Null
        $count++
    }

    return $report.ToString().Trim()
}

# The run of an earlier push can finish after the one of the latest push
$currentHead = Invoke-GitHubApi "repos/$repository/pulls/$PullRequest" --jq .head.sha
if ($currentHead -ne $Commit) {
    Write-Host "Not commenting: the pull request moved from $Commit to $currentHead."
    exit 0
}

$sections = @(
    $marker

    if (Test-Path -LiteralPath $InspectionReportPath) {
        Read-Report $InspectionReportPath
    }
    else {
        "## Inspection`n`n:warning: The inspection didn't complete: see the [workflow run]($runUrl)."
    }

    if (Test-Path -LiteralPath $LineLengthReportPath) {
        "<details>`n<summary>Long lines (guideline, not blocking)</summary>`n`n$(Read-Report $LineLengthReportPath)`n`n</details>"
    }

    "Results for commit $Commit."
)

$commentId = Invoke-GitHubApi --paginate "repos/$repository/issues/$PullRequest/comments?per_page=100" `
    --jq ".[] | select(.user.login == `"github-actions[bot]`" and (.body | startswith(`"$marker`"))) | .id" |
    Select-Object -First 1

$bodyPath = Join-Path $env:RUNNER_TEMP "inspection-comment.md"
Set-Content -LiteralPath $bodyPath -Value ($sections -join "`n`n")

if ($commentId) {
    Invoke-GitHubApi --method PATCH "repos/$repository/issues/comments/$commentId" -F "body=@$bodyPath" --jq .html_url
}
else {
    Invoke-GitHubApi --method POST "repos/$repository/issues/$PullRequest/comments" -F "body=@$bodyPath" --jq .html_url
}
