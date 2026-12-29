param(
  [Parameter(Mandatory = $true)]
  [string]$Out,
  [string]$Zensical = 'zensical',
  [switch]$NoStrict
)

$ErrorActionPreference = 'Stop'

$guideRoot = $PSScriptRoot
$imagesSource = [System.IO.Path]::GetFullPath((Join-Path $guideRoot '../images'))
$outRoot = [System.IO.Path]::GetFullPath($Out)
$sharedImages = @(
  'proj-list.png',
  'proj-new.png',
  'engine-management.png',
  'toolchain-verify.png',
  'ai-ask.png',
  'ai-plan.png',
  'ai-group-chat.png',
  'code-editor.png',
  'ai-git-ops.png',
  'git-history.png',
  'android-release.png',
  'settings-providers.png',
  'settings-provider-pool.png',
  'settings-skills.png'
)

$staging = Join-Path ([System.IO.Path]::GetTempPath()) ('axmol-hub-guide-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $staging -Force | Out-Null

function Invoke-ZensicalBuild([string]$configName) {
  $argsList = @('build', '-f', (Join-Path $staging $configName), '--clean')
  if (!$NoStrict) {
    $argsList += '--strict'
  }
  Write-Host "Running: $Zensical $($argsList -join ' ')"
  & $Zensical @argsList
  if ($LASTEXITCODE -ne 0) {
    throw "Zensical build failed for $configName with exit code $LASTEXITCODE."
  }
}

function Replace-Directory([string]$source, [string]$destination) {
  if (Test-Path -LiteralPath $destination) {
    Remove-Item -LiteralPath $destination -Recurse -Force
  }
  $parent = Split-Path -Path $destination -Parent
  if ($parent -and !(Test-Path -LiteralPath $parent)) {
    New-Item -ItemType Directory -Path $parent -Force | Out-Null
  }
  Copy-Item -LiteralPath $source -Destination $destination -Recurse -Force
}

try {
  # Stage into a temp directory so Zensical's .cache/ and site-*/ never touch the repository.
  foreach ($item in @('zensical.en.toml', 'zensical.zh.toml', 'overrides', 'en', 'zh')) {
    $src = Join-Path $guideRoot $item
    if (!(Test-Path -LiteralPath $src)) {
      throw "Missing guide source item: $src"
    }
    Copy-Item -LiteralPath $src -Destination (Join-Path $staging $item) -Recurse -Force
  }

  # Zensical validates Markdown image links against each site's docs_dir, so stage
  # the shared screenshots into both en/assets/images and zh/assets/images in temp.
  foreach ($lang in @('en', 'zh')) {
    $stagedImages = Join-Path $staging "$lang/assets/images"
    New-Item -ItemType Directory -Path $stagedImages -Force | Out-Null
    foreach ($image in $sharedImages) {
      $srcImage = Join-Path $imagesSource $image
      if (!(Test-Path -LiteralPath $srcImage -PathType Leaf)) {
        throw "Missing shared screenshot: $srcImage"
      }
      Copy-Item -LiteralPath $srcImage -Destination (Join-Path $stagedImages $image) -Force
    }
  }

  Invoke-ZensicalBuild 'zensical.en.toml'
  Invoke-ZensicalBuild 'zensical.zh.toml'

  Replace-Directory (Join-Path $staging 'site-en') (Join-Path $outRoot 'hub/docs')
  Replace-Directory (Join-Path $staging 'site-zh') (Join-Path $outRoot 'zh/hub/docs')

  Write-Host "Built user guide into:"
  Write-Host "  $(Join-Path $outRoot 'hub/docs')"
  Write-Host "  $(Join-Path $outRoot 'zh/hub/docs')"
}
finally {
  if (Test-Path -LiteralPath $staging) {
    Remove-Item -LiteralPath $staging -Recurse -Force
  }
}
