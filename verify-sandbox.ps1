param(
    [string]$BuildRoot = (Join-Path ([IO.Path]::GetTempPath()) 'EmpUtils-Sandbox'),
    [string]$MSBuild = 'C:\Program Files\Microsoft Visual Studio\2022\Enterprise\MSBuild\Current\Bin\MSBuild.exe',
    [string]$WindowsSdkPath = 'C:\Program Files (x86)\Windows Kits\10\'
)

$ErrorActionPreference = 'Stop'
if (!(Test-Path -LiteralPath $MSBuild)) { throw "MSBuild not found: $MSBuild" }
if (!(Test-Path -LiteralPath $WindowsSdkPath)) { throw "Windows SDK not found: $WindowsSdkPath" }
$BuildRoot = [IO.Path]::GetFullPath($BuildRoot)
New-Item -ItemType Directory -Path $BuildRoot -Force | Out-Null
$targets = Join-Path $BuildRoot 'Sandbox.Paths.targets'
# Use per-project temporary outputs, leaving existing bin/obj folders untouched.
@'
<Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
  <PropertyGroup>
    <OutputPath>$(EmpUtilsSandboxRoot)\$(MSBuildProjectName)\bin\</OutputPath>
    <IntermediateOutputPath>$(EmpUtilsSandboxRoot)\$(MSBuildProjectName)\obj\</IntermediateOutputPath>
  </PropertyGroup>
</Project>
'@ | Set-Content -LiteralPath $targets

& $MSBuild (Join-Path $PSScriptRoot 'Tests\EmpUtils.Validation\EmpUtils.Validation.csproj') `
    /p:Configuration=Release "/p:CustomBeforeMicrosoftCommonTargets=$targets" "/p:EmpUtilsSandboxRoot=$BuildRoot" `
    /p:UseSharedCompilation=false "/p:TargetPlatformSdkPath=$WindowsSdkPath" /p:TargetPlatformDisplayName=Windows `
    "/p:SDKReferenceDirectoryRoot=${env:ProgramFiles(x86)}\Microsoft SDKs" /v:minimal /m:1 /nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$previousScreenshots = $env:EMPUTILS_SCREENSHOTS
try {
    $env:EMPUTILS_SCREENSHOTS = Join-Path $BuildRoot 'screenshots'
    & (Join-Path $BuildRoot 'EmpUtils.Validation\bin\EmpUtils.Validation.exe')
    $testExitCode = $LASTEXITCODE
} finally { $env:EMPUTILS_SCREENSHOTS = $previousScreenshots }
if ($testExitCode -ne 0) { exit $testExitCode }
Write-Output ('Verified app: ' + (Join-Path $BuildRoot 'EmpUtils\bin\EmpUtils.exe'))
