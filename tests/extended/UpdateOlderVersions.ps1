param(
    [Parameter(Mandatory = $true)]
    [string[]] $Versions
)

$ErrorActionPreference = "Stop"
$benchmarkRoot = [IO.Path]::GetFullPath($PSScriptRoot)
$sourceName = "Silverback.Tests.Extended.Benchmarks.VersionComparison.Current"
$sourceFolder = Join-Path $benchmarkRoot $sourceName

foreach ($version in $Versions) {
    if ($version -notmatch '^\d+\.\d+\.\d+$') {
        throw "Expected a stable package version such as 5.10.2."
    }

    $targetName = "Silverback.Tests.Extended.Benchmarks.VersionComparison.V" + $version.Replace(".", "_")
    $targetFolder = [IO.Path]::GetFullPath((Join-Path $benchmarkRoot $targetName))
    if (-not $targetFolder.StartsWith($benchmarkRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw "The target must remain within the extended tests directory."
    }
    if (Test-Path -LiteralPath $targetFolder) {
        throw "$targetFolder already exists. Historical API adaptations must be preserved; choose a new version."
    }

    # The scenarios are shared: only the project, Program.cs and SilverbackVersion.cs are copied
    New-Item -ItemType Directory -Path $targetFolder | Out-Null
    foreach ($file in @("$sourceName.csproj", "Program.cs", "SilverbackVersion.cs")) {
        Copy-Item -LiteralPath (Join-Path $sourceFolder $file) -Destination $targetFolder
    }

    $projectPath = Join-Path $targetFolder "$sourceName.csproj"
    [xml] $project = Get-Content -LiteralPath $projectPath
    $project.Project.PropertyGroup.RootNamespace = $targetName
    $pinningComment = $project.CreateComment(
        " Preserve the historical dependency graph instead of centrally pinning it to current source versions ")
    $project.Project.PropertyGroup.AppendChild($pinningComment) | Out-Null
    $pinning = $project.CreateElement("CentralPackageTransitivePinningEnabled")
    $pinning.InnerText = "false"
    $project.Project.PropertyGroup.AppendChild($pinning) | Out-Null

    # The references to the repository sources become references to the packages of the version, while the reference to the
    # scenarios project is kept, after the package references
    foreach ($reference in @($project.SelectNodes("//ProjectReference[not(contains(@Include, 'VersionComparison.Scenarios'))]"))) {
        $package = $project.CreateElement("PackageReference")
        $package.SetAttribute("Include", [IO.Path]::GetFileNameWithoutExtension($reference.Include.Replace("\", "/")))
        $package.SetAttribute("VersionOverride", $version)
        $reference.ParentNode.ReplaceChild($package, $reference) | Out-Null
    }

    $scenariosReference = $project.SelectSingleNode("//ProjectReference[contains(@Include, 'VersionComparison.Scenarios')]")
    $scenariosReference.ParentNode.AppendChild($scenariosReference) | Out-Null

    $writerSettings = [Xml.XmlWriterSettings]::new()
    $writerSettings.Indent = $true
    $writerSettings.NewLineChars = "`r`n"
    $writerSettings.OmitXmlDeclaration = $true
    $writerSettings.Encoding = [Text.UTF8Encoding]::new($false)
    $writer = [Xml.XmlWriter]::Create((Join-Path $targetFolder "$targetName.csproj"), $writerSettings)
    try {
        $project.Save($writer)
        $writer.WriteWhitespace("`r`n")
    }
    finally {
        $writer.Dispose()
    }
    Remove-Item -LiteralPath $projectPath

    Get-ChildItem -LiteralPath $targetFolder -Filter "*.cs" -Recurse | ForEach-Object {
        $content = [IO.File]::ReadAllText($_.FullName).Replace($sourceName, $targetName)
        [IO.File]::WriteAllText($_.FullName, $content, [Text.UTF8Encoding]::new($false))
    }

    Write-Host "Created $targetName."
    Write-Host "Port SilverbackVersion.cs to the Silverback $version API, then add the project to Silverback.Tests.Extended.slnx."
}
