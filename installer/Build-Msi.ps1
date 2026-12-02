#Requires -Version 7.4
[CmdletBinding()]
param(
    [string] $Version,
    [string] $OutputDirectory = (Join-Path $PSScriptRoot '../artifacts/installers'),
    [switch] $NoRestore
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$buildProperties = [xml] (Get-Content -LiteralPath (Join-Path $repo 'Directory.Build.props') -Raw)
if (!$PSBoundParameters.ContainsKey('Version')) {
    $Version = $buildProperties.Project.PropertyGroup.VersionPrefix
}
if ($Version -notmatch '^(0|[1-9][0-9]{0,2})\.(0|[1-9][0-9]{0,2})\.(0|[1-9][0-9]{0,4})$') {
    throw 'The installer version must use major.minor.patch format.'
}

$productName = $buildProperties.Project.PropertyGroup.Product
$manufacturer = $buildProperties.Project.PropertyGroup.Company
$productId = 'SqlWorkbay'
# Keep the upgrade family so older installations can be replaced in place.
$upgradeCode = '{D698F438-D767-46E4-8768-E6D980CFD42A}'
$productVersion = [version] $Version
if ($productVersion.Major -gt 255 -or $productVersion.Minor -gt 255 -or $productVersion.Build -gt 65535) {
    throw 'The version exceeds Windows Installer limits (255.255.65535).'
}

function Invoke-InstallerMember($Object, [string] $Name, [string] $Kind, [object[]] $Arguments = @()) {
    $values = @(foreach ($argument in $Arguments) { $argument.PSObject.BaseObject })
    try { $Object.GetType().InvokeMember($Name, $Kind, $null, $Object, $values) }
    catch { throw [InvalidOperationException]::new("Windows Installer $Name failed. $($_.Exception.Message)", $_.Exception) }
}

function Get-InstallerGuid([string] $Identity) {
    $bytes = [Text.Encoding]::UTF8.GetBytes("$upgradeCode/$Identity")
    $hash = [Security.Cryptography.SHA256]::HashData($bytes)
    [guid]::new([byte[]] $hash[0..15]).ToString('B').ToUpperInvariant()
}

function Import-InstallerTable([string] $Table, [string] $Columns, [string] $Types, [string] $Keys, [string[]] $Rows) {
    $fileName = "$Table.idt"
    $header = $Columns, $Types, "$Table`t$Keys" -replace ' ', "`t"
    [IO.File]::WriteAllLines((Join-Path $build.FullName $fileName), ($header + $Rows), [Text.Encoding]::ASCII)
    try { Invoke-InstallerMember $database Import InvokeMethod @($build.FullName, $fileName) }
    catch { throw [InvalidOperationException]::new("Could not import Windows Installer table $Table. $($_.Exception.Message)", $_.Exception) }
}

function ConvertTo-LicenseRtf([string] $Text) {
    $body = $Text.Replace('\', '\\').Replace('{', '\{').Replace('}', '\}').Replace('[', "\'5b").Replace(']', "\'5d")
    $body = $body -replace '\r\n?|\n', '\par ' -replace "`t", '\tab '
    $body = [regex]::Replace($body, '[^ -~]', {
        param($match)
        $codeUnit = [int][char] $match.Value
        $signedCodeUnit = ($codeUnit + 32768) % 65536 - 32768
        "\u${signedCodeUnit}?"
    })
    '{\rtf1\ansi\deff0{\fonttbl{\f0 Segoe UI;}}\f0\fs20 ' + $body + '}'
}

function Copy-PublishedPackageNotices([string] $Payload) {
    $deps = Get-Content -LiteralPath (Join-Path $Payload 'SqlWorkbay.deps.json') -Raw | ConvertFrom-Json -AsHashtable
    $assets = Get-Content -LiteralPath 'src/SqlWorkbay.App/obj/project.assets.json' -Raw | ConvertFrom-Json -AsHashtable
    foreach ($library in $deps.libraries.GetEnumerator()) {
        $name, $version = $library.Key -split '/', 2
        $packagePath = switch ($library.Value.type) {
            'package' { $library.Value.path }
            'runtimepack' {
                $name = $name.Substring('runtimepack.'.Length)
                "$name/$version".ToLowerInvariant()
            }
        }
        if (!$packagePath -or $name -eq 'Microsoft.Data.SqlClient.SNI.runtime') { continue }

        $package = $assets.packageFolders.Keys | ForEach-Object { Join-Path $_ $packagePath } |
            Where-Object { Test-Path -LiteralPath $_ -PathType Container } | Select-Object -First 1
        if (!$package) { throw "Could not locate published package $name $version to collect its notices." }

        $notices = Get-ChildItem -LiteralPath $package -File |
            Where-Object Name -Match '^(license|third[-_ ]?party[-_ ]?notices?|notice|copying|copyright)(\..+)?$'
        foreach ($notice in $notices) {
            $destination = Join-Path $Payload "licenses/$name/$($notice.Name)"
            [void] [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
            Copy-Item -LiteralPath $notice.FullName -Destination $destination
        }
    }
}

$out = [IO.Directory]::CreateDirectory($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory))
$asset = "$productId-$Version-win-x64.msi"
$destination = Join-Path $out.FullName $asset
if (Test-Path -LiteralPath $destination) { throw "The version already exists at $destination." }

$build = [IO.Directory]::CreateDirectory((Join-Path $out.FullName ".build-$([guid]::NewGuid().ToString('N'))"))
$payload = Join-Path $build.FullName 'publish'
$msi = Join-Path $build.FullName $asset
Push-Location $repo
try {
    $restore = if ($NoRestore) { '--no-restore' } else { '-p:RestoreLockedMode=true' }
    dotnet publish src/SqlWorkbay.App -c Release -r win-x64 --self-contained $restore "-p:Version=$Version" -o $payload
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }

    Copy-PublishedPackageNotices $payload
    $sniLicense = Join-Path $payload 'licenses/Microsoft.Data.SqlClient.SNI.runtime.txt'
    foreach ($license in @((Join-Path $payload 'LICENSE'), $sniLicense)) {
        if (!(Test-Path -LiteralPath $license -PathType Leaf) -or (Get-Item -LiteralPath $license).Length -eq 0) {
            throw "The publish output is missing the required license file: $license"
        }
    }
    $licenseRtf = ConvertTo-LicenseRtf (Get-Content -LiteralPath $sniLicense -Raw)

    $installer = New-Object -ComObject WindowsInstaller.Installer
    $database = Invoke-InstallerMember $installer OpenDatabase InvokeMethod @($msi, 3)
    try {
        $summary = Invoke-InstallerMember $database SummaryInformation GetProperty @(20)
        try {
            # x64, English, Installer 5.0, compressed cabinet, and limited privileges.
            $properties = @{ 1 = 1252; 2 = 'Installation Database'; 3 = $productName; 4 = $manufacturer; 7 = 'x64;1033';
                9 = [guid]::NewGuid().ToString('B').ToUpperInvariant(); 14 = 500; 15 = 10 }
            foreach ($id in $properties.Keys) {
                Invoke-InstallerMember $summary Property SetProperty @($id, $properties[$id])
            }
            Invoke-InstallerMember $summary Persist InvokeMethod
        }
        finally { [void] [Runtime.InteropServices.Marshal]::FinalReleaseComObject($summary) }

        $productCode = Get-InstallerGuid "product/$Version"
        Import-InstallerTable Property 'Property Value' 's72 l0' Property @(
            "ProductName`t$productName", "Manufacturer`t$manufacturer", "ProductCode`t$productCode",
            "UpgradeCode`t$upgradeCode", "ProductVersion`t$Version", "ProductLanguage`t1033", "INSTALLLEVEL`t1",
            "ARPNOMODIFY`t1", "SecureCustomProperties`tPREVIOUSVERSIONS;NEWERFOUND;ACCEPTSNILICENSE"
        )
        Import-InstallerTable LaunchCondition 'Condition Description' 's255 l255' Condition @(
            "NOT ALLUSERS`tInstall this app for the current Windows user.",
            "VersionNT64`tA 64-bit version of Windows is required.",
            "Installed OR NOT NEWERFOUND`tA newer version of $productName is already installed.",
            "Installed OR ACCEPTSNILICENSE = `"1`"`tAccept the Microsoft SQL Client SNI license terms to install. For silent installs, pass ACCEPTSNILICENSE=1 after reviewing the terms."
        )
        Import-InstallerTable Dialog 'Dialog HCentering VCentering Width Height Attributes Title Control_First Control_Default Control_Cancel' `
            's72 i2 i2 i2 i2 I4 L128 s50 S50 S50' Dialog @(
                "SniLicenseDialog`t50`t50`t370`t260`t3`t[ProductName] Setup`tTerms`t`tCancel",
                "InstallCompleteDialog`t50`t50`t370`t90`t3`t[ProductName] Setup`tFinish`tFinish`tFinish"
            )
        Import-InstallerTable Control 'Dialog_ Control Type X Y Width Height Attributes Property Text Control_Next Help' `
            's72 s50 s20 i2 i2 i2 i2 I4 S50 L0 S50 L50' 'Dialog_ Control' @(
                "SniLicenseDialog`tIntro`tText`t15`t14`t340`t24`t3`t`tReview the Microsoft SQL Client SNI license terms below. By choosing Accept and Install, you agree to these terms.`t`t",
                "SniLicenseDialog`tTerms`tScrollableText`t15`t42`t340`t179`t7`t`t$licenseRtf`tAccept`t",
                "SniLicenseDialog`tAccept`tPushButton`t183`t233`t100`t17`t3`t`t&Accept and Install`tCancel`t",
                "SniLicenseDialog`tCancel`tPushButton`t291`t233`t64`t17`t3`t`tCancel`tTerms`t",
                "InstallCompleteDialog`tMessage`tText`t15`t18`t340`t24`t3`t`t[ProductName] was installed successfully.`t`t",
                "InstallCompleteDialog`tFinish`tPushButton`t291`t62`t64`t17`t3`t`t&Finish`tFinish`t"
            )
        Import-InstallerTable ControlEvent 'Dialog_ Control_ Event Argument Condition Ordering' `
            's72 s50 s50 s255 S255 I2' 'Dialog_ Control_ Event Argument Condition' @(
                "SniLicenseDialog`tAccept`t[ACCEPTSNILICENSE]`t1`t1`t1",
                "SniLicenseDialog`tAccept`tEndDialog`tReturn`t1`t2",
                "SniLicenseDialog`tCancel`tEndDialog`tExit`t1`t1",
                "InstallCompleteDialog`tFinish`tEndDialog`tReturn`t1`t1"
            )
        Import-InstallerTable InstallUISequence 'Action Condition Sequence' 's72 S255 I2' Action @(
            "SniLicenseDialog`tNOT Installed AND NOT (ACCEPTSNILICENSE = `"1`")`t100",
            "ExecuteAction`t`t1300",
            "InstallCompleteDialog`tNOT Installed`t-1"
        )
        Import-InstallerTable Upgrade 'UpgradeCode VersionMin VersionMax Language Attributes Remove ActionProperty' `
            's38 S20 S20 S255 i4 S255 s72' 'UpgradeCode VersionMin VersionMax Language Attributes' @(
                "$upgradeCode`t`t$Version`t`t0`t`tPREVIOUSVERSIONS", "$upgradeCode`t$Version`t`t`t2`t`tNEWERFOUND"
            )

        $directories = [Collections.Generic.List[string]]::new()
        $directories.AddRange([string[]] @(
            "TARGETDIR`t`tSourceDir", "LocalAppDataFolder`tTARGETDIR`t.", "UserPrograms`tLocalAppDataFolder`tPrograms",
            "INSTALLFOLDER`tUserPrograms`t$productId", "ProgramMenuFolder`tTARGETDIR`t."
        ))
        $directoryIds = @{ '' = 'INSTALLFOLDER' }
        $components = [Collections.Generic.List[string]]::new()
        $featureComponents = [Collections.Generic.List[string]]::new()
        $registrations = [Collections.Generic.List[string]]::new()
        $files = [Collections.Generic.List[string]]::new()
        $cabinet = [Collections.Generic.List[string]]::new()
        $cabinet.AddRange([string[]] @('.OPTION EXPLICIT', '.Set Cabinet=on', '.Set Compress=on',
            '.Set CompressionType=MSZIP', '.Set MaxDiskSize=0', '.Set CabinetNameTemplate=payload.cab',
            ".Set DiskDirectoryTemplate=`"$($build.FullName)`""))
        $registryKey = "Software\$productId\Installer\Components"
        $sequence = 0
        $executable = $null

        foreach ($file in (Get-ChildItem -LiteralPath $payload -Recurse -File | Sort-Object FullName)) {
            $relative = [IO.Path]::GetRelativePath($payload, $file.FullName)
            $relativeDirectory = [IO.Path]::GetDirectoryName($relative)
            if ($relativeDirectory -and !$directoryIds.ContainsKey($relativeDirectory)) {
                $parent = ''
                foreach ($name in $relativeDirectory.Split([IO.Path]::DirectorySeparatorChar)) {
                    $child = if ($parent) { Join-Path $parent $name } else { $name }
                    if (!$directoryIds.ContainsKey($child)) {
                        $directory = 'D' + ((Get-InstallerGuid "directory/$child") -replace '[{}-]', '')
                        $directories.Add("$directory`t$($directoryIds[$parent])`t$name")
                        $directoryIds[$child] = $directory
                    }
                    $parent = $child
                }
            }
            $componentGuid = Get-InstallerGuid "$productId/file/$($relative.ToUpperInvariant())"
            $fileId = 'F' + ($componentGuid -replace '[{}-]', '')
            $sequence++
            $components.Add("$fileId`t$componentGuid`t$($directoryIds[$relativeDirectory])`t260`t`t$fileId")
            $featureComponents.Add("Application`t$fileId")
            $registrations.Add("$fileId`t1`t$registryKey`t$fileId`t#1`t$fileId")
            $files.Add("$fileId`t$fileId`t$($file.Name)`t$($file.Length)`t`t`t512`t$sequence")
            $cabinet.Add("`"$($file.FullName)`" $fileId")
            if ($relative -eq "$productId.exe") { $executable = $fileId }
        }
        if (!$executable) { throw 'The publish output is missing the app executable.' }

        $components.Add("StartMenu`t$(Get-InstallerGuid "$productId/shortcut")`tProgramMenuFolder`t260`t`tStartMenu")
        $featureComponents.Add("Application`tStartMenu")
        $registrations.Add("StartMenu`t1`t$registryKey`tStartMenu`t#1`tStartMenu")
        Import-InstallerTable Directory 'Directory Directory_Parent DefaultDir' 's72 S72 l255' Directory $directories.ToArray()
        Import-InstallerTable Component 'Component ComponentId Directory_ Attributes Condition KeyPath' 's72 S38 s72 i2 S255 S72' Component $components.ToArray()
        Import-InstallerTable Registry 'Registry Root Key Name Value Component_' 's72 i2 l255 L255 L0 s72' Registry $registrations.ToArray()
        Import-InstallerTable File 'File Component_ FileName FileSize Version Language Attributes Sequence' 's72 s72 l255 i4 S72 S20 I2 i4' File $files.ToArray()
        Import-InstallerTable Feature 'Feature Feature_Parent Title Description Display Level Directory_ Attributes' 's38 S38 L64 L255 I2 i2 S72 i2' Feature @(
            "Application`t`t$productName`t`t2`t1`tINSTALLFOLDER`t0"
        )
        Import-InstallerTable FeatureComponents 'Feature_ Component_' 's38 s72' 'Feature_ Component_' $featureComponents.ToArray()
        Import-InstallerTable Shortcut 'Shortcut Directory_ Name Component_ Target Arguments Description Hotkey Icon_ IconIndex ShowCmd WkDir DisplayResourceDLL DisplayResourceId DescriptionResourceDLL DescriptionResourceId' `
            's72 s72 l128 s72 s72 S255 L255 I2 S72 I2 I2 S72 S255 I2 S255 I2' Shortcut @(
                "StartMenu`tProgramMenuFolder`t$productName`tStartMenu`t[#$executable]`t`t`t`t`t`t1`tINSTALLFOLDER`t`t`t`t"
            )
        Import-InstallerTable Media 'DiskId LastSequence DiskPrompt Cabinet VolumeLabel Source' 'i2 i4 L64 S255 S32 S72' DiskId @(
            "1`t$sequence`t`t#payload.cab`t`t"
        )
        Import-InstallerTable InstallExecuteSequence 'Action Condition Sequence' 's72 S255 I2' Action @(
            "FindRelatedProducts`t`t25", "LaunchConditions`t`t100", "CostInitialize`t`t800", "FileCost`t`t900",
            "CostFinalize`t`t1000", "InstallValidate`t`t1400", "InstallInitialize`t`t1500", "RemoveExistingProducts`t`t1550",
            "ProcessComponents`t`t1600", "UnpublishFeatures`t`t1800", "RemoveRegistryValues`t`t2600",
            "RemoveShortcuts`t`t3200", "RemoveFiles`t`t3500", "InstallFiles`t`t4000", "CreateShortcuts`t`t4500",
            "WriteRegistryValues`t`t5000", "RegisterUser`t`t6000", "RegisterProduct`t`t6100",
            "PublishFeatures`t`t6300", "PublishProduct`t`t6400", "InstallFinalize`t`t6600"
        )

        $directive = Join-Path $build.FullName 'payload.ddf'
        [IO.File]::WriteAllLines($directive, $cabinet, [Text.Encoding]::Default)
        Push-Location $build.FullName
        try {
            & "$env:SystemRoot/System32/makecab.exe" /V0 /F $directive > makecab.log
            if ($LASTEXITCODE -ne 0) {
                Get-Content -LiteralPath 'makecab.log' -Tail 10
                throw "makecab failed with exit code $LASTEXITCODE."
            }
        }
        finally { Pop-Location }

        $view = Invoke-InstallerMember $database OpenView InvokeMethod @('INSERT INTO `_Streams` (`Name`, `Data`) VALUES (?, ?)')
        $record = Invoke-InstallerMember $installer CreateRecord InvokeMethod @(2)
        try {
            Invoke-InstallerMember $record StringData SetProperty @(1, 'payload.cab')
            Invoke-InstallerMember $record SetStream InvokeMethod @(2, (Join-Path $build.FullName 'payload.cab'))
            Invoke-InstallerMember $view Execute InvokeMethod @($record)
            Invoke-InstallerMember $view Close InvokeMethod
        }
        finally {
            [void] [Runtime.InteropServices.Marshal]::FinalReleaseComObject($record)
            [void] [Runtime.InteropServices.Marshal]::FinalReleaseComObject($view)
        }
        Invoke-InstallerMember $database Commit InvokeMethod
    }
    finally {
        [void] [Runtime.InteropServices.Marshal]::FinalReleaseComObject($database)
        [void] [Runtime.InteropServices.Marshal]::FinalReleaseComObject($installer)
    }

    [IO.File]::Copy($msi, $destination)
    $hash = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $asset" | Set-Content -LiteralPath "$destination.sha256" -Encoding ascii
    Write-Output $destination
}
finally {
    Pop-Location
    $resolvedBuild = (Resolve-Path -LiteralPath $build.FullName).Path
    if ([IO.Path]::GetDirectoryName($resolvedBuild) -eq $out.FullName -and
        [IO.Path]::GetFileName($resolvedBuild).StartsWith('.build-', [StringComparison]::Ordinal)) {
        [IO.Directory]::Delete($resolvedBuild, $true)
    }
}
