# ==============================================================================
# SEMI SECS/GEM Equipment Automation Platform - Solution Scaffolding Script
# Target Framework: .NET 10.0 (Windows Desktop & Core Libraries)
# File: Init-EqpSolution.ps1
# ==============================================================================

[CmdletBinding()]
param(
    [string]$SolutionName = "EqpAutomationPlatform",
    [string]$TargetFramework = "net10.0",
    [switch]$ForceClean
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

function Invoke-DotNet {
    param(
        [Parameter(Mandatory = $true)]
        [string[]]$Arguments
    )
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Command failed (Exit Code $LASTEXITCODE): dotnet $($Arguments -join ' ')"
    }
}

# 0. Pre-flight SDK Validation & Anti-Residual Cleanup
Write-Host "Validating .NET 10.0 SDK environment..." -ForegroundColor Cyan
if (-not (Get-Command "dotnet" -ErrorAction SilentlyContinue)) {
    throw "The 'dotnet' CLI was not found in PATH. Please install the .NET 10.0 SDK first."
}

$ExistingItems = @(
    @(
        "$SolutionName.sln",
        "$SolutionName.slnx",
        "src",
        "tests"
    ) | Where-Object { Test-Path -LiteralPath $_ }
)

if ($ExistingItems.Count -gt 0) {
    if (-not $ForceClean) {
        $confirm = Read-Host "Existing solution artifacts found ($($ExistingItems -join ', ')). Purge and rebuild cleanly? (Y/N)"
        if ($confirm -notin @("Y", "y")) {
            Write-Host "Scaffolding aborted by user." -ForegroundColor Yellow
            return
        }
    }

    foreach ($item in $ExistingItems) {
        Get-ChildItem -Path $item -Recurse -Force -ErrorAction SilentlyContinue | ForEach-Object {
            if ($_.Attributes -band [System.IO.FileAttributes]::ReadOnly) {
                $_.Attributes = $_.Attributes -bxor [System.IO.FileAttributes]::ReadOnly
            }
        }
        Remove-Item -LiteralPath $item -Recurse -Force
    }
    Write-Host "Residual solution directories and files purged cleanly." -ForegroundColor Green
}

Write-Host "`nInitializing $SolutionName Solution ($TargetFramework)..." -ForegroundColor Cyan

# 1. Create Solution & Base Directory Structure
Invoke-DotNet -Arguments @("new", "sln", "-n", $SolutionName, "--format", "sln")
New-Item -ItemType Directory -Force -Path "src", "tests" | Out-Null

# 2. Create 6 Layered Projects
# Note: 'dotnet new wpf' and 'dotnet new winforms' require '-f net10.0' and automatically
# set <TargetFramework>net10.0-windows</TargetFramework> inside their .csproj files.
Write-Host "`nCreating layered projects..." -ForegroundColor Yellow

# 2.1 Pure Interfaces & Contracts Layer (Zero External Dependencies)
Invoke-DotNet -Arguments @("new", "classlib", "-n", "Eqp.Core.Abstractions", "-o", "src/Eqp.Core.Abstractions", "-f", $TargetFramework, "--no-restore")
Remove-Item "src/Eqp.Core.Abstractions/Class1.cs" -Force -ErrorAction SilentlyContinue

# 2.2 Core Software Control Business Engine Layer (Stateless, Options, Hosting)
Invoke-DotNet -Arguments @("new", "classlib", "-n", "Eqp.Core.Engine", "-o", "src/Eqp.Core.Engine", "-f", $TargetFramework, "--no-restore")
Remove-Item "src/Eqp.Core.Engine/Class1.cs" -Force -ErrorAction SilentlyContinue

# 2.3 Secs4Net Protocol Stack Adapter Layer
Invoke-DotNet -Arguments @("new", "classlib", "-n", "Eqp.Drivers.Secs4Net", "-o", "src/Eqp.Drivers.Secs4Net", "-f", $TargetFramework, "--no-restore")
Remove-Item "src/Eqp.Drivers.Secs4Net/Class1.cs" -Force -ErrorAction SilentlyContinue

# 2.4 WPF Desktop Presentation Layer
Invoke-DotNet -Arguments @("new", "wpf", "-n", "Eqp.Hmi.Wpf", "-o", "src/Eqp.Hmi.Wpf", "-f", $TargetFramework, "--no-restore")

