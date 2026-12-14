param([string] $Dotnet = 'dotnet')

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$author = Join-Path $repo 'src/DiscImageStudio.Cli/bin/Release/net10.0/disc-image-studio.dll'
$reader = Join-Path $PSScriptRoot 'Reader/bin/Release/net48/Setup.exe'
$solver = Join-Path $repo 'src/DvdImageSolver/bin/Release/net10.0-windows/DvdImageSolver.dll'
$cover = Join-Path $repo 'src/DiscImageStudio.App/Assets/DiscImageStudio-256.png'
$work = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) "GameDisc-test-$([guid]::NewGuid())")

try {
    $help = & $Dotnet $author --help | Out-String
    if ($LASTEXITCODE -ne 0 -or $help -notmatch 'dvd-pack ' -or $help -notmatch 'dvd-pack-preview ') {
        throw 'The GameDisc command catalog did not list both commands.'
    }
    & $Dotnet $author unknown 2>$null
    if ($LASTEXITCODE -ne 1) { throw 'The command catalog accepted an unknown command.' }

    $source = Join-Path $work.FullName 'drawing.iso'
    & $Dotnet $solver solve --image $cover --iso-output $source --total-sectors 512 --fill-sectors 512 --algorithm dispersion --fast-output true
    if ($LASTEXITCODE -ne 0) { throw 'Could not generate the source DVD drawing.' }

    $files = New-Item -ItemType Directory -Path (Join-Path $work.FullName 'files')
    $folder = New-Item -ItemType Directory -Path (Join-Path $files.FullName 'folder')
    $sample = Join-Path $folder.FullName 'payload.bin'
    $payload = [byte[]]::new(32775)
    [Random]::new(42).NextBytes($payload)
    [IO.File]::WriteAllBytes($sample, $payload)

    $attachment = Join-Path $work.FullName 'credits.txt'
    Set-Content -LiteralPath $attachment -Value 'Disc Image Studio'
    $replacement = Join-Path $work.FullName 'custom-reader.exe'
    [IO.File]::WriteAllBytes($replacement, [byte[]]([IO.File]::ReadAllBytes($reader) + 73))

    $photo = Join-Path $folder.FullName 'cover.png'
    Copy-Item -LiteralPath $cover -Destination $photo
    [IO.File]::WriteAllBytes((Join-Path $folder.FullName 'clip.mp4'), $payload[0..123])
    [IO.File]::WriteAllBytes((Join-Path $files.FullName 'track.flac'), $payload[0..63])
    $cases = @(
        @{ Name = 'texture-image'; Size = 43; Cross = $true; Action = 'Image'; Media = 'folder/cover.png'
           Options = @('--reader-name', '光影纪念册', '--reader-mode', 'open', '--on-complete', 'image', '--media', $photo,
              '--fragment-bytes', '43', '--cross-sector', 'true', '--start-percent', '22', '--end-percent', '78',
              '--safe-zone', '22,22,78,78', '--safe-zone', '82,30,93,60') },
        @{ Name = 'random-video'; Size = 128; Cross = $true; Action = 'Video'; Media = 'folder/clip.mp4'
           Options = @('--reader-mode', 'extract', '--on-complete', 'video', '--placement', 'random', '--end-percent', '55') },
        @{ Name = 'audio'; Size = 128; Cross = $true; Action = 'Audio'; Media = 'track.flac'
           Options = @('--on-complete', 'audio', '--media', 'track.flac', '--reader-name', 'Music.exe') },
        @{ Name = 'outer'; Size = 128; Cross = $true; Table = 'Outer'
           Options = @('--grouping', '100', '--address-table', 'outer', '--end-percent', '50') },
        @{ Name = 'mirrored'; Size = 128; Cross = $true; Table = 'Mirrored'
           Options = @('--grouping', '100', '--address-table', 'mirror', '--placement', 'random', '--end-percent', '50') },
        @{ Name = 'split'; Size = 128; Cross = $true; Table = 'Split'
           Options = @('--compression', 'packed', '--grouping', '50', '--address-table', 'split', '--end-percent', '50') },
        @{ Name = 'texture'; Size = 2048; Cross = $false; Options = @('--fragment-bytes', '2048', '--cross-sector', 'false') },
        @{ Name = 'random-byte'; Size = 1; Cross = $false; Options = @('--placement', 'random', '--fragment-bytes', '1', '--cross-sector', 'false', '--reader', $replacement) },
        @{ Name = 'texture-cross'; Size = 97; Cross = $true; Options = @('--alignment', '4', '--compression', 'optimal', '--parallel', 'false', '--workers', '1',
              '--local-iterations', '2', '--macro-iterations', '0', '--geometry', 'false', '--dense-reorder', 'true', '--dense-threshold', '0', '--refine-texture', 'false', '--fragment-bytes', '97', '--cross-sector', 'true') },
        @{ Name = 'random-cross-sector-size'; Size = 2048; Cross = $true; Options = @('--placement', 'random', '--fragment-bytes', '2048', '--cross-sector', 'true') }
    )
    foreach ($case in $cases) {
        $mode = $case.Name
        $iso = Join-Path $work.FullName "$mode.iso"
        $png = Join-Path $work.FullName "$mode.png"
        $target = Join-Path $work.FullName "$mode-restored"
        $embeddedReader = if ($mode -eq 'random-byte') { $replacement } else { $reader }
        $options = $case.Options
        & $Dotnet $author dvd-pack $source $files.FullName $iso --add $attachment @options
        if ($LASTEXITCODE -ne 0 -or (Get-Item -LiteralPath $iso).Length -ne (Get-Item -LiteralPath $source).Length) {
            throw "The $mode pack did not produce a DVD image of the expected size."
        }

        $image = [IO.BinaryReader]::new([IO.File]::OpenRead($iso))
        try {
            $image.BaseStream.Position = 23 * 2048
            $root = $image.ReadBytes(2048)
            $fileRecordOffset = $root[0] + $root[$root[0]]
            $lba = [BitConverter]::ToUInt32($root, $fileRecordOffset + 2)
            $length = [BitConverter]::ToInt32($root, $fileRecordOffset + 10)
            $image.BaseStream.Position = $lba * 2048
            $actualReader = Join-Path $work.FullName "$mode-setup.exe"
            [IO.File]::WriteAllBytes($actualReader, $image.ReadBytes($length))
            if ($mode -eq 'texture-image') {
                $image.BaseStream.Position = 24 * 2048
                $joliet = $image.ReadBytes(2048)
                $at = $joliet[0] + $joliet[$joliet[0]]
                $name = [Text.Encoding]::BigEndianUnicode.GetString($joliet, $at + 33, $joliet[$at + 32])
                if ($name -cne '光影纪念册.exe;1') { throw "Unexpected Joliet name $name" }
            }
        }
        finally { $image.Dispose() }
        if ((Get-FileHash -LiteralPath $actualReader).Hash -ne (Get-FileHash -LiteralPath $embeddedReader).Hash) {
            throw "The $mode ISO contains the wrong on-disc reader."
        }

        & $Dotnet $author dvd-pack-preview $iso $png $source
        if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $png) -or
            !(Test-Path -LiteralPath (Join-Path $work.FullName "$mode.before.png")) -or
            !(Test-Path -LiteralPath (Join-Path $work.FullName "$mode.difference.png"))) {
            throw "The $mode read-back preview did not produce the expected images."
        }
        $report = Get-Content -LiteralPath ([IO.Path]::ChangeExtension($png, '.json')) -Raw | ConvertFrom-Json
        $expectedTable = if ($case.Table) { $case.Table } else { 'Inner' }
        if (!$report.slidingWindows -or ($case.Cross -and $case.Size -eq 2048 -and $report.crossingBlocks -lt 1)) {
            throw 'Missing sliding layout or full-size cross-sector fragments.'
        }
        $table = $report.addressTable
        if ($report.addressTableLocation -ne $expectedTable -or $report.addressTableChecksum -ne 'SHA-256' -or
            $table.InnerWidthMm -le 0 -or $table.Reader.ContentBytes -ne $length) {
            throw "Incorrect address table or reader footprint for $mode."
        }
        if ($case.Table -and ($table.OuterTable.StartLba + $table.OuterTable.Sectors -ne 512 -or
            $table.OuterWidthMm -le 0 -or $report.dataEndLbaExclusive -ge 256)) {
            throw "The outer table must end at the last DVD sector when payload is limited to 50%."
        }
        $expectedMode = if ($mode -eq 'texture-image') { 'open' } else { 'extract' }
        if ($report.readerMode -ne $expectedMode) { throw "The $mode reader mode did not round-trip." }
        if ($case.Action -and ($report.onComplete -ne $case.Action -or $report.media -ne $case.Media)) {
            throw "The $mode profile did not round-trip."
        }
        if ($report.fragmentBytes -ne $case.Size -or $report.crossSector -ne $case.Cross -or
            $report.changedBytesOutsideDataAndMetadata -ne 0) {
            throw "The $mode read-back report does not match the requested placement."
        }

        $process = Start-Process -FilePath $actualReader -WindowStyle Hidden -ArgumentList ('--extract-image "{0}" "{1}"' -f $iso, $target) -PassThru -Wait
        if ($process.ExitCode -ne 0) { throw "The $mode reader exited with $($process.ExitCode)." }
        if ((Get-FileHash -LiteralPath (Join-Path $target 'folder/payload.bin')).Hash -ne (Get-FileHash -LiteralPath $sample).Hash -or
            (Get-FileHash -LiteralPath (Join-Path $target 'credits.txt')).Hash -ne (Get-FileHash -LiteralPath $attachment).Hash) {
            throw "Extracted $mode files differ from the original files."
        }
    }

    foreach ($mode in @('mirrored', 'split', 'outer')) {
        $iso = Join-Path $work.FullName "$mode.iso"
        $actualReader = Join-Path $work.FullName "$mode-setup.exe"
        $table = (Get-Content -LiteralPath (Join-Path $work.FullName "$mode.json") -Raw | ConvertFrom-Json).addressTable
        $sides = if ($mode -eq 'outer') { @('OuterTable') } else { @('InnerTable', 'OuterTable') }
        foreach ($side in $sides) {
            # Corrupt only the checksum trailer in each temporary test image.
            $stream = [IO.File]::Open($iso, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite)
            try {
                $stream.Position = 2048L * ($table.$side.StartLba + $table.$side.Sectors) - 1
                $byte = $stream.ReadByte()
                $stream.Position--
                $stream.WriteByte($byte -bxor 1)
            }
            finally { $stream.Dispose() }
            $destination = Join-Path $work.FullName "$mode-corrupt-$side"
            $result = Start-Process -FilePath $actualReader -WindowStyle Hidden -ArgumentList ('--extract-image "{0}" "{1}"' -f $iso, $destination) -PassThru -Wait
            if ($mode -eq 'mirrored' -and $side -eq 'InnerTable') {
                if ($result.ExitCode -ne 0 -or (Get-FileHash -LiteralPath (Join-Path $destination 'folder/payload.bin')).Hash -ne (Get-FileHash -LiteralPath $sample).Hash) {
                    throw 'Setup could not recover from backup B after damaging the checksum of A.'
                }
            }
            elseif ($result.ExitCode -eq 0) { throw "Setup accepted a corrupt $mode table." }
        }
    }

    foreach ($mode in @('white', 'white-limited')) {
        $iso = Join-Path $work.FullName "$mode.iso"
        $target = Join-Path $work.FullName "$mode-restored"
        $options = if ($mode -eq 'white-limited') { @('--grouping', '100', '--start-percent', '24', '--end-percent', '85', '--safe-zone', '22,22,78,78') } else { @() }
        & $Dotnet $author dvd-pack $source $attachment $iso --placement white --on-complete folder @options
        if ($LASTEXITCODE -ne 0) { throw "Could not author $mode image." }
        $process = Start-Process -FilePath $reader -ArgumentList ('--extract-image "{0}" "{1}"' -f $iso, $target) -WindowStyle Hidden -PassThru -Wait
        if ($process.ExitCode -ne 0 -or
            (Get-FileHash -LiteralPath (Join-Path $target 'credits.txt')).Hash -ne (Get-FileHash -LiteralPath $attachment).Hash) {
            throw "Restoring $mode data failed."
        }
    }
    Write-Output 'DVD placement, four table modes, SHA-256 damage detection, A/B fallback, reader profiles, previews, protected areas and recovery passed.'
}
finally {
    $targetPath = (Resolve-Path -LiteralPath $work.FullName).Path
    $tempPath = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).Path.TrimEnd('\') + '\'
    if ($targetPath.StartsWith($tempPath, [StringComparison]::OrdinalIgnoreCase) -and
        (Split-Path $targetPath -Leaf) -like 'GameDisc-test-*') {
        Remove-Item -LiteralPath $targetPath -Recurse -Force
    }
}
