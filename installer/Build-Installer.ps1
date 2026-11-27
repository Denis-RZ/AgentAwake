param(
    [string]$Dotnet = 'dotnet',
    [string]$ISCC = 'ISCC'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'AgentAwake.csproj'
$publish = Join-Path $root 'artifacts/publish'
$version = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.Version
$publishArgs = @(
    'publish', $project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
    '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:DebugType=embedded', '-o', $publish
)
& $Dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$assets = Get-Content -LiteralPath (Join-Path $root 'obj/project.assets.json') -Raw | ConvertFrom-Json
$downloads = $assets.project.frameworks.PSObject.Properties.Value.downloadDependencies
foreach ($name in 'Microsoft.NETCore.App.Runtime.win-x64', 'Microsoft.WindowsDesktop.App.Runtime.win-x64') {
    $dependency = $downloads | Where-Object name -eq $name | Select-Object -First 1
    $runtimeVersion = $dependency.version.TrimStart('[').Split(',')[0].Trim()
    $relative = Join-Path $name.ToLowerInvariant() $runtimeVersion
    $package = $assets.packageFolders.PSObject.Properties.Name |
        ForEach-Object { Join-Path $_ $relative } |
        Where-Object { Test-Path -LiteralPath $_ -PathType Container } |
        Select-Object -First 1
    if (-not $package) { throw "Runtime package not found: $name $runtimeVersion" }

    $noticeFiles = Get-ChildItem -LiteralPath $package -File |
        Where-Object Name -Match '^(license|third[-.]party[-.]notices)(?:\.txt)?$'
    if (-not $noticeFiles) { throw "Runtime package notices not found: $name" }
    foreach ($file in $noticeFiles) {
        $fileName = 'dotnet-{0}-{1}.txt' -f $name, $file.BaseName
        Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $publish $fileName) -Force
    }
}


$translationFolder = Join-Path $root 'artifacts/installer-languages'
$translationSource = 'https://raw.githubusercontent.com/jrsoftware/issrc/dfb8c9d5c9926413190ab68923bcd9eecbe448b4/Files/Languages'
$translations = @{
    'ChineseSimplified.isl'  = 'E0B0B350E2245F3C5E65586DFE43D574F6E7F06F2261149ABA284954B3FC9A8D'
    'ChineseTraditional.isl' = '031684FC769259291FD563338B5ABE20B7753C88AB5A2976B83A80788DEB8455'
}
New-Item -ItemType Directory -Path $translationFolder -Force | Out-Null
foreach ($name in $translations.Keys) {
    $file = Join-Path $translationFolder $name
    if ((Test-Path -LiteralPath $file) -and (Get-FileHash -LiteralPath $file).Hash -eq $translations[$name]) {
        continue
    }

    $download = $file + '.' + [Guid]::NewGuid().ToString('N') + '.download'
    try {
        Invoke-WebRequest -UseBasicParsing -Uri "$translationSource/$name" -OutFile $download
        if ((Get-FileHash -LiteralPath $download).Hash -ne $translations[$name]) {
            throw "Inno Setup translation checksum mismatch for $name."
        }
        Move-Item -LiteralPath $download -Destination $file -Force
    }
    finally {
        if (Test-Path -LiteralPath $download) {
            Remove-Item -LiteralPath $download
        }
    }
}

& $ISCC "/DAppVersion=$version" (Join-Path $PSScriptRoot 'AgentAwake.iss')
exit $LASTEXITCODE
