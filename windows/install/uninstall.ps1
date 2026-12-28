#requires -Version 5.1
param(
    [string]$InstallDir,
    [switch]$RemoveData,
    [switch]$Test
)

$ErrorActionPreference = 'Stop'
$appName = 'AgentsSessionHopper'
$currentVersion = 'Software\Microsoft\Windows\CurrentVersion'
$pathComparison = [StringComparison]::OrdinalIgnoreCase

function Get-InstalledAppProcess {
    Get-Process -Name $appName -ErrorAction SilentlyContinue | Where-Object {
        try { $exe = $_.Path } catch { return $false }
        [string]::Equals($exe, $appExe, $pathComparison)
    }
}

function Stop-InstalledApp {
    if (-not (Get-InstalledAppProcess)) { return }
    Start-Process -FilePath $appExe -ArgumentList '--quit' -WorkingDirectory $install
    $timer = [Diagnostics.Stopwatch]::StartNew()
    # It may be moving conversations into a shared folder: it is never cut off.
    $said = $false
    while (Get-InstalledAppProcess) {
        if (-not $said -and $timer.ElapsedMilliseconds -gt 5000) {
            Write-Output "$appName is finishing its work..."
            $said = $true
        }
        if ($timer.ElapsedMilliseconds -gt 600000) { throw "$appName did not close. Quit it from its icon in the taskbar, then try again." }
        Start-Sleep -Milliseconds 100
    }
}

function Get-ProgramItems([string]$folder) {
    foreach ($item in Get-ChildItem -LiteralPath $folder -Force) {
        if ($folder -eq $install -and $item.Name -in @('shim', '.install.lock')) { continue }
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Unexpected link in the install folder: $($item.FullName)"
        }
        $item
        if ($item.PSIsContainer) { Get-ProgramItems $item.FullName }
    }
}

# Explorer and the search index open a shortcut for a moment.
function Invoke-WithRetry([scriptblock]$action) {
    for ($try = 1; ; $try++) {
        try { & $action; return } catch { if ($try -ge 20) { throw } }
        Start-Sleep -Milliseconds 250
    }
}

function Remove-ShellSetup {
    $ErrorActionPreference = 'Continue'
    $PSNativeCommandUseErrorActionPreference = $false
    $global:LASTEXITCODE = -1  # a program writes its code to the global one
    $said = & $cli __uninstall 2>&1 | Out-String
    if ($global:LASTEXITCODE -ne 0) {
        if ($said.Trim()) { throw $said.Trim() }
        throw "sessionhopper.exe exited with code $global:LASTEXITCODE."
    }
    if ($said.Trim()) { Write-Output $said.TrimEnd() }
}

