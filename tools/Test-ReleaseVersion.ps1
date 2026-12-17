# Run before publishing a release. Installed apps compare their own version with the tag,
# so a release whose files carry another version is refused by every installed copy.
param(
    [Parameter(Mandatory)][ValidatePattern('^v\d+\.\d+\.\d+$')][string]$Tag,
    [Parameter(Mandatory)][string]$Zip,
    [Parameter(Mandatory)][string]$Executable
)
$ErrorActionPreference = 'Stop'
$expected = $Tag.Substring(1)
function Assert-Version([string]$Path, [string]$Label) {
    $info = (Get-Item -LiteralPath $Path).VersionInfo
    $actual = "$($info.FileMajorPart).$($info.FileMinorPart).$($info.FileBuildPart)"
    if ($actual -ne $expected) { throw "$Label is version $actual, but the tag is $Tag. Rebuild with -Version $expected." }
    Write-Output "$Label matches $Tag"
}
# Installed apps look for these exact asset names.
if ((Split-Path $Zip -Leaf) -cne 'MCCTheaterCapture.zip') { throw 'The ZIP must be named MCCTheaterCapture.zip.' }
if ((Split-Path $Executable -Leaf) -cne 'MCCTheaterCapture.exe') { throw 'The executable must be named MCCTheaterCapture.exe.' }
Assert-Version $Executable 'Single executable'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$temporary = Join-Path ([IO.Path]::GetTempPath()) ('mcc-release-' + [guid]::NewGuid().ToString('N') + '.exe')
$archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $Zip).ProviderPath)
try {
    $entry = $archive.Entries | Where-Object { $_.FullName.Replace('\', '/') -eq 'MCCTheaterCapture/MCCTheaterCapture.exe' }
    if (!$entry) { throw 'The ZIP has no MCCTheaterCapture/MCCTheaterCapture.exe.' }
    [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $temporary)
    Assert-Version $temporary 'ZIP'
}
finally {
    $archive.Dispose()
    if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
}
