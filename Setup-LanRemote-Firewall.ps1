#Requires -RunAsAdministrator
param([string]$RunId)
$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($RunId)) { $RunId = 'manual' }

$logDirectory = Join-Path $env:ProgramData 'LanRemote'
$logPath = Join-Path $logDirectory 'firewall-setup.log'

try {
    New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
    [System.IO.File]::WriteAllText($logPath, "RunId=$RunId`r`nStarting firewall configuration.`r`n")

    $appPath = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'LanRemote.exe'))
    if (-not (Test-Path -LiteralPath $appPath -PathType Leaf)) {
        throw "Executable not found: $appPath"
    }

    # Remove only rules owned by this exact executable path.
    Get-NetFirewallRule -DisplayName 'LanRemote' -ErrorAction SilentlyContinue | ForEach-Object {
        $rule = $_
        $program = ($rule | Get-NetFirewallApplicationFilter).Program
        if ($program -and [string]::Equals([System.IO.Path]::GetFullPath($program), $appPath, [System.StringComparison]::OrdinalIgnoreCase)) {
            Remove-NetFirewallRule -InputObject $rule
        }
    }

    Get-NetFirewallRule -DisplayName 'LanRemote LAN Discovery', 'LanRemote Secure Control' -ErrorAction SilentlyContinue | ForEach-Object {
        $rule = $_
        $program = ($rule | Get-NetFirewallApplicationFilter).Program
        if ($program -and [string]::Equals([System.IO.Path]::GetFullPath($program), $appPath, [System.StringComparison]::OrdinalIgnoreCase)) {
            Remove-NetFirewallRule -InputObject $rule
        }
    }

    $allowedRemoteRanges = @('LocalSubnet', '10.0.0.0/8', '172.16.0.0/12', '192.168.0.0/16')

    New-NetFirewallRule -DisplayName 'LanRemote LAN Discovery' `
        -Direction Inbound -Action Allow -Program $appPath -Profile Private,Public `
        -Protocol UDP -LocalPort 39517 -RemoteAddress $allowedRemoteRanges | Out-Null

    New-NetFirewallRule -DisplayName 'LanRemote Secure Control' `
        -Direction Inbound -Action Allow -Program $appPath -Profile Private,Public `
        -Protocol TCP -LocalPort 39518 -RemoteAddress $allowedRemoteRanges | Out-Null

    function Normalize-RemoteAddressToken([string]$token) {
        switch ($token.Trim().ToLowerInvariant()) {
            'localsubnet' { return 'localsubnet' }
            '10.0.0.0/8' { return '10.0.0.0/8' }
            '10.0.0.0/255.0.0.0' { return '10.0.0.0/8' }
            '10.0.0.0-10.255.255.255' { return '10.0.0.0/8' }
            '172.16.0.0/12' { return '172.16.0.0/12' }
            '172.16.0.0/255.240.0.0' { return '172.16.0.0/12' }
            '172.16.0.0-172.31.255.255' { return '172.16.0.0/12' }
            '192.168.0.0/16' { return '192.168.0.0/16' }
            '192.168.0.0/255.255.0.0' { return '192.168.0.0/16' }
            '192.168.0.0-192.168.255.255' { return '192.168.0.0/16' }
            default { return "unexpected:$token" }
        }
    }

    # Verify the exact COM properties that the app checks before it starts discovery.
    $policy = New-Object -ComObject HNetCfg.FwPolicy2
    $discoveryRuleCount = 0
    $controlRuleCount = 0
    $legacyBroadRuleFound = $false
    $invalidReservedRuleFound = $false
    foreach ($rule in $policy.Rules) {
        if (-not [string]::Equals([string]$rule.ApplicationName, $appPath, [System.StringComparison]::OrdinalIgnoreCase)) {
            continue
        }

        if ([string]$rule.Name -eq 'LanRemote') {
            $legacyBroadRuleFound = $true
        }

        $isDiscoveryRule = [string]$rule.Name -eq 'LanRemote LAN Discovery'
        $isControlRule = [string]$rule.Name -eq 'LanRemote Secure Control'
        if (-not $isDiscoveryRule -and -not $isControlRule) {
            continue
        }

        $isInboundAllow = [bool]$rule.Enabled -and ([int]$rule.Direction -eq 1) -and ([int]$rule.Action -eq 1)
        $isBothProfiles = [int]$rule.Profiles -eq 6
        $addresses = @(([string]$rule.RemoteAddresses -split ',') | ForEach-Object { $_.Trim() } | Where-Object { $_ } | ForEach-Object { Normalize-RemoteAddressToken $_ })
        $ports = @(([string]$rule.LocalPorts -split ',') | ForEach-Object { $_.Trim() } | Where-Object { $_ })
        $isPrivateLanOnly = (
            (@($addresses | Where-Object { $_ -like 'unexpected:*' }).Count -eq 0) -and
            ($addresses -contains 'localsubnet') -and
            ($addresses -contains '10.0.0.0/8') -and
            ($addresses -contains '172.16.0.0/12') -and
            ($addresses -contains '192.168.0.0/16')
        )
        $isExactAllowRule = $isInboundAllow -and $isBothProfiles -and $isPrivateLanOnly

        if ($isDiscoveryRule) {
            if ($isExactAllowRule -and [int]$rule.Protocol -eq 17 -and $ports.Count -eq 1 -and $ports[0] -eq '39517') {
                $discoveryRuleCount++
            } else {
                $invalidReservedRuleFound = $true
            }
        } else {
            if ($isExactAllowRule -and [int]$rule.Protocol -eq 6 -and $ports.Count -eq 1 -and $ports[0] -eq '39518') {
                $controlRuleCount++
            } else {
                $invalidReservedRuleFound = $true
            }
        }
    }

    if ($discoveryRuleCount -ne 1 -or $controlRuleCount -ne 1 -or $legacyBroadRuleFound -or $invalidReservedRuleFound) {
        throw "Firewall rule verification failed (discoveryRules=$discoveryRuleCount, controlRules=$controlRuleCount, legacyRule=$legacyBroadRuleFound, invalidReservedRule=$invalidReservedRuleFound)."
    }

    [System.IO.File]::AppendAllText($logPath, "RunId=$RunId`r`nConfigured and verified: $appPath; UDP 39517 and TCP 39518; LocalSubnet + RFC1918 private networks.`r`n")
    Write-Host 'Configured and verified: Private/Public profile rules allow LocalSubnet and RFC1918 private subnets.' -ForegroundColor Green
    exit 0
}
catch {
    $details = ($_ | Out-String).Trim()
    try { [System.IO.File]::AppendAllText($logPath, "Configuration failed: $details`r`n") } catch { }
    [Console]::Error.WriteLine($details)
    exit 1
}
