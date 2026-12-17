param(
    [string]$OutputDirectory = "$PSScriptRoot/dist/MCCTheaterCapture-single",
    [switch]$SelfContained = $true,
    [string]$WebView2Runtime = "$PSScriptRoot/deps/WebView2Fixed/Microsoft.WebView2.FixedVersionRuntime.156.0.4314.50.x64",
    # Release version such as 0.5.0. Omit it for a local build that never updates itself.
    [ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version
)
$ErrorActionPreference = 'Stop'
$buildVersion = if ($Version) { $Version } else { '0.0.0-dev' }
if (!(Test-Path -LiteralPath (Join-Path $WebView2Runtime 'msedgewebview2.exe'))) { throw 'Provide an extracted x64 Fixed Version WebView2 runtime with -WebView2Runtime.' }
& (Join-Path $PSScriptRoot 'tools/Test-ProjectIsolation.ps1') -ProjectRoot $PSScriptRoot
$outputPath = [IO.Path]::GetFullPath($OutputDirectory)
$stage = Join-Path $PSScriptRoot 'artifacts/single-exe-build'
New-Item -ItemType Directory -Force -Path $stage, $outputPath | Out-Null
& (Join-Path $PSScriptRoot 'native/build.ps1') -OutputDirectory (Join-Path $stage 'native')
if ($LASTEXITCODE -ne 0) { throw 'Native build failed.' }

# Generate an isolated packaging project; ordinary folder builds stay unchanged.
function XmlPath([string]$value) { [Security.SecurityElement]::Escape($value) }
$source = XmlPath (Join-Path $PSScriptRoot 'shell')
$dependencies = XmlPath (Join-Path $PSScriptRoot 'deps')
$payload = XmlPath $stage
$nativeLicense = XmlPath (Join-Path $PSScriptRoot 'native/THIRD_PARTY_LICENSES.txt')
$browser = XmlPath ([IO.Path]::GetFullPath($WebView2Runtime))
$bundleRuntime = $SelfContained.IsPresent.ToString().ToLowerInvariant()
$project = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <TargetFramework>net9.0-windows</TargetFramework>
    <RuntimeIdentifier>win-x64</RuntimeIdentifier>
    <SelfContained>$bundleRuntime</SelfContained>
    <PublishSingleFile>true</PublishSingleFile>
    <IncludeAllContentForSelfExtract>true</IncludeAllContentForSelfExtract>
    <EnableCompressionInSingleFile>true</EnableCompressionInSingleFile>
    <UseWPF>true</UseWPF>
    <PlatformTarget>x64</PlatformTarget>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
    <Version>$buildVersion</Version>
    <AssemblyName>MCCTheaterCapture</AssemblyName>
    <RootNamespace>MCCTheaterCapture</RootNamespace>
    <DefineConstants>SINGLE_FILE_BUILD</DefineConstants>
    <ApplicationManifest>$source/app.manifest</ApplicationManifest>
    <DebugType>none</DebugType>
    <DebugSymbols>false</DebugSymbols>
    <SatelliteResourceLanguages>en</SatelliteResourceLanguages>
  </PropertyGroup>
  <ItemGroup>
    <!-- The browser runtime travels inside the executable and is extracted on first launch. -->
    <Content Include="$browser/**" Link="WebView2Runtime/%(RecursiveDir)%(Filename)%(Extension)" CopyToOutputDirectory="PreserveNewest" />
    <Content Include="$dependencies/FFmpeg/bin/*.exe" Link="tools/%(Filename)%(Extension)" CopyToOutputDirectory="PreserveNewest" />
    <Content Include="$dependencies/FFmpeg/LICENSE" Link="licenses/FFmpeg-LICENSE.txt" CopyToOutputDirectory="PreserveNewest" />
    <Content Include="$dependencies/FFmpeg/README.txt" Link="licenses/FFmpeg-README.txt" CopyToOutputDirectory="PreserveNewest" />
    <Content Include="$dependencies/FFmpeg/*-LICENSE.txt" Link="licenses/FFmpeg-%(Filename)%(Extension)" CopyToOutputDirectory="PreserveNewest" />
    <Compile Include="$source/*.cs" />
    <Reference Include="Microsoft.Web.WebView2.Core"><HintPath>$dependencies/WebView2/lib/net462/Microsoft.Web.WebView2.Core.dll</HintPath></Reference>
    <Reference Include="Microsoft.Web.WebView2.Wpf"><HintPath>$dependencies/WebView2/lib/net462/Microsoft.Web.WebView2.Wpf.dll</HintPath></Reference>
    <Content Include="$source/web/**" Link="web/%(RecursiveDir)%(Filename)%(Extension)" CopyToOutputDirectory="PreserveNewest" />
    <Content Include="$dependencies/WebView2/runtimes/win-x64/native/WebView2Loader.dll" Link="WebView2Loader.dll" CopyToOutputDirectory="PreserveNewest" />
    <Content Include="$payload/native/NativeReplayBackend.exe" Link="native/NativeReplayBackend.exe" CopyToOutputDirectory="PreserveNewest" />
    <Content Include="$payload/native/freetype.dll" Link="native/freetype.dll" CopyToOutputDirectory="PreserveNewest" />
    <Content Include="$(XmlPath (Join-Path $WebView2Runtime 'vcruntime140.dll'))" Link="native/vcruntime140.dll" CopyToOutputDirectory="PreserveNewest" />
    <Content Include="$dependencies/WebView2/LICENSE.txt" Link="licenses/WebView2-LICENSE.txt" CopyToOutputDirectory="PreserveNewest" />
    <Content Include="$dependencies/WebView2/NOTICE.txt" Link="licenses/WebView2-NOTICE.txt" CopyToOutputDirectory="PreserveNewest" />
    <Content Include="$dependencies/FreeType/FreeType-FTL.txt" Link="licenses/FreeType-FTL.txt" CopyToOutputDirectory="PreserveNewest" />
    <Content Include="$nativeLicense" Link="licenses/NativeHost-MIT.txt" CopyToOutputDirectory="PreserveNewest" />
  </ItemGroup>
</Project>
"@
$projectPath = Join-Path $stage 'SingleExe.csproj'
[IO.File]::WriteAllText($projectPath, $project)
# Publish into an empty folder so only the executable is carried to the output.
$publish = Join-Path $stage ('publish-' + [guid]::NewGuid().ToString('N'))
& dotnet publish $projectPath -c Release --nologo -p:UseSharedCompilation=false --output $publish --source https://api.nuget.org/v3/index.json
if ($LASTEXITCODE -ne 0) { throw 'Single executable publish failed.' }
$extra = @(Get-ChildItem -LiteralPath $publish -Recurse -File | Where-Object Name -ne 'MCCTheaterCapture.exe')
if ($extra.Count) { throw "Publish left files outside the executable: $($extra.Name -join ', ')" }
Copy-Item -LiteralPath (Join-Path $publish 'MCCTheaterCapture.exe') -Destination (Join-Path $outputPath 'MCCTheaterCapture.exe') -Force
Remove-Item -LiteralPath $publish -Recurse -Force
# Publishing under a Low-labelled folder must not ship a Low-integrity app.
& icacls.exe (Join-Path $outputPath 'MCCTheaterCapture.exe') /setintegritylevel M
if ($LASTEXITCODE -ne 0) { throw 'Could not set Medium integrity on the published executable. Run the build from a normal desktop session.' }
& (Join-Path $PSScriptRoot 'tools/Test-MinimalFFmpeg.ps1') -ToolDirectory (Join-Path $PSScriptRoot 'deps/FFmpeg/bin') | Out-Null
# The FFmpeg source bundle is a separate download, not a runtime file.
$sourceArchive = Join-Path $outputPath 'FFmpeg-source.zip'
if (Test-Path -LiteralPath $sourceArchive) { Remove-Item -LiteralPath $sourceArchive }
& (Join-Path $PSScriptRoot 'tools/Export-FFmpegSource.ps1') -OutputPath $sourceArchive
Get-Item -LiteralPath (Join-Path $outputPath 'MCCTheaterCapture.exe') | Select-Object FullName, Length
