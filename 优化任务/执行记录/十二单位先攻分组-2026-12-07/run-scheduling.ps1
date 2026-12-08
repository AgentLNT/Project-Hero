param([ValidateSet('default','efficient','capped')][string]$Worker)
$ErrorActionPreference = 'Stop'
if ($Worker) {
    Add-Type -Path (Join-Path $PSScriptRoot 'ProcessScheduling.cs') -CompilerOptions '/optimize+'
    Add-Type -Path (Join-Path $PSScriptRoot 'InitiativeBench.cs') -CompilerOptions '/optimize+'
    $process = Get-Process -Id $PID
    $cpu = $null
    $limit = $null
    if ($Worker -ne 'default') { $cpu = [ProcessScheduling]::PinToEfficientCpu($process) }
    if ($Worker -eq 'capped') { $limit = [ProcessScheduling]::ApplyTwoPercentJob($process) }
    try {
        $data = [InitiativeBench]::Run()
        [ordered]@{
            profile = $Worker
            affinity = $process.ProcessorAffinity.ToInt64()
            logicalProcessor = $cpu.Item1
            efficiencyClass = $cpu.Item2
            capPercent = if ($limit) { 2 } else { $null }
            report = $data
        } | ConvertTo-Json -Depth 10
    } finally {
        if ($limit) { $limit.Dispose() }
    }
    return
}

$shellPath = (Get-Process -Id $PID).Path
$oldTiering = $env:DOTNET_TieredCompilation
$env:DOTNET_TieredCompilation = '0'
try {
    $profiles = @('default','efficient','capped')
    $runs = @(for ($repeat = 0; $repeat -lt 3; $repeat++) {
        for ($offset = 0; $offset -lt 3; $offset++) {
            $mode = $profiles[($repeat + $offset) % 3]
            $raw = & $shellPath -NoProfile -File $PSCommandPath -Worker $mode
            if ($LASTEXITCODE -ne 0) { throw "Failed to measure $mode" }
            $raw | Out-String | ConvertFrom-Json
        }
    })
    $runs | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $PSScriptRoot 'scheduling-result.json')
} finally {
    $env:DOTNET_TieredCompilation = $oldTiering
}
