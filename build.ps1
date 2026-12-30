# Builds into bin\ with the compiler that ships with Windows.
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$root = $PSScriptRoot
$refs = '/r:System.Web.Extensions.dll', '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll'
# Without $root, because csc splits this option at a comma, which the path may have.
$icons = 'grey', 'blue', 'yellow' | ForEach-Object { "/resource:icons\$_.ico,$_.ico" }
New-Item -ItemType Directory -Force "$root\bin" | Out-Null
$sources = @()
if (Test-Path "$root\src") { $sources = @((Get-ChildItem "$root\src\*.cs").FullName) }
$library = @($sources | Where-Object { $_ -notlike '*\Program.cs' })
$tests = @((Get-ChildItem "$root\tests\*.cs" -Exclude Live.cs).FullName)
$failed = $false
Push-Location $root        # for $icons
if (Test-Path "$root\src\Program.cs") {
    & $csc /nologo /warn:4 /target:winexe /platform:x64 "/out:$root\bin\claude-notifier.exe" "/win32icon:$root\icons\blue.ico" $icons $refs $sources
    if ($LASTEXITCODE) { $failed = $true }
}
# x64, not the default AnyCPU: its header says 32-bit, so COM waits for a 32-bit server and never
# sees the 64-bit process that runs.
& $csc /nologo /warn:4 /target:winexe /platform:x64 "/out:$root\bin\claude-notifier-plugin.exe" $refs "$root\plugin\plugin.cs" "$root\src\Version.cs"
if ($LASTEXITCODE) { $failed = $true }
& $csc /nologo /warn:4 /target:exe /main:Live "/out:$root\bin\live.exe" $refs "$root\tests\Live.cs" "$root\plugin\plugin.cs"
if ($LASTEXITCODE) { $failed = $true }
& $csc /nologo /warn:4 /target:exe /main:Tests "/out:$root\bin\tests.exe" $icons $refs $library "$root\plugin\plugin.cs" $tests
if ($LASTEXITCODE) { $failed = $true }
Pop-Location
if ($failed) { 'BUILD FAILED'; exit 1 }
'build ok'
