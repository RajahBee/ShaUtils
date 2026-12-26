<#
.SYNOPSIS
    Publishes the ShaUtils single-file executable in Release configuration and optionally deploys it to transfer/download folders and GitHub Releases.
.PARAMETER Deploy
    When specified, copies the published ShaUtils.exe to the transfer area and Downloads folder (auto-detecting Hyper-V \\tsclient shares vs. local paths).
.PARAMETER GitHub
    When specified, synchronizes the local build_counter.txt with the rolling 'latest' release in RajahBee/ShaUtils before building,
    then creates or updates that release with the newly published ShaUtils.exe (overwriting the existing asset via --clobber)
    and refreshes the release title and notes with version, timestamp, and SHA-256 hash.
.PARAMETER NoOpen
    When specified, suppresses opening the published output folder in Windows Explorer.
.EXAMPLE
    .\publish.ps1 -Deploy
.EXAMPLE
    .\publish.ps1 -Deploy -GitHub
#>
param(
    [switch]$Deploy,
    [switch]$GitHub,
    [switch]$NoOpen
)

<#
.SYNOPSIS
    Resolves the current user's Downloads folder path, honoring Windows folder redirection.
.OUTPUTS
    System.String - The resolved Downloads directory path.
#>
function Get-LocalDownloadsPath {
    try {
        $shellPath = (New-Object -ComObject Shell.Application).NameSpace('shell:Downloads').Self.Path
        if (-not [string]::IsNullOrWhiteSpace($shellPath)) {
            return $shellPath
        }
    } catch {
        # Fall back to standard profile Downloads path below
    }

    return Join-Path $env:USERPROFILE "Downloads"
}

<#
.SYNOPSIS
    Reads the <AppVersion> property from Directory.Build.props.
.PARAMETER PropsPath
    Full path to the repository's Directory.Build.props file.
.OUTPUTS
    System.String - The trimmed AppVersion string (e.g., "2.0.0"), or $null if the file or element is missing.
#>
function Get-AppVersion {
    param(
        [Parameter(Mandatory = $true)]
        [string]$PropsPath
    )

    if (-not (Test-Path -Path $PropsPath)) {
        return $null
    }

    try {
        [xml]$propsXml = Get-Content -Path $PropsPath -Raw -ErrorAction Stop
        $node = $propsXml.SelectSingleNode("/Project/PropertyGroup/AppVersion")
        if ($node -and -not [string]::IsNullOrWhiteSpace($node.InnerText)) {
            return $node.InnerText.Trim()
        }
    } catch {
        Write-Warning "Could not parse AppVersion from ${PropsPath}: $($_.Exception.Message)"
    }

    return $null
}

# 1. Abort early if ShaUtils.exe is currently running (prevents file locks during publish)
$running = Get-Process -Name "ShaUtils" -ErrorAction SilentlyContinue
if ($running) {
    $pids = ($running | Select-Object -ExpandProperty Id) -join ", "
    Write-Error "ShaUtils.exe is currently running (PID: $pids). Close or kill it before publishing."
    exit 1
}

# 2. Pre-build GitHub probe and build-counter sync (when -GitHub is specified)
$repoParent = Split-Path -Parent $PSScriptRoot
$publishDir = Join-Path $repoParent "ShaUtils published executable"
$projectPath = Join-Path $PSScriptRoot "ShaUtils\ShaUtils.csproj"
$propsPath = Join-Path $PSScriptRoot "Directory.Build.props"
$buildCounterPath = Join-Path $PSScriptRoot "build_counter.txt"

$gitHubRepo = "RajahBee/ShaUtils"
$releaseTag = "latest"
$ghExe = $null
$ghReady = $false
$releaseState = "unknown"

