# Helpers shared by the scripts in this folder: the repository paths, the changes since a base and the copies of the source tree

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$script:RepositoryPath = (Resolve-Path (Join-Path $PSScriptRoot ".." "..")).Path

function Get-RepositoryPath {
    return $script:RepositoryPath
}

function Invoke-Native {
    # A simple function, without a param block: an advanced one would bind arguments like -o or -v to its common parameters.
    # The first argument is the command, the others are passed to it. The output streams to the pipeline as it comes.
    $command = $args[0]
    $arguments = @($args | Select-Object -Skip 1)
    & $command @arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Command failed with exit code ${LASTEXITCODE}: $command $($arguments -join ' ')"
    }
}

function Invoke-Git {
    # Runs git in the repository, whatever the current folder. diff.interHunkContext would merge close hunks and report the unchanged
    # lines between them as changed.
    Invoke-Native git -C $script:RepositoryPath -c core.quotePath=false -c diff.interHunkContext=0 @args
}

function Get-DefaultBase {
    # The release line the current branch was cut from: the origin/main or origin/release/<major>.x branch with the closest
    # merge base
    $candidates = @(Invoke-Git for-each-ref --format="%(refname:short)" refs/remotes/origin/main "refs/remotes/origin/release/*")
    if ($candidates.Count -eq 0) {
        throw "Neither origin/main nor an origin/release/* branch was found: pass the base explicitly."
    }

    $closest = $null
    $closestDistance = [int]::MaxValue
    foreach ($candidate in $candidates) {
        $mergeBase = & git -C $script:RepositoryPath merge-base HEAD $candidate
        if ($LASTEXITCODE -ne 0) {
            continue
        }

        $distance = [int](Invoke-Git rev-list --count "$mergeBase..HEAD")
        if ($distance -lt $closestDistance) {
            $closest = $candidate
            $closestDistance = $distance
        }
    }

    if ($null -eq $closest) {
        throw "HEAD has no merge base with $($candidates -join ', '): pass the base explicitly."
    }

    return $closest
}

function Get-MergeBase {
    param([string] $Base)

    if ([string]::IsNullOrWhiteSpace($Base)) {
        $Base = Get-DefaultBase
    }

    return (Invoke-Git merge-base HEAD $Base | Out-String).Trim()
}

function Get-ChangedFile {
    # Returns the repository-relative paths (with forward slashes) of the files that exist in the working tree and changed since the
    # merge base of HEAD and $Base: added, modified (even if only lines were deleted), renamed or untracked
    param(
        [string] $Base,
        [string[]] $Pathspec = @("*")
    )

    $mergeBase = Get-MergeBase $Base
    $changed = @(Invoke-Git diff --name-only --no-ext-diff --diff-filter=d $mergeBase -- @Pathspec) +
        @(Invoke-Git ls-files --others --exclude-standard -- @Pathspec)

    return @($changed | Where-Object { $_ } | Sort-Object -Unique)
}

