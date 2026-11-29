# Unit checks for the Windows installer helper scripts, run on CI with Windows PowerShell 5.1 (the interpreter the installer uses):
#   powershell -NoProfile -File scripts/installer/e2e/ps-unit.ps1
# Parses every helper, runs single functions taken out of the scripts, and runs wait-ready.ps1 against a stand-in
# Get-CimInstance (set-acl.ps1 and firewall.ps1 are not executed). ASCII only.
$ErrorActionPreference = 'Stop'
$env:PSModulePath = (@([Environment]::GetEnvironmentVariable('PSModulePath', 'Machine'), (Join-Path $PSHOME 'Modules')) | Where-Object { $_ }) -join ';'
$Windows = Join-Path $PSScriptRoot '..\..\..\installer\windows'

$script:checks = 0
function Assert($Cond, [string]$Msg) { if (-not $Cond) { throw "FAIL: $Msg" }; $script:checks++; Write-Host "ok   $Msg" }
function Test-Throws([scriptblock]$Block) { try { & $Block | Out-Null; return $false } catch { return $true } }

# every helper parses
$asts = @{}
foreach ($name in @('set-acl.ps1', 'firewall.ps1', 'wait-ready.ps1')) {
  $tokens = $null; $errors = $null
  $asts[$name] = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $Windows $name), [ref]$tokens, [ref]$errors)
  Assert ($errors.Count -eq 0) "$name parses ($($errors -join '; '))"
}
function Get-FunctionText([string]$File, [string]$Name) {
  $f = $asts[$File].Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $Name }, $true)
  if ($null -eq $f) { throw "FAIL: function $Name not found in $File" }
  return [scriptblock]::Create($f.Extent.Text)
}

# firewall.ps1: only NetSecurity's "no rule with this name" counts as empty
. (Get-FunctionText 'firewall.ps1' 'Test-NoSuchRule')
$err = $null
try { Get-NetFirewallRule -DisplayName "fw-unit-$([guid]::NewGuid().ToString('N'))" -ErrorAction Stop | Out-Null } catch { $err = $_ }
Assert ($null -ne $err) 'querying a missing firewall rule raises an error'
Assert (Test-NoSuchRule $err) "the real no-match error is recognised ($($err.FullyQualifiedErrorId))"
$err = $null
try { & 'Get-FwNoSuchCommand' } catch { $err = $_ }
Assert ($null -ne $err -and -not (Test-NoSuchRule $err)) 'CommandNotFoundException is not an empty rule set'

# wait-ready.ps1: CIM timeouts come from the shared deadline (Left-Ms replaced, so no real clock is involved)
& {
  . (Get-FunctionText 'wait-ready.ps1' 'Left-Sec')
  function Left-Ms { $script:leftMs }
  foreach ($case in @(@(7300, 8), @(7000, 7), @(1, 1))) {
    $script:leftMs = $case[0]
    $sec = Left-Sec
    Assert ($sec -eq $case[1]) "$($case[0]) ms left -> timeout $($case[1]) s (got $sec)"
  }
  foreach ($ms in @(0, -5)) {
    $script:leftMs = $ms
    Assert (Test-Throws { Left-Sec }) "$ms ms left throws instead of giving a 0 (= default) timeout"
  }
}

