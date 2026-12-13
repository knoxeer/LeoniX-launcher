# Builds dist\LeoniX-Setup.exe: publishes the launcher and packs it into one installer.
# Uses the C# compiler that ships with Windows, so nothing extra has to be installed.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$work = Join-Path $env:TEMP ('leonix-setup-' + [Guid]::NewGuid().ToString('N'))
$app = Join-Path $work 'app'
$framework = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
New-Item -ItemType Directory -Force $app | Out-Null
try {
    dotnet publish "$root\LeoniX.csproj" -c Release -r win-x64 --self-contained true "-p:OutDir=$work\bin\" -p:DebugType=none -p:DebugSymbols=false "-p:PathMap=$root=/src" -o $app -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'The launcher did not build. Close LeoniX if it is running and try again.' }

    $csc = @("$framework\csc.exe", '/nologo', '/codepage:65001', '/target:winexe', '/platform:x64', '/optimize+', "/win32icon:$root\assets\logo.ico",
        "/resource:$root\assets\logo.png,logo.png",
        "/r:$framework\WPF\PresentationFramework.dll", "/r:$framework\WPF\PresentationCore.dll", "/r:$framework\WPF\WindowsBase.dll",
        '/r:System.Xaml.dll', '/r:System.Windows.Forms.dll', '/r:System.IO.Compression.dll', '/r:System.IO.Compression.FileSystem.dll',
        '/r:Microsoft.CSharp.dll', '/r:System.Core.dll')
    $compiler, $options = $csc

    # Without the payload the same program is the uninstaller; it ships inside the package.
    & $compiler $options "/out:$app\Uninstall.exe" "$root\Installer.cs"
    if ($LASTEXITCODE -ne 0) { throw 'The uninstaller did not compile.' }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($app, "$work\payload.zip", 'Optimal', $false)
    New-Item -ItemType Directory -Force "$root\dist" | Out-Null
    & $compiler $options "/resource:$work\payload.zip,payload.zip" "/out:$root\dist\LeoniX-Setup.exe" "$root\Installer.cs"
    if ($LASTEXITCODE -ne 0) { throw 'The installer did not compile.' }
    "Ready: $root\dist\LeoniX-Setup.exe ({0:N1} MB)" -f ((Get-Item "$root\dist\LeoniX-Setup.exe").Length / 1MB)
} finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
