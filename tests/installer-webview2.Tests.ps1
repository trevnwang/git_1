$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
$source = Get-Content (Join-Path $repository 'installer.nsi') -Raw
$match = [regex]::Match($source, '(?ms)^Function \.onInit\r?\n.*?^FunctionEnd')
if (-not $match.Success) { throw 'Installer initialization function not found.' }
if ($match.Value -notmatch '(?m)^\s*SetRegView 32\s*$') {
    throw 'The installer must read the 32-bit registry view.'
}

$compiler = Join-Path ${env:ProgramFiles(x86)} 'NSIS\makensis.exe'
if (-not (Test-Path $compiler)) { throw "NSIS compiler not found: $compiler" }
$testDir = Join-Path ([System.IO.Path]::GetTempPath()) ("mbd-installer-test-" + [guid]::NewGuid())
New-Item -ItemType Directory -Path $testDir | Out-Null

try {
    $runtimeKey = 'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}'
    $cases = @(
        @{ Name = 'machine'; Machine = '157.0.4341.46'; User = ''; Warning = 0 },
        @{ Name = 'user'; Machine = ''; User = '157.0.4341.46'; Warning = 0 },
        @{ Name = 'both'; Machine = '157.0.4341.46'; User = '157.0.4341.46'; Warning = 0 },
        @{ Name = 'absent'; Machine = ''; User = ''; Warning = 1 },
        @{ Name = 'zero'; Machine = '0.0.0.0'; User = '0.0.0.0'; Warning = 1 },
        @{ Name = 'zero-machine-valid-user'; Machine = '0.0.0.0'; User = '157.0.4341.46'; Warning = 0 },
        @{ Name = 'valid-machine-zero-user'; Machine = '157.0.4341.46'; User = '0.0.0.0'; Warning = 0 }
    )

    foreach ($case in $cases) {
        $init = $match.Value
        $init = [regex]::Replace($init, '(?m)^(\s*)ReadRegStr (\$\d) (HKLM|HKCU) "([^"]+)" "([^"]+)"\s*$', {
            param($read)
            $value = ''
            if ($read.Groups[4].Value -eq $runtimeKey -and $read.Groups[5].Value -eq 'pv') {
                if ($read.Groups[3].Value -eq 'HKLM') { $value = $case.Machine }
                else { $value = $case.User }
            }
            return "$($read.Groups[1].Value)StrCpy $($read.Groups[2].Value) `"$value`""
        })
        $init = [regex]::Replace($init, '(?m)^\s*MessageBox MB_ICONEXCLAMATION\|MB_OK .*$', '  SetErrorLevel 1')
        $init = $init.Replace('Function .onInit', "Function .onInit`r`n  SetErrorLevel 0")
        $script = @"
Unicode true
!include "x64.nsh"
RequestExecutionLevel user
SilentInstall silent
OutFile "$testDir\$($case.Name).exe"
$init
Section
SectionEnd
"@
        $scriptPath = Join-Path $testDir "$($case.Name).nsi"
        Set-Content -Path $scriptPath -Value $script -Encoding UTF8
        & $compiler /V1 $scriptPath
        if ($LASTEXITCODE -ne 0) { throw "NSIS compilation failed for $($case.Name)." }
        $process = Start-Process -FilePath (Join-Path $testDir "$($case.Name).exe") -Wait -PassThru
        if ($process.ExitCode -ne $case.Warning) {
            throw "$($case.Name): expected warning=$($case.Warning), got exit code $($process.ExitCode)."
        }
        Write-Output "PASS $($case.Name)"
    }

    $init = [regex]::Replace($match.Value, '(?m)^\s*MessageBox MB_ICONEXCLAMATION\|MB_OK .*$', '  SetErrorLevel 1')
    $init = $init.Replace('Function .onInit', "Function .onInit`r`n  SetErrorLevel 0")
    $script = @"
Unicode true
!include "x64.nsh"
RequestExecutionLevel user
SilentInstall silent
OutFile "$testDir\actual.exe"
$init
Section
SectionEnd
"@
    $scriptPath = Join-Path $testDir 'actual.nsi'
    Set-Content -Path $scriptPath -Value $script -Encoding UTF8
    & $compiler /V1 $scriptPath
    if ($LASTEXITCODE -ne 0) { throw 'NSIS compilation failed for actual registry check.' }
    $installed = $false
    foreach ($hive in @([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryHive]::CurrentUser)) {
        $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey($hive, [Microsoft.Win32.RegistryView]::Registry32)
        $key = $base.OpenSubKey($runtimeKey)
        if ($key) {
            $version = $key.GetValue('pv')
            if ($version -is [string] -and $version -ne '' -and $version -ne '0.0.0.0') { $installed = $true }
            $key.Dispose()
        }
        $base.Dispose()
    }
    $process = Start-Process -FilePath (Join-Path $testDir 'actual.exe') -Wait -PassThru
    $expected = if ($installed) { 0 } else { 1 }
    if ($process.ExitCode -ne $expected) {
        throw "actual registry: expected warning=$expected, got exit code $($process.ExitCode)."
    }
    Write-Output "PASS actual registry"
}
finally {
    Remove-Item -LiteralPath $testDir -Recurse -Force
}
