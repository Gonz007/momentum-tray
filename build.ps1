param([string]$OutputPath = (Join-Path $PSScriptRoot 'Momentum Tray.exe'))

$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$metadata = Join-Path $env:WINDIR 'System32\WinMetadata'
$facades = Join-Path $env:WINDIR 'Microsoft.NET\assembly\GAC_MSIL'
$outputFile = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)

Push-Location -LiteralPath $PSScriptRoot
try {
    $compilerArgs = @(
        '/nologo', '/codepage:65001', '/platform:x64', '/optimize+', '/target:winexe',
        "/out:$outputFile", '/win32icon:Momentum.ico', '/win32manifest:Momentum.manifest',
        '/reference:System.Drawing.dll', '/reference:System.Windows.Forms.dll', '/reference:System.Xaml.dll',
        "/reference:$framework\WPF\PresentationCore.dll", "/reference:$framework\WPF\PresentationFramework.dll",
        "/reference:$framework\WPF\WindowsBase.dll", '/resource:Panel.xaml,MomentumTray.Panel.xaml',
        '/resource:Strings\en.xaml,MomentumTray.Strings.en.xaml', '/resource:Strings\es.xaml,MomentumTray.Strings.es.xaml',
        "/reference:$framework\System.Runtime.WindowsRuntime.dll", "/reference:$metadata\Windows.UI.winmd",
        "/reference:$metadata\Windows.Foundation.winmd",
        "/reference:$facades\System.Runtime\v4.0_4.0.0.0__b03f5f7f11d50a3a\System.Runtime.dll",
        "/reference:$facades\System.Runtime.InteropServices.WindowsRuntime\v4.0_4.0.0.0__b03f5f7f11d50a3a\System.Runtime.InteropServices.WindowsRuntime.dll",
        'Appearance.cs', 'Bluetooth.cs', 'Headset.cs', 'Program.cs', 'UiText.cs'
    )
    & (Join-Path $framework 'csc.exe') @compilerArgs
    if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE." }
    Get-Item -LiteralPath $outputFile
}
finally {
    Pop-Location
}
