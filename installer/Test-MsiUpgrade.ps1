#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $PreviousMsi,
    [Parameter(Mandatory)] [string] $UpgradeMsi,
    [switch] $KeepExistingData
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$name = 'SqlWorkbay'
$productName = 'SQL Workbay'
$legacyName = 'OpenSQLManagementStudio'
$local = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
if (!$local) { throw 'Windows did not provide a LocalAppData folder.' }
$application = Join-Path $local "Programs/$name"
$dataRoot = Join-Path $local $name
$programs = [Environment]::GetFolderPath([Environment+SpecialFolder]::Programs)
$shortcut = Join-Path $programs "$productName.lnk"
$runId = [guid]::NewGuid().ToString('N')
$logDirectory = [IO.Directory]::CreateDirectory((Join-Path $PSScriptRoot "../artifacts/msi-test-$runId")).FullName
$previous = (Resolve-Path -LiteralPath $PreviousMsi).Path
$upgrade = (Resolve-Path -LiteralPath $UpgradeMsi).Path
$installer = New-Object -ComObject WindowsInstaller.Installer

function Read-MsiProperties([string] $Asset) {
    $database = $installer.OpenDatabase($Asset, 0)
    $view = $database.OpenView('SELECT `Property`, `Value` FROM `Property`')
    [void] $view.Execute()
    $properties = @{}
    while ($record = $view.Fetch()) { $properties[$record.StringData(1)] = $record.StringData(2) }
    [void] $view.Close()
    $properties
}

function Get-RelatedProductCount([string] $UpgradeCode) {
    $products = $installer.RelatedProducts($UpgradeCode)
    $products.GetType().InvokeMember('Count', 'GetProperty', $null, $products, $null)
}

function Invoke-Msi([string] $Action, [string] $Asset, [string] $Log, [int] $ExpectedExitCode = 0,
    [switch] $AcceptSniLicense, [string] $ExpectedMessage) {
    $logPath = Join-Path $logDirectory "$Log.log"
    $arguments = "$Action `"$Asset`" /qn /norestart /l*v `"$logPath`""
    if ($AcceptSniLicense) { $arguments += ' ACCEPTSNILICENSE=1' }
    $process = Start-Process "$env:SystemRoot/System32/msiexec.exe" -ArgumentList $arguments -WindowStyle Hidden -Wait -PassThru
    if ($process.ExitCode -ne $ExpectedExitCode) {
        throw "Windows Installer returned $($process.ExitCode) for $Log. See $logPath."
    }
    if ($ExpectedMessage -and !(Select-String -LiteralPath $logPath -SimpleMatch $ExpectedMessage -Quiet)) {
        throw "The installer did not report the expected message for $Log. See $logPath."
    }
}

$first = Read-MsiProperties $previous
$second = Read-MsiProperties $upgrade
$checksSniLicense = $second.SecureCustomProperties -split ';' -contains 'ACCEPTSNILICENSE'
$licenseRequiredMessage = 'Accept the Microsoft SQL Client SNI license terms to install.'
if ($first.ProductName -notin @($productName, $legacyName) -or $second.ProductName -ne $productName -or
    $first.UpgradeCode -ne $second.UpgradeCode -or
    $first.ProductCode -eq $second.ProductCode -or [version] $first.ProductVersion -ge [version] $second.ProductVersion) {
    throw 'Pass an older and a newer MSI from the same SQL Workbay upgrade family.'
}
$previousId = if ($first.ProductName -eq $legacyName) { $legacyName } else { $name }
$previousApplication = Join-Path $local "Programs/$previousId"
$previousShortcut = Join-Path $programs "$($first.ProductName).lnk"
$previousExe = Join-Path $previousApplication "$previousId.exe"
$exe = Join-Path $application "$name.exe"
if ((Get-RelatedProductCount $first.UpgradeCode) -gt 0 -or
    (@($application, $shortcut, $previousApplication, $previousShortcut) | Where-Object { Test-Path -LiteralPath $_ })) {
    throw 'Run this test in a Windows account without an existing MSI installation.'
}
$hasExistingData = (Test-Path -LiteralPath $dataRoot) -or (Test-Path -LiteralPath (Join-Path $local $legacyName)) -or
    (Get-Process -Name $name, $legacyName -ErrorAction SilentlyContinue)