# set-acl.ps1: "missing" and "cannot tell" differ; the native create call reports whether it created the directory
. (Get-FunctionText 'set-acl.ps1' 'Get-PathAttributes')
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("fw-unit-" + [guid]::NewGuid().ToString('N'))
$m = [regex]::Match((Get-Content -Raw (Join-Path $Windows 'set-acl.ps1')), '(?s)Add-Type -TypeDefinition @"\r?\n(.*?)\r?\n"@')
Assert $m.Success 'the C# helper is found in set-acl.ps1'
Add-Type -TypeDefinition $m.Groups[1].Value
$me = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$acl = New-Object Security.AccessControl.DirectorySecurity
$acl.SetSecurityDescriptorSddlForm("D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FA;;;$me)")
try {
  Assert ($null -eq (Get-PathAttributes $tmp)) 'a missing path has no attributes'
  Assert ($null -eq (Get-PathAttributes (Join-Path $tmp 'a\b'))) 'a path under a missing directory is missing too'
  Assert ([FwLinks]::CreateNew($tmp, $acl.GetSecurityDescriptorBinaryForm())) 'CreateNew creates a new directory'
  Assert ((Get-Acl -LiteralPath $tmp).AreAccessRulesProtected) 'CreateNew applies the protected DACL'
  Assert (-not [FwLinks]::CreateNew($tmp, $acl.GetSecurityDescriptorBinaryForm())) 'CreateNew reports an existing directory'
  Assert (Test-Throws { [FwLinks]::CreateNew((Join-Path $tmp 'x\y'), $acl.GetSecurityDescriptorBinaryForm()) }) 'CreateNew throws on any other failure'
  Assert (((Get-PathAttributes $tmp) -band [IO.FileAttributes]::Directory) -ne 0) 'a directory is reported as a directory'
  Set-Content -LiteralPath (Join-Path $tmp 'f.txt') -Value 'x'
  Assert (((Get-PathAttributes (Join-Path $tmp 'f.txt')) -band [IO.FileAttributes]::Directory) -eq 0) 'a file is not a directory'
  Assert (Test-Throws { Get-PathAttributes 'C:\fw|unit' }) 'a path that cannot be inspected throws (it is not "missing")'
} finally {
  if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force }
}
# set-acl.ps1: a failing ACL read is an internal error on a tree this run created (exit 1) and a refusal on an existing one (exit 2)
& {
  . (Get-FunctionText 'set-acl.ps1' 'Reject')
  . (Get-FunctionText 'set-acl.ps1' 'Fail')
  . (Get-FunctionText 'set-acl.ps1' 'Read-Acl')
  function Get-Acl { throw 'simulated ACL read failure' }
  foreach ($existing in @($false, $true)) {
    $script:existing = $existing; $script:rejected = $false; $message = ''
    try { Read-Acl 'C:\fw-unit' | Out-Null } catch { $message = $_.Exception.Message }
    Assert ($message -like 'cannot read permissions*simulated*' -and $script:rejected -eq $existing) "first ACL read failure, existing=$existing -> refusal=$existing"
  }
}

# wait-ready.ps1 as a whole with failing CIM queries: the stand-in records the timeout each query was given and fails at once (it does not
# wait that long), so the checks are on the values, not on how fast the machine is. The 15 s limit only catches a run that never ends.
# This does not show that real CIM honours the timeout.
foreach ($failing in @('Win32_Service', 'MSFT_NetTCPConnection')) {
  $log = Join-Path ([IO.Path]::GetTempPath()) ("fw-unit-" + [guid]::NewGuid().ToString('N') + '.log')
  $calls = New-Object System.Collections.ArrayList
  $watch = [Diagnostics.Stopwatch]::StartNew()
  & {
    function Get-CimInstance {
      [CmdletBinding()] param($ClassName, $Namespace, $Filter, $OperationTimeoutSec)
      [void]$calls.Add([pscustomobject]@{ Class = $ClassName; Timeout = $OperationTimeoutSec })
      if ($ClassName -ne $failing) { return [pscustomobject]@{ ProcessId = 4242 } }
      throw "simulated timeout of $ClassName"
    }
    & (Join-Path $Windows 'wait-ready.ps1') -Port 1 -TimeoutSeconds 3 -LogFile $log
  }
  $code = $LASTEXITCODE
  $watch.Stop()
  $text = Get-Content -Raw -LiteralPath $log
  Remove-Item -LiteralPath $log -Force
  Assert ($code -eq 1 -and $text -like "*simulated timeout of $failing*") "failing $failing query: not ready, reason reported"
  Assert (@($calls | Where-Object { $_.Class -eq $failing }).Count -ge 1) "the $failing query was made"
  $bad = @($calls | Where-Object { $null -eq $_.Timeout -or $_.Timeout -lt 1 -or $_.Timeout -gt 3 })
  Assert ($bad.Count -eq 0) "every query got the time left as its timeout ($(@($calls | ForEach-Object { "$($_.Class)=$($_.Timeout)" }) -join ' '))"
  $grew = $false
  for ($i = 1; $i -lt $calls.Count; $i++) { if ($calls[$i].Timeout -gt $calls[$i - 1].Timeout) { $grew = $true } }
  Assert (-not $grew) "the timeouts of the $failing run never grow (one shared deadline)"
  Assert ($watch.Elapsed.TotalSeconds -lt 15) "the $failing run ends (took $([Math]::Round($watch.Elapsed.TotalSeconds, 1)) s, deadline 3 s)"
}
Write-Host "ps-unit: $script:checks checks passed"
$global:LASTEXITCODE = 0
exit 0
