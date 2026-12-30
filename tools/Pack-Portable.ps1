param(
    [string]$Source = (Join-Path $PSScriptRoot '..\dist\ModelHopPortable'),
    [string]$Output = (Join-Path $PSScriptRoot '..\dist\ModelHopPortable.zip'),
    # Include data\ (profiles, sessions, sign-ins, ModelHop config, encrypted vault). Off by default.
    [switch]$IncludeData
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem

$Source = (Resolve-Path $Source).Path.TrimEnd('\')
if (-not (Test-Path (Join-Path $Source 'app\Claude.exe'))) { throw "No app\Claude.exe under $Source" }
if ($IncludeData -and (Get-Process -Name claude -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$Source\*" })) {
    throw 'The portable Claude Desktop is running and data\ is in use. Close it first.'
}

$excluded = @('\app.prev\', '\app.new\', '\app.swap\')
if (-not $IncludeData) { $excluded += '\data\' }

if (Test-Path $Output) { Remove-Item $Output -Force }
$zip = [System.IO.Compression.ZipFile]::Open($Output, 'Create')
try {
    $count = 0
    Get-ChildItem $Source -Recurse -File -Force | ForEach-Object {
        $rel = $_.FullName.Substring($Source.Length)
        foreach ($x in $excluded) { if ($rel.StartsWith($x, 'OrdinalIgnoreCase')) { return } }
        if ($rel -like '*.tmp') { return }
        $entry = 'ModelHopPortable' + $rel.Replace('\', '/')
        [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $_.FullName, $entry, 'Optimal')
        $count++
    }
}
finally { $zip.Dispose() }

$size = (Get-Item $Output).Length / 1MB
"{0} files -> {1} ({2:N0} MB){3}" -f $count, $Output, $size, ($(if ($IncludeData) { ', data included' } else { ', data\ left out' }))
