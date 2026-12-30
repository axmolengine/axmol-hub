function Get-ProductVersion {
    param([string]$Root = '.')

    # The repository's only copy of the product version: tags, asset names, and update feeds all
    # follow it, so callers read it here instead of keeping their own copy.
    $propsPath = Join-Path $Root 'Directory.Build.props'
    if (-not (Test-Path -LiteralPath $propsPath -PathType Leaf)) { throw "Missing $propsPath." }
    [xml]$props = Get-Content -LiteralPath $propsPath
    $version = @($props.Project.PropertyGroup.Version) | Where-Object { $_ } | Select-Object -First 1
    if ([string]::IsNullOrWhiteSpace($version)) { throw "$propsPath declares no Version." }
    "$version".Trim()
}

function Get-ReleaseMetadata {
    param(
        [AllowNull()]
        [string]$CommitMessage,
        [AllowNull()]
        [string]$FallbackVersion
    )

    $versionPattern = '\d+\.\d+\.\d+(?:-\w+)?'
    # "(Preview)" marks a pre-release without entering the version, tag, or asset names.
    $versionWithPreview = "(?<version>$versionPattern)(?<preview>\s+\(Preview\))?"
    # The "ver:" marker lives on the title line. Callers hand over the raw commit message, whose body
    # can sit in the same paragraph as the title, so read the first non-empty line instead of the text
    # as a whole. (git's %s is the first paragraph, not the first line.)
    $titleLine = ($CommitMessage ?? '') -split '\r?\n' | Where-Object { $_ -match '\S' } | Select-Object -First 1
    $subject = [Regex]::Match(($titleLine ?? '').Trim(), "^ver:\s+$versionWithPreview$")
    # The fallback is typed by hand in the Actions dialog (or read from Directory.Build.props), so a
    # leading "v" is accepted and dropped. Anything else that does not parse is an error: a release
    # version that silently resolves to nothing would skip the whole release without a word.
    $fallbackText = ($FallbackVersion ?? '').Trim()
    $fallback = [Regex]::Match($fallbackText, "^v?$versionWithPreview$")
    if ($fallbackText -and -not $fallback.Success) {
        throw "Invalid release version '$fallbackText': expected <major>.<minor>.<patch> with an optional -suffix, for example 1.2.0 or 1.3.0-beta (a leading 'v' and a trailing ' (Preview)' are optional)."
    }

    $matched = if ($subject.Success) { $subject } elseif ($fallback.Success) { $fallback } else { $null }
    $version = if ($matched) { $matched.Groups['version'].Value } else { '' }

    $isPrerelease = $version.StartsWith('0.', [StringComparison]::Ordinal) -or $version.Contains('-')
    if ($matched -and $matched.Groups['preview'].Success) {
        $isPrerelease = $true
    }

    [pscustomobject]@{
        Version = $version
        IsVersionCommit = $subject.Success
        IsPrerelease = $isPrerelease
    }
}

function Resolve-ReleaseMetadata {
    param(
        [string]$Root = '.',
        [AllowNull()]
        [string]$CommitMessage,
        [AllowNull()]
        [string]$ManualVersion,
        [switch]$RequireVersionMatch
    )

    $productVersion = Get-ProductVersion -Root $Root
    $manualText = ($ManualVersion ?? '').Trim()
    # Explicit manual input overrides the commit title (for example marking a release "(Preview)"
    # on a commit titled "ver: 1.2.0"); otherwise the commit title wins and Directory.Build.props
    # is the fallback.
    $release = if ($manualText) {
        Get-ReleaseMetadata -CommitMessage '' -FallbackVersion $manualText
    } else {
        Get-ReleaseMetadata -CommitMessage $CommitMessage -FallbackVersion $productVersion
    }
    $commitMeta = if ($manualText) {
        Get-ReleaseMetadata -CommitMessage $CommitMessage -FallbackVersion ''
    } else {
        $release
    }
    if ($RequireVersionMatch -and $release.Version -ne $productVersion) {
        throw "Release version $($release.Version) does not match Version $productVersion in Directory.Build.props; the packages are built at $productVersion and the tag, asset names, and update feed must match it."
    }

    [pscustomobject]@{
        Version = $release.Version
        ProductVersion = $productVersion
        IsVersionCommit = $commitMeta.IsVersionCommit
        IsPrerelease = $release.IsPrerelease
    }
}

