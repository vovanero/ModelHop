param(
    [string]$Output = (Join-Path $PSScriptRoot '..\dist\ModelHop-Setup.exe')
)

# Builds the installer: the app itself as one self-contained exe, so the target PC needs no .NET.
# Started under a name that contains "Setup", the exe installs or updates ModelHop (see SetupFlow.cs).

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '..\src\ModelHop\ModelHop.csproj'
$stage = Join-Path ([IO.Path]::GetTempPath()) ('modelhop-setup-' + [guid]::NewGuid().ToString('N').Substring(0, 8))

try {
    dotnet publish $project -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
        -p:DebugType=none -o $stage -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

    $exe = Join-Path $stage 'ModelHop.exe'
    if (-not (Test-Path $exe)) { throw "No ModelHop.exe in $stage" }
    New-Item -ItemType Directory -Force (Split-Path $Output) | Out-Null
    Copy-Item $exe $Output -Force
}
finally {
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
}

'{0} ({1:N0} MB)' -f (Resolve-Path $Output).Path, ((Get-Item $Output).Length / 1MB)
