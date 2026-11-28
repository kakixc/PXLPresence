[CmdletBinding()]
param([switch]$SkipCredentialImport, [switch]$ClaudeCode, [switch]$Cursor)

$ErrorActionPreference = 'Stop'
$installRoot = Join-Path $env:LOCALAPPDATA 'PXL Presence'
$installApp = Join-Path $installRoot 'app'
$sourceApp = Join-Path $PSScriptRoot 'app'
$exe = Join-Path $installApp 'PXLPresence.exe'
$codexHome = if ($env:CODEX_HOME) { $env:CODEX_HOME } else { Join-Path $env:USERPROFILE '.codex' }
$configPath = Join-Path $codexHome 'config.toml'
$agentsPath = Join-Path $codexHome 'AGENTS.md'
$marker = '<!-- PXL Presence instructions -->'

function Add-TextOnly([string]$Path, [string]$Text) {
    $encoding = [System.Text.UTF8Encoding]::new($false, $true)
    if (Test-Path -LiteralPath $Path) {
        $bytes = [IO.File]::ReadAllBytes($Path)
        if ($bytes.Length -ge 2 -and $bytes[0] -eq 255 -and $bytes[1] -eq 254) {
            if ($bytes.Length -ge 4 -and $bytes[2] -eq 0 -and $bytes[3] -eq 0) { $encoding = [Text.UTF32Encoding]::new($false, $false) }
            else { $encoding = [Text.UnicodeEncoding]::new($false, $false) }
        } elseif ($bytes.Length -ge 2 -and $bytes[0] -eq 254 -and $bytes[1] -eq 255) {
            $encoding = [Text.UnicodeEncoding]::new($true, $false)
        } elseif ($bytes.Length -ge 4 -and $bytes[0] -eq 0 -and $bytes[1] -eq 0 -and $bytes[2] -eq 254 -and $bytes[3] -eq 255) {
            $encoding = [Text.UTF32Encoding]::new($true, $false)
        }
    }
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Append, [IO.FileAccess]::Write, [IO.FileShare]::Read)
    try {
        $payload = $encoding.GetBytes($Text)
        $stream.Write($payload, 0, $payload.Length)
    } finally { $stream.Dispose() }
}

if (!(Test-Path -LiteralPath (Join-Path $sourceApp 'PXLPresence.exe'))) {
    throw 'App files are missing. Extract the entire release folder before installing.'
}
$null = New-Item -ItemType Directory -Path $installApp, $codexHome -Force
$running = Get-Process PXLPresence -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }
if ($running) {
    $incoming = (Get-FileHash -LiteralPath (Join-Path $sourceApp 'PXLPresence.dll')).Hash
    $installed = (Get-FileHash -LiteralPath (Join-Path $installApp 'PXLPresence.dll')).Hash
    if ($installed -ne $incoming) { throw 'Close PXL Presence from its tray menu, then run the installer again.' }
} else {
    Get-ChildItem -LiteralPath $sourceApp -File | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $installApp -Force
    }
}

$newline = [Environment]::NewLine
$configResult = Start-Process -FilePath $exe -ArgumentList ('--configure-codex "{0}"' -f $configPath) -WindowStyle Hidden -PassThru -Wait
switch ($configResult.ExitCode) {
    0  { Write-Host 'Existing PXL Presence MCP entry retained.' }
    10 { Write-Host 'Codex MCP entry added. The previous config is saved alongside config.toml.' }
    11 { Write-Host 'Codex config created.' }
    default { throw 'Codex config update stopped. The existing TOML was not modified.' }
}

$instructions = @'
<!-- PXL Presence instructions -->
## PXL Presence

- Use Codex chat when status is Active or DND. For Away, use PXL Presence for phone contact. For Idle, Watching or Gaming, let PXL Presence prefer text. For Unknown, prefer chat and use MCP for important contact only.
- Call pxl_presence.notify for an important update or pxl_presence.ask_user for a real blocker. Supply a unique ID per request and reuse it when checking the same request. Let MCP choose the channel, wait and apply call rules. Use get_presence for diagnosis.
- On use_chat, ask in Codex. Use only an explicit authorized answer. A timeout, missed call, unclear answer or error leaves dependent work pending. Call force_call only at the user's explicit request.
<!-- End PXL Presence instructions -->
'@
$globalInstructions = if (Test-Path -LiteralPath $agentsPath) { Get-Content -LiteralPath $agentsPath -Raw } else { '' }
if (!$globalInstructions -or !$globalInstructions.Contains($marker)) {
    Add-TextOnly $agentsPath ($newline * 2 + $instructions + $newline)
}

if (!$SkipCredentialImport) {
    $import = Start-Process -FilePath $exe -ArgumentList '--import-agentring' -WindowStyle Hidden -PassThru -Wait
    if ($import.ExitCode -ne 0) { Write-Host 'Enter the AgentRing key in PXL Presence settings if needed.' }
}

$programs = [Environment]::GetFolderPath([Environment+SpecialFolder]::Programs)
if ($programs) {
    $shortcutPath = Join-Path $programs 'PXL Presence.lnk'
    $shortcut = (New-Object -ComObject WScript.Shell).CreateShortcut($shortcutPath)
    if (!$shortcut.TargetPath -or $shortcut.TargetPath -eq $exe) {
        $shortcut.TargetPath = $exe
        $shortcut.Arguments = '--show'
        $shortcut.WorkingDirectory = $installApp
        $shortcut.IconLocation = "$exe,0"
        $shortcut.Save()
    }
}

if (!$running) {
    $launchInfo = [Diagnostics.ProcessStartInfo]::new($exe, '--tray')
    $launchInfo.UseShellExecute = $false
    $launchInfo.CreateNoWindow = $true
    [Diagnostics.Process]::Start($launchInfo).Dispose()
}
if ($ClaudeCode) {
    $claudeExe = Get-Command claude -ErrorAction Stop
    & $claudeExe.Source mcp get pxl_presence 2>$null | Out-Null
    if ($LASTEXITCODE -eq 0) {
        Write-Host 'Existing Claude Code MCP entry retained.'
    } else {
        & $claudeExe.Source mcp add --scope user --transport stdio pxl_presence -- $exe --mcp | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Claude Code did not register PXL Presence.' }
        Write-Host 'PXL Presence registered for Claude Code.'
    }
}
if ($Cursor) {
    $cursorDir = Join-Path $env:USERPROFILE '.cursor'
    $null = New-Item -ItemType Directory -Path $cursorDir -Force
    $cursorConfig = Join-Path $cursorDir 'mcp.json'
    $cursorResult = Start-Process -FilePath $exe -ArgumentList ('--configure-cursor "{0}"' -f $cursorConfig) -WindowStyle Hidden -PassThru -Wait
    switch ($cursorResult.ExitCode) {
        0  { Write-Host 'Existing Cursor MCP entry retained.' }
        10 { Write-Host 'PXL Presence registered for Cursor. Previous mcp.json saved alongside it.' }
        11 { Write-Host 'PXL Presence registered for Cursor.' }
        default { throw 'Unable to validate or update Cursor MCP configuration.' }
    }
}
Write-Host "App: $exe"
Write-Host "Data: $(Join-Path $installRoot 'data')"
Write-Host 'Restart Codex or start a new session to load the MCP and global instructions.'