function Get-ReleaseNotesForCommit {
    param([string]$Root, [string]$Commit, [string]$Tag, [string]$RepositoryUrl)
    $previousTag = "$(git -C $Root describe --tags --abbrev=0 --exclude=$Tag $Commit 2>$null)"
    if ($LASTEXITCODE -ne 0) { $previousTag = '' }
    $range = if ($previousTag) { "$previousTag..$Commit" } else { $Commit }
    # Keep the subject on its own line even when the body lacks a leading blank line.
    $logLines = @(& git -C $Root log --reverse --format='%H%x09%h%x09%B' $range)
    if ($LASTEXITCODE -ne 0 -or $logLines.Count -eq 0) { throw "Could not read commits for release range $range." }
    Get-ReleaseNotes -LogLines $logLines -RepositoryUrl $RepositoryUrl -PreviousTag $previousTag -ReleaseTag $Tag -ReadTouchedFiles {
        param($sha)
        $touched = @(& git -C $Root show --name-only --format='' $sha | Where-Object { $_ })
        if ($LASTEXITCODE -ne 0) { throw "git show failed with $LASTEXITCODE for $sha." }
        $touched
    }
}

function Get-ReleaseNotes {
    param(
        [string[]]$LogLines,
        [string]$RepositoryUrl,
        [string]$PreviousTag,
        [string]$ReleaseTag,
        [Parameter(Mandatory)]
        [scriptblock]$ReadTouchedFiles
    )

    $notes = [System.Collections.Generic.List[string]]::new()
    $warnings = [System.Collections.Generic.List[string]]::new()
    $notes.Add('## Release notes')
    $notes.Add('')
    $commitCount = 0
    foreach ($line in $LogLines) {
        # %B keeps the title on its own line even when the body follows without a blank line.
        # Only a record's first line contains the SHA fields; everything else is commit body.
        if ($line -notmatch '^(?<sha>[0-9a-f]{40})\t(?<short>[0-9a-f]+)\t(?<title>.*)$') { continue }
        $sha = $Matches.sha
        $short = $Matches.short
        $title = $Matches.title.Trim()
        # A version marker is a release marker, not a change: skip it only when it is a pure version
        # bump. Work bundled with it stays visible, and the warning names the files that rode along.
        # Skipped markers must never return, so an all-version range gets a neutral note instead.
        if ($title.StartsWith('ver:', [StringComparison]::OrdinalIgnoreCase)) {
            $touched = @(& $ReadTouchedFiles $sha | Where-Object { $_ })
            if ($touched.Count -eq 1 -and $touched[0] -eq 'Directory.Build.props') { continue }
            $extra = @($touched | Where-Object { $_ -ne 'Directory.Build.props' })
            $detail = if ($extra) { "also changes $($extra -join ', ')" } else { 'changes no files' }
            $warnings.Add("::warning file=Directory.Build.props::Commit $short is a version marker but $detail; keeping it in the release notes.")
        }
        $notes.Add("- [``$short``]($RepositoryUrl/commit/$sha) $title")
        $commitCount++
    }

    if ($commitCount -eq 0) {
        $notes.Add('No user-facing changes in this release.')
    }
    if ($PreviousTag) {
        $notes.Add('')
        $notes.Add("[Full changelog: $PreviousTag...$ReleaseTag]($RepositoryUrl/compare/$PreviousTag...$ReleaseTag)")
    }

    [pscustomobject]@{
        Lines = $notes.ToArray()
        CommitCount = $commitCount
        Warnings = $warnings.ToArray()
    }
}