if ($GitHub) {
    # Resolve gh.exe from PATH first, falling back to the default Program Files install location
    # in case the current shell/IDE was launched before winget updated the system PATH.
    $ghCmd = Get-Command gh -ErrorAction SilentlyContinue
    $ghExe = if ($ghCmd) { $ghCmd.Source } else { $null }
    if (-not $ghExe) {
        $fallbackGh = "C:\Program Files\GitHub CLI\gh.exe"
        if (Test-Path $fallbackGh) {
            $ghExe = $fallbackGh
        }
    }

    if (-not $ghExe) {
        Write-Warning "GitHub CLI (gh) was not found. Install it with 'winget install --id GitHub.cli' and run 'gh auth login'. Skipping GitHub sync and release."
    } else {
        # Confirm gh has an active authenticated session before attempting API calls
        & $ghExe auth status 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) {
            Write-Warning "GitHub CLI is not authenticated. Run 'gh auth login' and try again. Skipping GitHub sync and release."
        } else {
            # Probe the rolling 'latest' release once before building so we can synchronize build_counter.txt
            # and reuse the release state later without making a second API round-trip.
            $viewOutput = & $ghExe release view $releaseTag --repo $gitHubRepo --json tagName,name 2>&1
            $viewExitCode = $LASTEXITCODE
            $viewOutputText = ($viewOutput | Out-String).Trim()

            if ($viewExitCode -eq 0) {
                $ghReady = $true
                $releaseState = "exists"

                # Filter out ErrorRecord objects so ConvertFrom-Json receives only clean stdout JSON
                $jsonText = ($viewOutput | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] } | Out-String).Trim()
                try {
                    $releaseInfo = $jsonText | ConvertFrom-Json
                    if ($releaseInfo -and $releaseInfo.name -match 'v(\d+\.\d+\.\d+)\.(\d+)') {
                        $remoteAppVersion = $Matches[1]
                        $remoteBuildNumber = [int]$Matches[2]
                        $localAppVersion = Get-AppVersion -PropsPath $propsPath

                        if (-not $localAppVersion) {
                            Write-Warning "Could not determine local AppVersion from Directory.Build.props; keeping existing build_counter.txt."
                        } elseif ($remoteAppVersion -eq $localAppVersion) {
                            # Align local counter to GitHub's last published build so MSBuild increments sequentially
                            Set-Content -Path $buildCounterPath -Value $remoteBuildNumber -Encoding ascii
                            $nextBuild = $remoteBuildNumber + 1
                            Write-Host "Synced build_counter.txt to $remoteBuildNumber from GitHub release 'v$remoteAppVersion.$remoteBuildNumber' (next build: v$localAppVersion.$nextBuild)."
                        } elseif ([version]$localAppVersion -gt [version]$remoteAppVersion) {
                            # Local AppVersion bumped ahead of GitHub: reset counter so the new series starts at .1
                            Set-Content -Path $buildCounterPath -Value 0 -Encoding ascii
                            Write-Host "Local AppVersion ($localAppVersion) is newer than GitHub release ($remoteAppVersion); reset build_counter.txt to 0 (next build: v$localAppVersion.1)."
                        } else {
                            Write-Warning "Local AppVersion ($localAppVersion) is behind GitHub release 'v$remoteAppVersion.$remoteBuildNumber'. Consider running 'git pull' first; leaving build_counter.txt unchanged."
                        }
                    } else {
                        Write-Warning "Could not parse version from GitHub release title '$($releaseInfo.name)'; keeping existing build_counter.txt."
                    }
                } catch {
                    Write-Warning "Could not parse GitHub release metadata JSON; keeping existing build_counter.txt. $($_.Exception.Message)"
                }
            } elseif ($viewOutputText -match "release not found") {
                $ghReady = $true
                $releaseState = "not_found"
                Write-Host "No existing '$releaseTag' release found in $gitHubRepo yet; using local build_counter.txt for the initial release."
            } else {
                # Network outage, rate limit, or permissions issue: warn without failing the local publish
                Write-Warning "Could not query GitHub release '$releaseTag' in $gitHubRepo. Skipping GitHub sync and release.`n$viewOutputText"
            }
        }
    }
}

# 3. Publish single-file Release executable and abort if dotnet publish fails
dotnet publish $projectPath -c Release -o $publishDir
if ($LASTEXITCODE -ne 0) {
    Write-Error "dotnet publish failed with exit code $LASTEXITCODE. Aborting deployment."
    exit $LASTEXITCODE
}