$lock = $null
$pause = $false
$run = $null
$runRemoved = $false
$shortcutRemoved = $false
$committed = $false
$oldFiles = @{}
$rollbackErrors = [Collections.Generic.List[string]]::new()
try {
    if (-not $InstallDir) {
        if ($Test) { throw 'Specify a test folder with -InstallDir.' }
        $InstallDir = Join-Path $env:LOCALAPPDATA "Programs/$appName"
    }
    $install = [IO.Path]::GetFullPath($InstallDir).TrimEnd([IO.Path]::DirectorySeparatorChar)
    $installPrefix = $install + [IO.Path]::DirectorySeparatorChar
    if ($installPrefix -eq [IO.Path]::GetPathRoot($installPrefix)) {
        throw 'Specify the AgentsSessionHopper program folder.'
    }
    $appExe = Join-Path $install "$appName.exe"
    $cli = Join-Path $install 'sessionhopper.exe'
    $uninstaller = Join-Path $install 'uninstall.ps1'
    $lockPath = "$install.lock"
    $lockFolder = [IO.Directory]::GetParent($install).FullName
    if ($Test) {
        $lockPath = Join-Path $install '.install.lock'
        $lockFolder = $install
    }
    if ([IO.Directory]::Exists($install) -and
        ([IO.DirectoryInfo]::new($install).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Use an install folder that is not a link.'
    }
    if ([IO.Directory]::Exists($lockFolder)) {
        $lock = [IO.FileStream]::new($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite,
            [IO.FileShare]::None, 1, [IO.FileOptions]::DeleteOnClose)
    }

    $files = @()
    $dirs = @()
    if ([IO.Directory]::Exists($install)) {
        $items = @(Get-ProgramItems $install)
        $files = @($items | Where-Object { -not $_.PSIsContainer })
        # Only what the installer put there. The folders go when nothing is left in them.
        $list = Join-Path $install 'installed-files.txt'
        if ([IO.File]::Exists($list)) {
            $ours = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            foreach ($name in [IO.File]::ReadAllLines($list)) { [void]$ours.Add((Join-Path $install $name)) }
            $files = @($files | Where-Object { $ours.Contains(($_.FullName -replace '\.old-[0-9]+$', '')) })
        }
        $dirs = @($items | Where-Object PSIsContainer | Sort-Object FullName -Descending | ForEach-Object FullName)
        if (-not [IO.File]::Exists($appExe) -and -not [IO.File]::Exists($uninstaller) -and
            ($files | Where-Object Name -NotMatch '\.old-[0-9]+$')) {
            throw 'Specify the AgentsSessionHopper program folder.'
        }
    }

    if (-not $Test) { Stop-InstalledApp }
    # A test does this only with folders of its own.
    if ([IO.File]::Exists($cli) -and (-not $Test -or ($env:SESSIONHOPPER_HOME -and $env:SESSIONHOPPER_STATE_DIR))) {
        try {
            Remove-ShellSetup
        } catch {
            # Only the program can put the rest back: it stays until that worked.
            $pause = -not [Console]::IsInputRedirected
            throw "your terminals or Claude Code's hooks could not be put back, so nothing was removed. Fix this, then uninstall again.`n$($_.Exception.Message)"
        }
        # No terminal uses the names any more; `shell link-shim` alone also made them.
        $shim = Join-Path $install 'shim'
        if ([IO.Directory]::Exists($shim) -and
            -not ([IO.DirectoryInfo]::new($shim).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            $files += @(Get-ChildItem -LiteralPath $shim -File -Force)
            $dirs += $shim
        }
    }
    if (-not $Test) {

        $run = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey("$currentVersion\Run", $true)
        if ($run -and $appName -in $run.GetValueNames()) {
            $oldRun = $run.GetValue($appName, $null, 'DoNotExpandEnvironmentNames')
            $oldRunKind = $run.GetValueKind($appName)
            $run.DeleteValue($appName, $false)
            $runRemoved = $true
        }

        $shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) "$appName.lnk"
        if ([IO.File]::Exists($shortcut)) {
            $oldShortcut = [IO.File]::ReadAllBytes($shortcut)
            Invoke-WithRetry { [IO.File]::Delete($shortcut) }
            $shortcutRemoved = $true
        }
    }

    # Keep the files restorable until every original name has been retired.
    $number = [DateTime]::UtcNow.Ticks
    foreach ($file in $files) {
        if ($file.Name -match '\.old-[0-9]+$') { continue }
        do {
            $backup = $file.FullName + '.old-' + $number
            $number++
        } while (Test-Path -LiteralPath $backup)
        [IO.File]::Move($file.FullName, $backup)
        $oldFiles[$file.FullName] = $backup
    }
    if (-not $Test) {
        [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKey("$currentVersion\Uninstall\$appName", $false)
    }
    $committed = $true
} catch {
    $failure = $_.Exception.Message
    foreach ($path in $oldFiles.Keys) {
        try { [IO.File]::Move($oldFiles[$path], $path) } catch { $rollbackErrors.Add($_.Exception.Message) }
    }
    if ($shortcutRemoved) {
        try { Invoke-WithRetry { [IO.File]::WriteAllBytes($shortcut, $oldShortcut) } } catch { $rollbackErrors.Add($_.Exception.Message) }
    }
    if ($runRemoved) {
        try { $run.SetValue($appName, $oldRun, $oldRunKind) } catch { $rollbackErrors.Add($_.Exception.Message) }
    }
    [Console]::Error.WriteLine("Uninstall failed: $failure")
    if ($rollbackErrors.Count) {
        [Console]::Error.WriteLine('Restore failed: ' + ($rollbackErrors -join '; '))
    }
    exit 1
} finally {
    if ($run) { $run.Dispose() }
    if (-not $committed) {
        if ($lock) { $lock.Dispose() }
        if ($pause) { [void](Read-Host 'Press Enter to close') }
    }
}

try {
    $backups = @($oldFiles.Values) + @($files | Where-Object Name -Match '\.old-[0-9]+$' | ForEach-Object FullName)
    $filesInUse = $false
    foreach ($file in $backups) {
        try { [IO.File]::Delete($file) } catch { $filesInUse = $true }
    }
    if ($filesInUse) {
        Write-Warning "Some program files remain in $install. Close the sessions using them and run the uninstaller again."
    }
    foreach ($dir in $dirs) {
        if (-not (Get-ChildItem -LiteralPath $dir -Force | Select-Object -First 1)) {
            [IO.Directory]::Delete($dir)
        }
    }
    if ($Test -and $lock) {
        $lock.Dispose()
        $lock = $null
    }
    if ([IO.Directory]::Exists($install) -and
        -not (Get-ChildItem -LiteralPath $install -Force | Select-Object -First 1)) {
        [IO.Directory]::Delete($install)
    }

    Write-Output "$appName uninstalled."
    Write-Output 'If you gave VS Code (Claude Process Wrapper), JetBrains or another tool the path of this program, take it out there.'
    Write-Output 'What belongs to Claude Code stays: profile folders you added, a shared history with its backups, and the plugin.'
    if ($RemoveData -and -not $Test) {
        $data = Join-Path $env:LOCALAPPDATA $appName
        if ([IO.Directory]::Exists($data)) { [IO.Directory]::Delete($data, $true) }
        Write-Output 'App data removed.'
    } else {
        Write-Output 'App data kept.'
    }
} catch {
    [Console]::Error.WriteLine("Uninstall cleanup failed: $($_.Exception.Message)")
    exit 1
} finally {
    if ($lock) { $lock.Dispose() }
    if ($pause) { [void](Read-Host 'Press Enter to close') }
}
