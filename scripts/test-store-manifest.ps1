param(
    [Parameter(Mandatory)][string]$PackagePath,
    [ValidatePattern('^\d+\.\d+\.\d+$')][string]$PublishedVersion
)
$ErrorActionPreference = 'Stop'
$path = [IO.Path]::GetFullPath($PackagePath)
$archive = [IO.Compression.ZipFile]::OpenRead($path)
try {
    if (!$archive.GetEntry('CloudInlet.ConnectorSdk.dll') -or !$archive.GetEntry('connector-source.json')) {
        throw 'Every base MSIX requires the shared SDK and signed-catalog bootstrap.'
    }
    if ($archive.Entries.FullName -match '(?i)(\.cipack$|\.dpapi$|^StoreConnectors/|(?:^|/)CloudInlet\.Connectors\..*\.dll$|(?:^|/)ExampleConnector\.dll$)') {
        throw 'The MSIX contains provider code or private signing material.'
    }
    $shareDll = $archive.GetEntry('CloudInlet.Explorer.dll')
    $entry = $archive.GetEntry('AppxManifest.xml')
    if (!$entry) { throw 'Package manifest missing.' }
    $reader = [IO.StreamReader]::new($entry.Open())
    try { [xml]$manifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
} finally { $archive.Dispose() }
$ns = [Xml.XmlNamespaceManager]::new($manifest.NameTable)
$ns.AddNamespace('p','http://schemas.microsoft.com/appx/manifest/foundation/windows10')
$ns.AddNamespace('v','http://schemas.microsoft.com/appx/manifest/virtualization/windows10')
$ns.AddNamespace('d6','http://schemas.microsoft.com/appx/manifest/desktop/windows10/6')
function Assert-Set($Actual,$Expected,[string]$Label) {
    if ((@($Actual | Sort-Object) -join "`n") -cne (@($Expected | Sort-Object) -join "`n")) { throw "$Label does not match the permitted scope." }
}
$directories = @($manifest.SelectNodes('/p:Package/p:Properties/v:FileSystemWriteVirtualization/v:ExcludedDirectories/v:ExcludedDirectory',$ns) | ForEach-Object { $_.InnerText })
$keys = @($manifest.SelectNodes('/p:Package/p:Properties/v:RegistryWriteVirtualization/v:ExcludedKeys/v:ExcludedKey',$ns) | ForEach-Object { $_.InnerText })
Assert-Set $directories @('$(KnownFolder:LocalAppData)\CloudBay\Client', '$(KnownFolder:LocalAppData)\CloudInlet\Client', '$(KnownFolder:LocalAppData)\CloudInlet\Migration\Release') 'External application data'
Assert-Set $keys @('HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders','HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders','HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\MountPoints2') 'External registry keys'
$capabilities = @($manifest.SelectNodes('/p:Package/p:Capabilities/*',$ns) | ForEach-Object { $_.GetAttribute('Name') })
Assert-Set $capabilities @('internetClient','runFullTrust','unvirtualizedResources') 'Capabilities'
foreach ($name in @('RegistryWriteVirtualization','FileSystemWriteVirtualization')) {
    if ($manifest.SelectSingleNode('/p:Package/p:Properties/d6:' + $name,$ns).InnerText -cne 'disabled') { throw 'Supported Windows 10 behavior changed.' }
}
if ($manifest.SelectSingleNode('/p:Package/p:Dependencies/p:TargetDeviceFamily',$ns).GetAttribute('MinVersion') -cne '10.0.19041.0') { throw 'Minimum supported Windows version changed.' }
$application = $manifest.SelectSingleNode('/p:Package/p:Applications/p:Application',$ns)
if ($application.GetAttribute('Id') -cne 'CloudBay' -or $application.GetAttribute('Executable') -cne 'CloudInlet.exe') { throw 'Durable application identity changed.' }
if ($manifest.SelectSingleNode("//*[local-name()='StartupTask']").GetAttribute('TaskId') -cne 'CloudBayStartup') { throw 'Durable startup identity changed.' }
$cloudFiles = @($manifest.SelectNodes("//*[local-name()='Extension' and @Category='windows.cloudFiles']/*[local-name()='CloudFiles']"))
if ($cloudFiles.Count -ne 1 -or $cloudFiles[0].GetAttribute('IconResource') -cne 'Assets\CloudInlet-32.png') { throw 'Packaged Cloud Files registration is missing or incorrect.' }
# Preserve validation of older, immutable published installers.
if (!$PublishedVersion -or [Version]$PublishedVersion -gt [Version]'1.5.5' -or $shareDll) {
    $server = $application.SelectSingleNode(".//*[local-name()='SurrogateServer']/*[local-name()='Class' and @Path='CloudInlet.Explorer.dll']")
    $items = @($application.SelectNodes(".//*[local-name()='FileExplorerContextMenus']/*[local-name()='ItemType']"))
    if (!$shareDll -or !$server -or !$application.SelectSingleNode(".//*[@Category='windows.shareTarget']")) { throw 'Missing Explorer command or Windows Share target.' }
    Assert-Set ($items | ForEach-Object { $_.GetAttribute('Type') }) @('*','Directory') 'Share selection types'
    foreach ($item in $items) {
        if ($item.SelectSingleNode("*[local-name()='Verb']").GetAttribute('Clsid') -ine $server.GetAttribute('Id')) { throw 'Explorer Share command class mismatch.' }
    }
}
if (!$PublishedVersion) {
    $metadataPath = Join-Path ([IO.Path]::GetDirectoryName($path)) ([IO.Path]::GetFileNameWithoutExtension($path) + '-package-info.json')
    $metadata = Get-Content -LiteralPath $metadataPath -Raw | ConvertFrom-Json
    Assert-Set $metadata.virtualizationPolicy.windows11.excludedDirectories $directories 'Policy metadata directories'
    Assert-Set $metadata.virtualizationPolicy.windows11.excludedRegistryKeys $keys 'Policy metadata registry keys'
    $PublishedVersion = $metadata.version
}
if ($manifest.SelectSingleNode('/p:Package/p:Identity',$ns).GetAttribute('Version') -cne ($PublishedVersion + '.0')) { throw 'Expected Store version differs from the manifest.' }
[ordered]@{ passed=$true; package=$path; version=$PublishedVersion; capabilities=$capabilities; externalDirectories=$directories; externalRegistryKeys=$keys; windows10Fallback='disabled'; stableIdentitiesPreserved=$true } | ConvertTo-Json -Depth 4
