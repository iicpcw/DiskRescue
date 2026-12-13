param([string] $OutputDirectory = (Join-Path $PSScriptRoot 'dist'))

$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path -LiteralPath $compiler)) { throw 'The .NET Framework C# compiler is required.' }

$output = (New-Item -Path $OutputDirectory -ItemType Directory -Force).FullName
$source = Join-Path $PSScriptRoot 'src'
$core = @('Program.cs', 'Disk.cs', 'Imaging.cs', 'Matching.cs', 'GptTables.cs', 'SelfTest.cs') |
    ForEach-Object { Join-Path $source $_ }
$desktop = @('Desktop.cs', 'DesktopStorage.cs', 'DesktopControls.cs', 'RecoveryScan.cs', 'PartitionSelection.cs',
    'ImageSectors.cs', 'VolumeCheck.cs', 'VolumeTools.cs', 'PartitionSearch.cs', 'SurfaceCheck.cs', 'SpaceUsage.cs', 'LayoutCheck.cs') |
    ForEach-Object { Join-Path $source $_ }
$manifest = Join-Path $source 'Desktop.manifest'
$references = '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', '/r:System.Web.Extensions.dll'

& $compiler /nologo /target:exe /platform:x64 /optimize+ "/out:$output\DiskRescue.exe" $core
if ($LASTEXITCODE -ne 0) { throw 'Building DiskRescue.exe failed.' }
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /main:DesktopProgram "/win32manifest:$manifest" "/out:$output\DiskRescue-GUI.exe" $references $core $desktop
if ($LASTEXITCODE -ne 0) { throw 'Building DiskRescue-GUI.exe failed.' }

& (Join-Path $output 'DiskRescue.exe') self-test
if ($LASTEXITCODE -ne 0) { throw 'The self-test failed.' }
foreach ($name in 'DiskRescue-Used.py', 'DiskRescue-Match.py', 'README.md') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination $output
}