function Get-ChangedLine {
    # Returns the lines added or modified in the working tree (staged or not, untracked files included) since the merge base of
    # HEAD and $Base, as a dictionary of the repository-relative paths (with forward slashes) and the sets of their line numbers.
    # A file deleted or only renamed has no changed lines.
    param(
        [string] $Base,
        [string[]] $Pathspec = @("*")
    )

    $mergeBase = Get-MergeBase $Base
    $changes = [Collections.Generic.Dictionary[string, Collections.Generic.HashSet[int]]]::new([StringComparer]::Ordinal)

    # The prefixes are explicit, since the user's diff.noprefix or diff.mnemonicPrefix would change them. Git ends the file name with
    # a tab when it contains a space. A name that Git quotes (e.g. with a double quote or a control character) isn't supported.
    $lines = $null
    $diffArguments = @("--no-color", "--no-ext-diff", "--src-prefix=a/", "--dst-prefix=b/", "-U0", "--diff-filter=d")
    foreach ($line in Invoke-Git diff @diffArguments $mergeBase -- @Pathspec) {
        if ($line -match '^\+\+\+ b/(.+?)\t?$') {
            $lines = [Collections.Generic.HashSet[int]]::new()
            $changes[$Matches[1]] = $lines
        }
        elseif ($line -match '^@@ -\S+ \+(\d+)(?:,(\d+))? @@') {
            $start = [int]$Matches[1]
            $count = if ($Matches[2]) { [int]$Matches[2] } else { 1 }
            # A hunk that only deletes lines has a count of 0
            if ($count -gt 0) {
                $lines.UnionWith([int[]]($start..($start + $count - 1)))
            }
        }
    }

    foreach ($untrackedPath in Invoke-Git ls-files --others --exclude-standard -- @Pathspec) {
        $lineCount = [Math]::Max(@(Get-Content -LiteralPath (Join-Path $script:RepositoryPath $untrackedPath)).Count, 1)
        $changes[$untrackedPath] = [Collections.Generic.HashSet[int]]::new([int[]](1..$lineCount))
    }

    foreach ($emptyPath in @($changes.Keys | Where-Object { $changes[$_].Count -eq 0 })) {
        $changes.Remove($emptyPath) | Out-Null
    }

    return $changes
}

function Get-WorkingTreeSnapshot {
    # Writes the working tree, untracked files included (except the ignored ones), as a Git tree without touching the index, and
    # returns its id
    $indexPath = [IO.Path]::GetTempFileName()
    $previousIndex = $env:GIT_INDEX_FILE
    try {
        $env:GIT_INDEX_FILE = $indexPath
        Invoke-Git read-tree HEAD | Out-Null
        Invoke-Git add --all | Out-Null
        return (Invoke-Git write-tree | Out-String).Trim()
    }
    finally {
        $env:GIT_INDEX_FILE = $previousIndex
        Remove-Item -LiteralPath $indexPath -Force -ErrorAction SilentlyContinue
    }
}

function Expand-SourceTree {
    # Extracts the main solution's sources of a commit or tree into an empty folder. The website, the graphics, the samples and the
    # extended solution are left out.
    param(
        [string] $TreeIsh,
        [string] $Destination
    )

    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    $archivePath = Join-Path $Destination "source.tar"
    $excluded = @(":(exclude)site", ":(exclude)graphics", ":(exclude)samples", ":(exclude)tests/extended")
    Invoke-Git archive --format=tar --output=$archivePath $TreeIsh -- . @excluded | Out-Null

    # Relative to the destination: GNU tar (e.g. in Git Bash) would read the drive letter of a Windows path as a host name
    Push-Location $Destination
    try {
        Invoke-Native tar -xf source.tar | Out-Null
    }
    finally {
        Pop-Location
    }

    Remove-Item -LiteralPath $archivePath -Force
}

function New-ComparisonCopy {
    # Extracts the base commit and a snapshot of the working tree into the "base" and "change" subfolders of a new folder under the
    # temporary directory, and returns them
    param(
        [string] $Base,
        [string] $Name
    )

    $baseCommit = (Invoke-Git rev-parse --verify "$Base^{commit}" | Out-String).Trim()
    $snapshot = Get-WorkingTreeSnapshot
    $workPath = Join-Path ([IO.Path]::GetTempPath()) "silverback-$Name-$(Get-Date -Format 'yyyyMMdd-HHmmss')-$(Get-Random -Maximum 10000)"

    $message = "Comparing $($baseCommit.Substring(0, 9)) ($Base) with the working tree (snapshot $($snapshot.Substring(0, 9)))"
    Write-Information $message -InformationAction Continue
    Write-Information "Work folder: $workPath" -InformationAction Continue

    $copies = @(
        foreach ($copy in @(@{ Label = "base"; TreeIsh = $baseCommit }, @{ Label = "change"; TreeIsh = $snapshot })) {
            $sourcePath = Join-Path $workPath $copy.Label
            Expand-SourceTree -TreeIsh $copy.TreeIsh -Destination $sourcePath
            [pscustomobject] @{ Label = $copy.Label; Path = $sourcePath }
        }
    )

    return [pscustomobject] @{ WorkPath = $workPath; Copies = $copies }
}

