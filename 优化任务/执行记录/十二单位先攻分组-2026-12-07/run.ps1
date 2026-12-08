$ErrorActionPreference = 'Stop'
Add-Type -Path (Join-Path $PSScriptRoot 'InitiativeBench.cs') -CompilerOptions '/optimize+'
[InitiativeBench]::Run() | ConvertTo-Json -Depth 6
