# Builds into bin\ with the compiler that ships with Windows.
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$root = $PSScriptRoot
$refs = '/r:System.Web.Extensions.dll', '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll'
New-Item -ItemType Directory -Force "$root\bin" | Out-Null
$sources = @()
if (Test-Path "$root\src") { $sources = @((Get-ChildItem "$root\src\*.cs").FullName) }
$library = @($sources | Where-Object { $_ -notlike '*\Program.cs' })
$tests = @((Get-ChildItem "$root\tests\*.cs" -Exclude Live.cs).FullName)
$failed = $false
if (Test-Path "$root\src\Program.cs") {
    & $csc /nologo /warn:4 /target:winexe "/out:$root\bin\claude-notifier.exe" $refs $sources
    if ($LASTEXITCODE) { $failed = $true }
}
& $csc /nologo /warn:4 /target:exe /main:Tests "/out:$root\bin\tests.exe" $refs $library "$root\plugin\plugin.cs" $tests
if ($LASTEXITCODE) { $failed = $true }
if ($failed) { 'BUILD FAILED'; exit 1 }
'build ok'