function Remove-ComparisonCopy {
    # Deletes the copies (and their build output) unless they are to be kept, but keeps the logs and results
    param(
        [pscustomobject] $Comparison,
        [switch] $Keep
    )

    if ($null -eq $Comparison) {
        return
    }

    if ($Keep) {
        Write-Information "The copies are kept in $($Comparison.WorkPath)" -InformationAction Continue
        return
    }

    foreach ($copy in $Comparison.Copies) {
        Remove-Item -LiteralPath $copy.Path -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Resolve-TestProject {
    # Accepts the path of a test project's folder or file, relative to the current folder or to the repository, or the name of a
    # project in tests/, and returns the project file's path relative to the repository
    param([string] $Project)

    $candidates = @($Project, (Join-Path $script:RepositoryPath $Project), (Join-Path $script:RepositoryPath "tests" $Project))
    $path = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (-not $path) {
        throw "Test project '$Project' not found."
    }

    if (Test-Path -LiteralPath $path -PathType Container) {
        $path = Join-Path $path "$(Split-Path $path -Leaf).csproj"
    }

    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Test project '$Project' not found."
    }

    $relativePath = [IO.Path]::GetRelativePath($script:RepositoryPath, (Resolve-Path -LiteralPath $path).Path).Replace('\', '/')
    if ($relativePath.StartsWith("../") -or [IO.Path]::IsPathRooted($relativePath)) {
        # E.g. a path relative to the current folder, when that is another checkout
        throw "Test project '$Project' is outside the script's repository: $path"
    }

    return $relativePath
}

function Read-TestResult {
    # Reads the outcome of each test from the TRX reports and the hang dump logs of a test run
    param([string] $ResultsPath)

    foreach ($trxFile in Get-ChildItem -LiteralPath $ResultsPath -Filter "*.trx" -Recurse -File) {
        [xml] $trx = Get-Content -LiteralPath $trxFile.FullName -Raw
        foreach ($result in $trx.SelectNodes("//*[local-name()='UnitTestResult']")) {
            $message = $result.SelectSingleNode("*[local-name()='Output']/*[local-name()='ErrorInfo']/*[local-name()='Message']")
            [pscustomobject] @{
                Name = $result.testName
                Outcome = $result.outcome
                Message = if ($message) { ($message.InnerText -split "\r?\n")[0] } else { "" }
            }
        }
    }

    # The hang dump's log lists the tests still running, as "[elapsed] name"
    $hangingTests = Get-ChildItem -LiteralPath $ResultsPath -Filter "*_hang.log" -Recurse -File |
        Get-Content |
        ForEach-Object { $_ -replace '^\[[^\]]*\]\s*', '' } |
        Where-Object { $_ } |
        Sort-Object -Unique
    foreach ($name in $hangingTests) {
        [pscustomobject] @{ Name = $name; Outcome = "Hang"; Message = "Still running when the hang timeout elapsed" }
    }
}

function Invoke-TestRun {
    # Builds the sources and runs the tests matching the filter in them, then returns the results. The tests don't run if the build
    # fails. A run is stopped and reported as a hang when no test finishes within the hang timeout.
    param(
        [string] $SourcePath,
        [string] $Label,
        # All the tests if empty
        [string] $Filter,
        # The test project, relative to the sources. The whole solution if empty.
        [string] $Project,
        [string] $HangTimeout,
        [string] $ResultsPath,
        # The default one if empty
        [string] $Configuration,
        # Run the binaries of the previous run
        [switch] $NoBuild
    )

    $target = if ($Project) { $Project } else { "Silverback.slnx" }
    $logPath = Join-Path $ResultsPath "$Label.log"
    $runResultsPath = Join-Path $ResultsPath $Label
    New-Item -ItemType Directory -Path $runResultsPath -Force | Out-Null

    $configurationArguments = @()
    if ($Configuration) {
        $configurationArguments = @("--configuration", $Configuration)
    }

    # The SDK and the test runner are the ones of the global.json found from the current folder
    Push-Location -LiteralPath $SourcePath
    try {
        if (-not $NoBuild) {
            Write-Host "Building $Label ($target)..."
            & dotnet build $target @configurationArguments --nologo -v q *> $logPath

            if ($LASTEXITCODE -ne 0) {
                Write-Host "The $Label build failed, see $logPath" -ForegroundColor Red
                Select-String -LiteralPath $logPath -Pattern ': error ' |
                    Select-Object -First 10 |
                    ForEach-Object { Write-Host "  $($_.Line)" }

                return [pscustomobject] @{
                    Label = $Label
                    ExitCode = $LASTEXITCODE
                    Hang = $false
                    BuildFailed = $true
                    Tests = @()
                    Log = $logPath
                }
            }
        }

        $testArguments = @(
            "test",
            $(if ($Project) { "--project" } else { "--solution" }), $target,
            "--no-build",
            "--report-trx",
            "--results-directory", $runResultsPath,
            "--hangdump",
            "--hangdump-timeout", $HangTimeout,
            "--hangdump-type", "Mini"
        )
        if ($Filter) {
            $testArguments += @("--filter", $Filter)
        }

        if (-not $Project) {
            # A project without a test matching the filter returns exit code 8
            $testArguments += @("--ignore-exit-code", "8")
        }

        Write-Host "Running $Label..."
        & dotnet @testArguments @configurationArguments *>> $logPath

        return [pscustomobject] @{
            Label = $Label
            ExitCode = $LASTEXITCODE
            Hang = @(Get-ChildItem -LiteralPath $runResultsPath -Filter "*.dmp" -Recurse -File).Count -gt 0
            BuildFailed = $false
            Tests = @(Read-TestResult $runResultsPath)
            Log = $logPath
        }
    }
    finally {
        Pop-Location
    }
}

function Write-GitHubAnnotation {
    # Writes a workflow command that GitHub Actions shows as an annotation on the file. Outside GitHub Actions it does nothing.
    param(
        [ValidateSet("error", "warning", "notice")]
        [string] $Level,
        [string] $Path,
        [int] $Line,
        [string] $Title,
        [string] $Message
    )

    if ($env:GITHUB_ACTIONS -ne "true") {
        return
    }

    $escapedMessage = $Message.Replace("%", "%25").Replace("`r", "%0D").Replace("`n", "%0A")
    $escapedTitle = $Title.Replace("%", "%25").Replace(",", "%2C").Replace("::", "%3A%3A")
    # Workflow commands are read from the standard output
    Write-Output "::$Level file=$Path,line=$Line,title=${escapedTitle}::$escapedMessage"
}

function ConvertTo-MarkdownCode {
    # Formats the text as a code span for a table cell: unlike plain text, its @names, #numbers, <tags> and so on have no effect.
    # The double delimiters allow single backticks in the text, as in the name of a generic type's file.
    param([string] $Text)

    return "```` $($Text -replace '\s+', ' ' -replace '\|', '\|') ````"
}

function Write-MarkdownReport {
    # Adds the Markdown to the job summary, in GitHub Actions, and writes it to the file, if a path is specified
    param(
        [string] $Markdown,
        [string] $Path
    )

    if ($env:GITHUB_STEP_SUMMARY) {
        Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value $Markdown
    }

    if ($Path) {
        Set-Content -LiteralPath $Path -Value $Markdown
    }
}

Export-ModuleMember -Function Get-RepositoryPath, Invoke-Native, Invoke-Git, Get-DefaultBase, Get-MergeBase, Get-ChangedFile,
    Get-ChangedLine, New-ComparisonCopy, Remove-ComparisonCopy, Resolve-TestProject, Invoke-TestRun, Write-GitHubAnnotation,
    ConvertTo-MarkdownCode, Write-MarkdownReport