if ($hasExistingData -and !$KeepExistingData) {
    throw 'Use a fresh Windows account for first-launch migration testing, or pass -KeepExistingData to test only the MSI lifecycle.'
}
$data = if ($hasExistingData) { Join-Path $dataRoot ".installer-test-$runId" } else { Join-Path $local $previousId }

$legacy = [IO.Directory]::CreateDirectory((Join-Path $logDirectory 'previous-app')).FullName
$profile = @{ host = 'migration.example'; port = 3306; user = 'fixture'; database = ''; tlsMode = 'VerifyIdentity';
    caCertificateFile = ''; name = 'Migration fixture'; profileId = [guid]::NewGuid(); rememberPassword = $true }
$profile | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $legacy 'connection.json')
ConvertTo-Json -InputObject @($profile) | Set-Content -LiteralPath (Join-Path $legacy 'connection-profiles.json')
'{"defaultSelectLimit":137,"queryWordWrap":true}' | Set-Content -LiteralPath (Join-Path $legacy 'settings.json')
'[{"submittedAt":"2026-01-01T00:00:00Z","server":"migration.example","sql":"SELECT 137"}]' |
    Set-Content -LiteralPath (Join-Path $legacy 'query-history.json')
$expectedFiles = @('connection.json', 'connection-profiles.json', 'settings.json', 'query-history.json')