$exePath = Join-Path $publishDir "ShaUtils.exe"
if (Test-Path $exePath) {
    $rawVersion = (Get-Item $exePath).VersionInfo.ProductVersion
    $version = $rawVersion.Split('+')[0]
    Write-Host "Successfully published: $exePath (Version: $version)"

    # 4. Optional deployment to transfer and download folders
    if ($Deploy) {
        $tsClientTargets = @(
            "\\tsclient\M\raj programming xfer area",
            "\\tsclient\D\Downloads"
        )

        $isRdpSession = $env:SESSIONNAME -like "RDP-*"
        $useTsClient = $isRdpSession -and (
            (Test-Path $tsClientTargets[0] -ErrorAction SilentlyContinue) -or
            (Test-Path $tsClientTargets[1] -ErrorAction SilentlyContinue)
        )

        if ($useTsClient) {
            $targetDirectories = $tsClientTargets
        } else {
            $targetDirectories = @(
                "M:\raj programming xfer area",
                (Get-LocalDownloadsPath)
            )
        }

        foreach ($targetDir in $targetDirectories) {
            if (Test-Path $targetDir -ErrorAction SilentlyContinue) {
                $destFile = Join-Path $targetDir "ShaUtils.exe"
                Write-Host "Deploying to: $destFile"
                Copy-Item -Path $exePath -Destination $destFile -Force
            } else {
                Write-Warning "Transfer path is not currently reachable, skipping: $targetDir"
            }
        }
    } else {
        Write-Host "Skipping deployment (pass -Deploy to copy to transfer and download locations)."
    }

    # 5. Optional rolling GitHub Release upload/update (reusing pre-build probe state)
    if ($GitHub) {
        if ($ghReady) {
            # Compute checksum and metadata so each rolling release update records the exact build uploaded
            $sha256 = (Get-FileHash -Path $exePath -Algorithm SHA256).Hash
            $timestamp = Get-Date -Format "yyyy-MM-dd HH:mm:ss zzz"
            $releaseTitle = "ShaUtils v$version"
            $releaseNotes = @"
- **Version:** v$version
- **Published:** $timestamp
- **SHA-256 (ShaUtils.exe):** ``$sha256``

> Rolling ``latest`` release — the attached ``ShaUtils.exe`` binary is overwritten in place on each ``-GitHub`` publish.
"@

            if ($releaseState -eq "exists") {
                Write-Host "Uploading ShaUtils.exe to existing rolling GitHub release '$releaseTag'..."
                & $ghExe release upload $releaseTag $exePath --repo $gitHubRepo --clobber
                if ($LASTEXITCODE -ne 0) {
                    Write-Warning "Failed to upload ShaUtils.exe to GitHub release '$releaseTag' (exit code: $LASTEXITCODE)."
                } else {
                    # Update release title and notes only after the binary upload succeeds
                    & $ghExe release edit $releaseTag --repo $gitHubRepo --title $releaseTitle --notes $releaseNotes --latest
                    if ($LASTEXITCODE -eq 0) {
                        Write-Host "Updated rolling GitHub release: https://github.com/$gitHubRepo/releases/tag/$releaseTag"
                    } else {
                        Write-Warning "Uploaded ShaUtils.exe, but failed to update metadata for GitHub release '$releaseTag' (exit code: $LASTEXITCODE)."
                    }
                }
            } elseif ($releaseState -eq "not_found") {
                Write-Host "Creating rolling GitHub release '$releaseTag' in $gitHubRepo..."
                & $ghExe release create $releaseTag $exePath --repo $gitHubRepo --title $releaseTitle --notes $releaseNotes --latest
                if ($LASTEXITCODE -eq 0) {
                    Write-Host "Created rolling GitHub release: https://github.com/$gitHubRepo/releases/tag/$releaseTag"
                } else {
                    Write-Warning "Failed to create GitHub release '$releaseTag' (exit code: $LASTEXITCODE)."
                }
            }
        }
    } else {
        Write-Host "Skipping GitHub release (pass -GitHub to update the rolling 'latest' release on GitHub)."
    }
} else {
    Write-Error "Could not find compiled executable at: $exePath"
    exit 1
}

# 6. Open published output folder in Windows Explorer unless suppressed
if (-not $NoOpen) {
    explorer.exe $publishDir
}