# 2.5 WinForms Desktop Presentation Layer
Invoke-DotNet -Arguments @("new", "winforms", "-n", "Eqp.Hmi.WinForms", "-o", "src/Eqp.Hmi.WinForms", "-f", $TargetFramework, "--no-restore")

# 2.6 NUnit Unit & Integration Test Layer
Invoke-DotNet -Arguments @("new", "nunit", "-n", "Eqp.Core.Tests", "-o", "tests/Eqp.Core.Tests", "-f", $TargetFramework, "--no-restore")
Remove-Item "tests/Eqp.Core.Tests/UnitTest1.cs" -Force -ErrorAction SilentlyContinue

# 3. Add All Projects to the .sln Solution
Write-Host "`nAdding projects to $SolutionName.sln..." -ForegroundColor Yellow
Invoke-DotNet -Arguments @(
    "sln", "$SolutionName.sln", "add",
    "src/Eqp.Core.Abstractions/Eqp.Core.Abstractions.csproj",
    "src/Eqp.Core.Engine/Eqp.Core.Engine.csproj",
    "src/Eqp.Drivers.Secs4Net/Eqp.Drivers.Secs4Net.csproj",
    "src/Eqp.Hmi.Wpf/Eqp.Hmi.Wpf.csproj",
    "src/Eqp.Hmi.WinForms/Eqp.Hmi.WinForms.csproj",
    "tests/Eqp.Core.Tests/Eqp.Core.Tests.csproj"
)

# 4. Configure Strict Unidirectional Dependencies (Onion Architecture Dependency Inversion)
Write-Host "`nConfiguring project references..." -ForegroundColor Yellow

# Engine depends on Abstractions and Secs4Net (for DI extension registration)
Invoke-DotNet -Arguments @("add", "src/Eqp.Core.Engine/Eqp.Core.Engine.csproj", "reference", "src/Eqp.Core.Abstractions/Eqp.Core.Abstractions.csproj")
Invoke-DotNet -Arguments @("add", "src/Eqp.Core.Engine/Eqp.Core.Engine.csproj", "reference", "src/Eqp.Drivers.Secs4Net/Eqp.Drivers.Secs4Net.csproj")

# Secs4Net Adapter depends solely on Abstractions
Invoke-DotNet -Arguments @("add", "src/Eqp.Drivers.Secs4Net/Eqp.Drivers.Secs4Net.csproj", "reference", "src/Eqp.Core.Abstractions/Eqp.Core.Abstractions.csproj")

# WPF & WinForms Presentation Layers depend only on Engine and Abstractions
Invoke-DotNet -Arguments @("add", "src/Eqp.Hmi.Wpf/Eqp.Hmi.Wpf.csproj", "reference", "src/Eqp.Core.Engine/Eqp.Core.Engine.csproj", "src/Eqp.Core.Abstractions/Eqp.Core.Abstractions.csproj")
Invoke-DotNet -Arguments @("add", "src/Eqp.Hmi.WinForms/Eqp.Hmi.WinForms.csproj", "reference", "src/Eqp.Core.Engine/Eqp.Core.Engine.csproj", "src/Eqp.Core.Abstractions/Eqp.Core.Abstractions.csproj")

# NUnit Test Project depends on Engine and Abstractions
Invoke-DotNet -Arguments @("add", "tests/Eqp.Core.Tests/Eqp.Core.Tests.csproj", "reference", "src/Eqp.Core.Engine/Eqp.Core.Engine.csproj", "src/Eqp.Core.Abstractions/Eqp.Core.Abstractions.csproj")

# 5. Install Core NuGet Packages
Write-Host "`nInstalling NuGet packages..." -ForegroundColor Yellow

# Core.Engine dependencies: Stateless state machine, Hosting services, Options hot-reload & validation
Invoke-DotNet -Arguments @("add", "src/Eqp.Core.Engine/Eqp.Core.Engine.csproj", "package", "Stateless", "--no-restore")
Invoke-DotNet -Arguments @("add", "src/Eqp.Core.Engine/Eqp.Core.Engine.csproj", "package", "Microsoft.Extensions.Hosting.Abstractions", "--no-restore")
Invoke-DotNet -Arguments @("add", "src/Eqp.Core.Engine/Eqp.Core.Engine.csproj", "package", "Microsoft.Extensions.Options.ConfigurationExtensions", "--no-restore")
Invoke-DotNet -Arguments @("add", "src/Eqp.Core.Engine/Eqp.Core.Engine.csproj", "package", "Microsoft.Extensions.Options.DataAnnotations", "--no-restore")

