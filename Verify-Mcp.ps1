[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Exe
)
$ErrorActionPreference = 'Stop'
$info = [Diagnostics.ProcessStartInfo]::new($Exe, '--mcp')
$info.UseShellExecute = $false
$info.CreateNoWindow = $true
$info.RedirectStandardInput = $true
$info.RedirectStandardOutput = $true
$info.RedirectStandardError = $true
$info.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
$info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
$client = [Diagnostics.Process]::Start($info)
function Send-Rpc([hashtable]$Frame) {
    $Frame.jsonrpc = '2.0'
    $client.StandardInput.WriteLine(($Frame | ConvertTo-Json -Depth 10 -Compress))
}
function Read-Rpc([int]$Seconds) {
    $read = $client.StandardOutput.ReadLineAsync()
    if (!$read.Wait($Seconds * 1000)) { throw 'MCP response deadline exceeded.' }
    if (!$read.Result) { throw 'MCP terminated before responding.' }
    $rpc = $read.Result | ConvertFrom-Json
    if ($rpc.error) { throw ('MCP error: ' + $rpc.error.message) }
    $rpc.result
}
try {
    Send-Rpc @{id=1; method='initialize'; params=@{protocolVersion='2025-11-25';capabilities=@{};clientInfo=@{name='pxl-smoke';version='1'}}}
    $init = Read-Rpc 8
    if ($init.serverInfo.name -ne 'pxl_presence') { throw 'Wrong server.' }
    Send-Rpc @{method='notifications/initialized'}
    Send-Rpc @{id=2;method='tools/list'}
    $tools = (Read-Rpc 8).tools.name
    if (($tools -join ',') -ne 'get_presence,notify,ask_user,force_call') { throw 'Unexpected tool list.' }
    Send-Rpc @{id=3;method='tools/call'; params=@{name='get_presence';arguments=@{}}}
    $presence = (Read-Rpc 12).structuredContent
    if (!$presence.status -or $presence.reason -eq 'Приложение в трее недоступно') { throw 'Tray did not return Windows presence.' }
    if ($presence.PSObject.Properties.Name -contains 'application') { throw 'The local app name was exposed through MCP.' }
    $screenResult = [ordered]@{ presence=$presence.status; lockKnown=($null -ne $presence.locked); idleKnown=($null -ne $presence.idleSeconds) }
    $screenResult | ConvertTo-Json -Compress
} finally {
    $client.StandardInput.Close()
    if (!$client.WaitForExit(5000)) { $client.Kill() }
    $client.Dispose()
}