$null = [IO.Directory]::CreateDirectory($data)
$marker = Join-Path $data ".installer-test-$runId"
New-Item -ItemType File -Path $marker | Out-Null
try {
    if ($checksSniLicense) {
        Invoke-Msi /i $upgrade '01-license-required' 1603 -ExpectedMessage $licenseRequiredMessage
        if ((Get-RelatedProductCount $first.UpgradeCode) -gt 0 -or (Test-Path -LiteralPath $application)) {
            throw 'The installer deployed the app before the SNI license was accepted.'
        }
        Write-Output 'PASS silent fresh install requires SNI license acceptance'
    }
    Invoke-Msi /i $previous '02-install' -AcceptSniLicense
    if ($installer.ProductState($first.ProductCode) -ne 5 -or (Get-RelatedProductCount $first.UpgradeCode) -ne 1 -or
        !(Test-Path -LiteralPath $previousExe) -or !(Test-Path -LiteralPath $previousShortcut)) {
        throw 'The first install did not register the app, deploy the executable, and add a Start menu shortcut.'
    }
    $firstVersion = $first.ProductVersion
    if ($hasExistingData) {
        foreach ($file in $expectedFiles) { Copy-Item -LiteralPath (Join-Path $legacy $file) -Destination $data }
        Write-Output "PASS fresh per-user install and Start menu shortcut ($firstVersion)"
    }
    else {
        $process = Start-Process $previousExe -ArgumentList "--migrate-from `"$legacy`"" -WindowStyle Hidden -PassThru
        try {
            if (!$process.WaitForInputIdle(15000)) { throw 'The installed app did not finish starting.' }
            foreach ($file in $expectedFiles) {
                if ((Get-FileHash -LiteralPath (Join-Path $legacy $file)).Hash -ne
                    (Get-FileHash -LiteralPath (Join-Path $data $file)).Hash) { throw "Migration changed $file." }
            }
        }
        finally {
            if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }
            $process.Dispose()
        }
        Write-Output "PASS fresh per-user install, Start menu shortcut, and first launch migration ($firstVersion)"
    }

    '{"defaultSelectLimit":241,"queryWordWrap":true}' | Set-Content -LiteralPath (Join-Path $data 'settings.json')
    $drafts = [IO.Directory]::CreateDirectory((Join-Path $data 'QueryDrafts')).FullName
    $draft = "workspace-$runId.json"
    '{"activeDocument":null,"documents":[]}' | Set-Content -LiteralPath (Join-Path $drafts $draft)
    $expectedFiles += "QueryDrafts/$draft"
    $hashes = @{}
    foreach ($file in $expectedFiles) { $hashes[$file] = (Get-FileHash -LiteralPath (Join-Path $data $file)).Hash }

    if ($checksSniLicense) {
        Invoke-Msi /i $upgrade '03-upgrade-license-required' 1603 -ExpectedMessage $licenseRequiredMessage
        if ($installer.ProductState($first.ProductCode) -ne 5 -or $installer.ProductState($second.ProductCode) -eq 5) {
            throw 'Declining the SNI license changed the installed version.'
        }
        Write-Output 'PASS silent upgrade requires SNI license acceptance and preserves the previous installation'
    }
    Invoke-Msi /i $upgrade '04-upgrade' -AcceptSniLicense
    if ($installer.ProductState($first.ProductCode) -eq 5 -or $installer.ProductState($second.ProductCode) -ne 5 -or
        (Get-RelatedProductCount $first.UpgradeCode) -ne 1 -or !(Test-Path -LiteralPath $exe) -or
        !(Test-Path -LiteralPath $shortcut)) {
        throw 'The upgrade did not replace the older version with the SQL Workbay executable and shortcut.'
    }
    if ($previousId -ne $name -and ((Test-Path -LiteralPath $previousExe) -or (Test-Path -LiteralPath $previousShortcut))) {
        throw 'The upgrade left the previous executable or Start menu shortcut behind.'
    }
    Invoke-Msi /i $previous '05-downgrade-blocked' 1603 -AcceptSniLicense
    if ($checksSniLicense) {
        foreach ($license in @('LICENSE', 'licenses/Microsoft.Data.SqlClient.SNI.runtime.txt')) {
            if (!(Test-Path -LiteralPath (Join-Path $application $license) -PathType Leaf)) {
                throw "The installed app is missing $license."
            }
        }
    }
    foreach ($file in $expectedFiles) {
        if ((Get-FileHash -LiteralPath (Join-Path $data $file)).Hash -ne $hashes[$file]) { throw "Upgrade changed $file." }
    }
    Write-Output "PASS in-place upgrade to $($second.ProductVersion), blocked downgrade, and byte-for-byte data preservation"

    Invoke-Msi /x $upgrade '06-uninstall'
    if ((Get-RelatedProductCount $first.UpgradeCode) -gt 0 -or
        (Test-Path -LiteralPath $exe) -or (Test-Path -LiteralPath $shortcut)) {
        throw 'Uninstall left the installed program or its shortcut behind.'
    }
    foreach ($file in $expectedFiles) {
        if ((Get-FileHash -LiteralPath (Join-Path $data $file)).Hash -ne $hashes[$file]) { throw "Uninstall changed $file." }
    }
    Write-Output 'PASS uninstall removed the app and shortcut and preserved all user data'
}
finally {
    foreach ($product in @($second, $first)) {
        if ($installer.ProductState($product.ProductCode) -eq 5) {
            Invoke-Msi /x $product.ProductCode "cleanup-$($product.ProductVersion)"
        }
    }
    if (Test-Path -LiteralPath $marker) {
        $fixture = Get-Item -LiteralPath $data
        $resolvedLocal = (Resolve-Path -LiteralPath $local).Path
        $expectedRoot = Join-Path $resolvedLocal $(if ($hasExistingData) { $name } else { $previousId })
        $expectedFixture = if ($hasExistingData) { Join-Path $expectedRoot ".installer-test-$runId" } else { $expectedRoot }
        if ($fixture.FullName -eq $expectedFixture -and
            ($fixture.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) {
            [IO.Directory]::Delete($fixture.FullName, $true)
        }
    }
    Write-Output "Installer logs are in $logDirectory."
}