# Drivers.Secs4Net dependencies: Secs4Net protocol stack
Invoke-DotNet -Arguments @("add", "src/Eqp.Drivers.Secs4Net/Eqp.Drivers.Secs4Net.csproj", "package", "Secs4Net", "--no-restore")

# WPF & WinForms dependencies: Generic Host & JSON configuration providers
Invoke-DotNet -Arguments @("add", "src/Eqp.Hmi.Wpf/Eqp.Hmi.Wpf.csproj", "package", "Microsoft.Extensions.Hosting", "--no-restore")
Invoke-DotNet -Arguments @("add", "src/Eqp.Hmi.WinForms/Eqp.Hmi.WinForms.csproj", "package", "Microsoft.Extensions.Hosting", "--no-restore")

# NUnit Test Project dependencies: Moq mocking framework
Invoke-DotNet -Arguments @("add", "tests/Eqp.Core.Tests/Eqp.Core.Tests.csproj", "package", "Moq", "--no-restore")

# 6. Scaffold Standard Internal Folder Hierarchies
Write-Host "`nScaffolding clean folder hierarchies..." -ForegroundColor Yellow

$FoldersToCreate = @(
    "src/Eqp.Core.Abstractions/Interfaces",
    "src/Eqp.Core.Abstractions/Models",
    "src/Eqp.Core.Abstractions/Commands",
    "src/Eqp.Core.Abstractions/Events",
    "src/Eqp.Core.Engine/Bus",
    "src/Eqp.Core.Engine/StateMachines",
    "src/Eqp.Core.Engine/Services",
    "src/Eqp.Core.Engine/Hosting",
    "src/Eqp.Core.Engine/DependencyInjection",
    "src/Eqp.Hmi.Wpf/ViewModels",
    "src/Eqp.Hmi.Wpf/Views",
    "src/Eqp.Hmi.Wpf/Config",
    "src/Eqp.Hmi.WinForms/Forms",
    "src/Eqp.Hmi.WinForms/Config",
    "tests/Eqp.Core.Tests/Mocks",
    "tests/Eqp.Core.Tests/Integration"
)

foreach ($folder in $FoldersToCreate) {
    New-Item -ItemType Directory -Force -Path $folder | Out-Null
}

# 7. Generate Default ECID Hot-Reload Configuration (gem_ecid.json) & Configure Output Copy
Write-Host "`nGenerating default gem_ecid.json configurations..." -ForegroundColor Yellow

$DefaultEcidJson = @"
{
  "DefaultCommState": 1,
  "EstablishCommunicationsTimeoutMs": 5000,
  "ProbeDownTimeoutMs": 3000
}
"@

Set-Content -Path "src/Eqp.Hmi.Wpf/Config/gem_ecid.json" -Value $DefaultEcidJson -Encoding UTF8
Set-Content -Path "src/Eqp.Hmi.WinForms/Config/gem_ecid.json" -Value $DefaultEcidJson -Encoding UTF8

$CopyConfigSnippet = @"
  <ItemGroup>
    <None Update="Config\gem_ecid.json">
      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>
    </None>
  </ItemGroup>
</Project>
"@

(Get-Content "src/Eqp.Hmi.Wpf/Eqp.Hmi.Wpf.csproj") -replace "</Project>", $CopyConfigSnippet | Set-Content "src/Eqp.Hmi.Wpf/Eqp.Hmi.Wpf.csproj" -Encoding UTF8
(Get-Content "src/Eqp.Hmi.WinForms/Eqp.Hmi.WinForms.csproj") -replace "</Project>", $CopyConfigSnippet | Set-Content "src/Eqp.Hmi.WinForms/Eqp.Hmi.WinForms.csproj" -Encoding UTF8

# 8. Restore Dependencies & Execute Initial Full Solution Build Verification
Write-Host "`nRestoring packages and building entire solution to verify dependencies..." -ForegroundColor Yellow
Invoke-DotNet -Arguments @("restore", "$SolutionName.sln")
Invoke-DotNet -Arguments @("build", "$SolutionName.sln", "--no-restore", "-c", "Debug")

Write-Host "`n[SUCCESS] Solution '$SolutionName.sln' created and built successfully!" -ForegroundColor Green
Write-Host "Next step: Open $SolutionName.sln in Visual Studio 2022/2026 and add the module classes into their respective folders." -ForegroundColor Cyan