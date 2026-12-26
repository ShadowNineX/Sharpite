#Requires -Version 7.3
param([switch] $SelfTest, [string] $FixtureAssembly)

function Assert-MsiResources {
    param([byte[]] $AssemblyBytes, [switch] $RequireAll)
    $stream = [IO.MemoryStream]::new($AssemblyBytes, $false)
    try {
        $pe = [Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
            $expected = @{
                'Sharpite.MsiWebView2.x86' = [Reflection.PortableExecutable.Machine]::I386
                'Sharpite.MsiWebView2.x64' = [Reflection.PortableExecutable.Machine]::Amd64
                'Sharpite.MsiWebView2.arm64' = [Reflection.PortableExecutable.Machine]::Arm64
            }
            $found = @{}
            foreach ($handle in $metadata.ManifestResources) {
                $resource = $metadata.GetManifestResource($handle)
                $name = $metadata.GetString($resource.Name)
                if (!$expected.ContainsKey($name)) { continue }
                if (!$resource.Implementation.IsNil -or $found.ContainsKey($name)) { throw "Invalid MSI resource $name." }
                $found[$name] = $true
                $rva = [int64]$pe.PEHeaders.CorHeader.ResourcesDirectory.RelativeVirtualAddress + $resource.Offset
                if ($rva -gt [int]::MaxValue) { throw "Invalid MSI resource offset for $name." }
                $reader = $pe.GetSectionData([int]$rva).GetReader()
                $length = $reader.ReadInt32()
                if ($length -le 0 -or $length -gt $reader.RemainingBytes -or
                    ([int64]$resource.Offset + 4 + $length) -gt $pe.PEHeaders.CorHeader.ResourcesDirectory.Size) {
                    throw "Invalid MSI resource size for $name."
                }
                $image = [IO.MemoryStream]::new($reader.ReadBytes($length), $false)
                try {
                    $helper = [Reflection.PortableExecutable.PEReader]::new($image)
                    try {
                        if ($helper.PEHeaders.CoffHeader.Machine -ne $expected[$name] -or
                            -not ($helper.PEHeaders.CoffHeader.Characteristics -band [Reflection.PortableExecutable.Characteristics]::Dll)) {
                            throw "MSI resource $name is not a $($expected[$name]) DLL."
                        }
                    } finally { $helper.Dispose() }
                } finally { $image.Dispose() }
            }
            if ($RequireAll) {
                $missing = @($expected.Keys | Where-Object { !$found.ContainsKey($_) })
                if ($missing.Count) { throw "Missing MSI resources: $($missing -join ', ')." }
            }
        } finally { $pe.Dispose() }
    } finally { $stream.Dispose() }
}

if ($SelfTest) {
    if (!$FixtureAssembly) { throw 'Specify -FixtureAssembly for the MSI resource test.' }
    $bytes = [IO.File]::ReadAllBytes([IO.Path]::GetFullPath($FixtureAssembly))
    Assert-MsiResources $bytes
    $stream = [IO.MemoryStream]::new($bytes, $false)
    $pe = [Reflection.PortableExecutable.PEReader]::new($stream)
    try {
        $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
        $entry = $null
        foreach ($handle in $metadata.ManifestResources) {
            $resource = $metadata.GetManifestResource($handle)
            if ($metadata.GetString($resource.Name) -eq 'Sharpite.MsiWebView2.x86') { $entry = $resource; break }
        }
        if ($null -eq $entry) { throw 'Fixture must embed an x86 checker.' }
        $rva = $pe.PEHeaders.CorHeader.ResourcesDirectory.RelativeVirtualAddress + $entry.Offset
        $section = $pe.PEHeaders.SectionHeaders | Where-Object { $rva -ge $_.VirtualAddress -and $rva -lt ($_.VirtualAddress + $_.SizeOfRawData) } | Select-Object -First 1
        if (!$section) { throw 'Fixture resource section missing.' }
        $start = [int]($section.PointerToRawData + $rva - $section.VirtualAddress + 4)
        $machine = $start + [BitConverter]::ToInt32($bytes, $start + 0x3c) + 4
    } finally { $pe.Dispose(); $stream.Dispose() }
    $wrongMachine = [byte[]]$bytes.Clone()
    $wrongMachine[$machine] = 0x64
    $wrongMachine[$machine + 1] = 0x86
    $failed = $false
    try { Assert-MsiResources $wrongMachine } catch { $failed = $true }
    if (!$failed) { throw 'Wrong-architecture checker was accepted.' }
    $missing = [byte[]]$bytes.Clone()
    $nameOffset = [Text.Encoding]::Latin1.GetString($missing).IndexOf('Sharpite.MsiWebView2.x86', [StringComparison]::Ordinal)
    if ($nameOffset -lt 0) { throw 'Fixture resource name missing.' }
    $missing[$nameOffset] = [byte][char]'X'
    $failed = $false
    try { Assert-MsiResources $missing -RequireAll } catch { $failed = $_.Exception.Message -like '*Sharpite.MsiWebView2.x86*' }
    if (!$failed) { throw 'Missing checker was accepted.' }
    $failed = $false
    try { Assert-MsiResources ([byte[]](0, 1, 2)) -RequireAll } catch { $failed = $true }
    if (!$failed) { throw 'Malformed assembly was accepted.' }
    Write-Host 'PASS: CLI resources and wrong-architecture, missing and malformed rejection'
}
