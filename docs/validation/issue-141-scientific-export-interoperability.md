# Issue #141 scientific export interoperability

Refs #141. Evidence collected on 2026-12-01 UTC from `development/v1` revision
`c520d37095909bb9aa8ac9a60e1c88dc520a6614`. This Tier A documentation slice
covers the scientific writers delivered by #2129 and the current CameraAgent
download path. The acceptance scope is independent decoding of full-sensor
synthetic Mono16 and Bayer RGGB16 exports, including WCS and source provenance.
The parent epic remains open. [#141](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/141)
· [#141 remaining-scope decision](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/141#issuecomment-6298539902)
· [#2129](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2129)
· [PR #2146](https://github.com/HualapaiValley/HVO.SkyMonitor/pull/2146)

**18 of 18 exports passed byte-for-byte sample comparison** across two full-sensor
raster fixtures, three formats, and three WCS cases. Every file matched its writer
receipt's byte count, SHA-256, and raw-source identity. WCSLIB interpreted all
six representable WCS headers. The six unsupported-solve files were byte-for-byte
equal to their no-solve counterparts.

## Audited behavior

The endpoint maps `fits`, `fits.fz`, and `xisf` to the three
`ScientificCaptureExport` formats. Its Gallery route requires `OperationsReadV1`.
It serves GET and HEAD with ranges, a SHA-256 ETag, and an `X-Artifact-SHA256`
response header. The export service checks a retained measured solve against the
artifact ID, raw payload digest, and reconstruction descriptor digest before
asking for a representable celestial WCS.
[Endpoint](../../src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentScientificExportEndpoints.cs)
· [Gallery route](../../src/HVO.SkyMonitor.CameraAgent/Endpoints/CameraAgentGalleryEndpoints.cs)
· [Export service](../../src/HVO.SkyMonitor.CameraAgent.Common/Gallery/CameraAgentScientificExports.cs)

The shipped `.fits.fz` encoder is `FitsTileGzip`. The raw binary-table headers
declare `ZCMPTYPE='GZIP_1'`, and every compressed tile begins with the gzip
member signature. The `.fits.fz` suffix identifies tile-compressed FITS.
Rice (`RICE_1`) is unavailable in this writer, so there are no shipped Rice
exports to validate at this revision.
[FITS writer](../../src/HVO.SkyMonitor.Imaging/Scientific/FitsScientificWriter.cs)
· [Compression follow-up #2145](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/2145)

The harness passed a serialized, source-bound synthetic accepted assessment
through `AstrometricMapping.ToCelestialWcs()`. The measured-projection fixture
exercises the writer boundary with ZPN, with an accepted mapping whose radial
correction the writer cannot represent, and with the solve absent. Actual
plate-solving and durable native-source retrieval have separate acceptance
requirements. The focused Unit evidence below covers the existing writer,
endpoint, staging, and Gallery behavior.
[Assessment and mapping](../../src/HVO.SkyMonitor.Astronomy/Astrometry/AstrometricMapping.cs)
· [Projection selection](../../src/HVO.SkyMonitor.Astronomy/Astrometry/CelestialWcs.cs)

## Readers and pixel identity

Linux x86-64 on Ubuntu 24.04.5 LTS. SDK **10.0.402**, Release build, with .NET
runtime **10.0.15** and Imaging assembly informational version
`0.10.0-dev+c520d37095909bb9aa8ac9a60e1c88dc520a6614`. The run used Python
**3.12.3**, Astropy **7.2.0** (`astropy.io.fits` and WCSLIB **8.4**),
`xisf` **0.9.5**, NumPy **2.4.1**, and Python ElementTree **1.3.0**.
The Python packages were installed in a scratch virtual environment. Standalone
CFITSIO utilities such as `funpack` and `fitsverify` were unavailable.

Astropy opened FITS in both its physical HDU view and its decoded image view.
It verified the FITS HDU structure and returned unsigned 16-bit samples using
`BSCALE=1`, `BZERO=32768`. The independent `xisf` package decoded each XISF
image. ElementTree and Python's binary readers independently checked the XISF
preamble, metadata, attachment, and SHA-256. For every file, the decoded
array was serialized as top-down, row-major, little-endian unsigned 16-bit
samples and compared directly with the Python-generated input buffer. Both
inputs cover the entire simulated sensor at 1×1 binning with zero ROI offset,
no stride padding, and explicit unsigned boundary samples in the first row.

| Input | Width × height | Samples | Raw bytes | Min | Max | Exact sum | Mean (rounded to 12 decimals) | Raw SHA-256 |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| Mono16 | 4096 × 3072 | 12,582,912 | 25,165,824 | 0 | 65,535 | 407,303,654,934 | 32369.586224079132 | `1d09a0eac3cce5c7c513df20fb34216db621723d48ce03d03365eeb71bfc6389` |
| Bayer RGGB16 | 4656 × 3520 | 16,389,120 | 32,778,240 | 0 | 65,535 | 547,632,268,776 | 33414.379098816776 | `b65aeaeaa2054d7b003d2c2a490750a7978cf55b0142bd3e5ae80a9c8e125af3` |

## File sizes and checksums

The ratio is raw raster bytes divided by total file bytes, rounded to eight
decimal places. Values below one include container overhead. Comparing
whole-file FITS to tile-compressed FITS, the solved ratio was **1.36770458**
for Mono16 and **1.04153705** for Bayer RGGB16. The corresponding unsolved
ratios were **1.36754811** and **1.04144556**. These ratios apply to the two
synthetic rasters.

| Artifact | File bytes | Raw/file | Whole-file SHA-256 | Decoded bytes |
| --- | ---: | ---: | --- | --- |
| `mono-zpn.fits` | 25,174,080 | 0.99967204 | `68ed94fb2012ce94ad095011590ad628dbf710af92e27dc2d0533b28df2aa86c` | Exact match |
| `mono-zpn.fits.fz` | 18,406,080 | 1.36725604 | `4311b2b4acb53991b83c5dd2ba91ed1576ee5c277bba209ba004340fd865d847` | Exact match |
| `mono-zpn.xisf` | 25,174,016 | 0.99967459 | `6104762fb28655db6c42c120728eda3702f5837ad0f29ae07945a30211cfe93d` | Exact match |
| `mono-unsupported.fits` | 25,171,200 | 0.99978642 | `e519e6a9fc32ff6b17bcd164cd53f00634eaf27233421d3e1312634352d293f1` | Exact match |
| `mono-unsupported.fits.fz` | 18,406,080 | 1.36725604 | `4e79baf16ccff10f3209bd71a7e06d48dc02f1eb75099fa186a50096fbe41f1c` | Exact match |
| `mono-unsupported.xisf` | 25,169,920 | 0.99983727 | `40cdd34ab467a6a246b7f9e8289d3a67a464dd389350005e60f108da02460de4` | Exact match |
| `mono-absent.fits` | 25,171,200 | 0.99978642 | `e519e6a9fc32ff6b17bcd164cd53f00634eaf27233421d3e1312634352d293f1` | Exact match |
| `mono-absent.fits.fz` | 18,406,080 | 1.36725604 | `4e79baf16ccff10f3209bd71a7e06d48dc02f1eb75099fa186a50096fbe41f1c` | Exact match |
| `mono-absent.xisf` | 25,169,920 | 0.99983727 | `40cdd34ab467a6a246b7f9e8289d3a67a464dd389350005e60f108da02460de4` | Exact match |
| `rggb-zpn.fits` | 32,785,920 | 0.99976575 | `6c611f0c701dd13123370e9cc3cbb7bc5ea55cc2089615c107ad881e25c9edf2` | Exact match |
| `rggb-zpn.fits.fz` | 31,478,400 | 1.04129308 | `cdafb67095235296597899aad59b84b01aed74b9c4490449ee8e45fc0aa895c4` | Exact match |
| `rggb-zpn.xisf` | 32,786,432 | 0.99975014 | `6df34c9e45625b86e2697cd5ce2f3145fb2b778dc9f7a8d2efa164ad51674ab8` | Exact match |
| `rggb-unsupported.fits` | 32,783,040 | 0.99985358 | `55469ace41645838d19385316ca37819585b5e97af410c81f413734dfaf5802c` | Exact match |
| `rggb-unsupported.fits.fz` | 31,478,400 | 1.04129308 | `78df4d1c047eb4ecaab213e8de077a43c267adf2254a2adcf79e406caa0d8718` | Exact match |
| `rggb-unsupported.xisf` | 32,782,336 | 0.99987505 | `d15c2424872dd3dc21cb48c38d83d162ebe16321938a70bfdf227b3dff95eb01` | Exact match |
| `rggb-absent.fits` | 32,783,040 | 0.99985358 | `55469ace41645838d19385316ca37819585b5e97af410c81f413734dfaf5802c` | Exact match |
| `rggb-absent.fits.fz` | 31,478,400 | 1.04129308 | `78df4d1c047eb4ecaab213e8de077a43c267adf2254a2adcf79e406caa0d8718` | Exact match |
| `rggb-absent.xisf` | 32,782,336 | 0.99987505 | `d15c2424872dd3dc21cb48c38d83d162ebe16321938a70bfdf227b3dff95eb01` | Exact match |

## Headers and metadata

### FITS

Astropy validated every physical HDU with `verify("exception")`. The verifier
also checked the 2880-byte alignment, padding, tile descriptors, gzip member
headers, and unsigned decoded geometry. The image metadata below is in the
primary image HDU for `.fits` and the binary table's image header for
`.fits.fz`. The compressed FITS empty primary HDU carries only its structural
keywords.

| Physical header or field | `.fits` | `.fits.fz` |
| --- | --- | --- |
| Primary | `SIMPLE=T`, `BITPIX=16`, `NAXIS=2`, `NAXIS1=width`, `NAXIS2=height` | `SIMPLE=T`, `BITPIX=8`, `NAXIS=0`, `EXTEND=T` |
| Extension | Omitted | `XTENSION='BINTABLE'`, `BITPIX=8`, `NAXIS=2`, `NAXIS1=8`, `NAXIS2=tile count`, `PCOUNT=heap bytes`, `GCOUNT=1`, `TFIELDS=1` |
| Tile fields | Omitted | `TTYPE1='COMPRESSED_DATA'`, `TFORM1='1PB'`, `ZIMAGE=T`, `ZSIMPLE=T`, `ZCMPTYPE='GZIP_1'`, `ZBITPIX=16`, `ZNAXIS=2` |
| Image geometry | `NAXIS1,NAXIS2` = `4096,3072` or `4656,3520` | `ZNAXIS1,ZNAXIS2` = `4096,3072` or `4656,3520` |
| Unsigned scaling | `BZERO=32768`, `BSCALE=1` | `BZERO=32768`, `BSCALE=1` |
| Mono16 tiling | Omitted | `ZTILE1=4096`, `ZTILE2=4`, `NAXIS2=768`, `PCOUNT=18388958` |
| Bayer RGGB16 tiling | Omitted | `ZTILE1=4656`, `ZTILE2=3`, `NAXIS2=1174`, `PCOUNT=31459033`, one row in the last tile |
| Image data or table start | 5760 bytes with ZPN, 2880 bytes otherwise | 8640 bytes, including the primary HDU |
| FITS `CHECKSUM` and `DATASUM` | Omitted | Omitted |

`HVOHASH` is the uppercase raw-source SHA-256. Each writer receipt carries the
separate full output SHA-256 and byte count, independently checked in the
file matrix. On the HTTP path the endpoint uses that full output digest.

### XISF 1.0

Every file had the `XISF0100` signature, the little-endian 32-bit XML length
and a zero reserved word in its 16-byte preamble. The XML root was
`xisf version="1.0"` in the `http://www.pixinsight.com/xisf` namespace. Each
document had one `Image` followed by `Metadata`. The attachment held contiguous
little-endian samples with zero padding before it. The `compression`,
`byteOrder`, and `pixelStorage` attributes were omitted. The verified
`Image` attributes were `geometry`, `sampleFormat="UInt16"`,
`colorSpace="Gray"`, `imageType="Light"`, `location`, and `checksum`.
The checksum value is `sha256:` followed by the matching lowercase raw SHA-256
from the pixel matrix.

| Input | WCS case | `Image@geometry` | XML bytes | `Image@location` |
| --- | --- | --- | ---: | --- |
| Mono16 | ZPN | `4096:3072:1` | 4863 | `attachment:8192:25165824` |
| Mono16 | Unsupported or absent | `4096:3072:1` | 3528 | `attachment:4096:25165824` |
| Bayer RGGB16 | ZPN | `4656:3520:1` | 5202 | `attachment:8192:32778240` |
| Bayer RGGB16 | Unsupported or absent | `4656:3520:1` | 3867 | `attachment:4096:32778240` |

The `Metadata` properties were `XISF:CreationTime` (TimePoint)
`2026-11-26T12:34:58.0000000Z`, `XISF:CreatorApplication` (String)
`HVO.SkyMonitor 0.10.0-dev`, and `XISF:BlockAlignmentSize` (UInt16) `4096`.
Bayer files included `ColorFilterArray pattern="RGGB" width="2" height="2"
name="RGGB Bayer Filter"`. Mono files omitted the element.

### Shared image metadata

XISF carries the following FITS keys in `Image/FITSKeyword` elements and the
listed typed properties in `Image/Property` elements. `ROWORDER` and the Bayer
keys have FITS keywords only. Strings below show their decoded values.

| FITS keyword | Observed value | XISF property and type |
| --- | --- | --- |
| `DATE-OBS` | `2026-11-26T12:34:56.0000000` | `Observation:Time:Start` (TimePoint, with trailing `Z`) |
| `EXPTIME` | `1.25` seconds | `Instrument:ExposureTime` (Float32) |
| `GAIN` | `12` camera control gain | `HVO:Camera:ControlGain` (Float64) |
| `CCD-TEMP` | `-10.5` °C | `Instrument:Sensor:Temperature` (Float32) |
| `INSTRUME` | `Test 'Camera'` | `Instrument:Camera:Name` (String) |
| `SITELAT` | `34.25` degrees | `Observation:Location:Latitude` (Float64) |
| `SITELONG` | `-113.5` degrees east | `Observation:Location:Longitude` (Float64) |
| `SITEELEV` | `1250` metres | `Observation:Location:Elevation` (Float64) |
| `OBSERVAT` | `A & B Observatory` | `Observation:Location:Name` (String) |
| `OBSERVER` | `O'Neil` | `Observer:Name` (String) |
| `ROWORDER` | `TOP-DOWN` | Omitted |
| `BAYERPAT`, `XBAYROFF`, `YBAYROFF` | `RGGB`, `0`, `0` for Bayer, all omitted for Mono16 | Omitted |
| `HVOENC` | `hvo-fits` for both FITS variants, `hvo-xisf` for XISF | `HVO:Encoder:Name` (String) |
| `HVOENCV` | `1.1` | `HVO:Encoder:Version` (String) |
| `HVOOPT` | `compression=none` for FITS, `compression=GZIP_1;zlib=6/Filtered;tileSamples=16384` for tiled FITS, `compression=none;checksum=sha256` for XISF | `HVO:Encoder:Options` (String) |
| `HVOHASH` | Raw SHA-256 from the input matrix in uppercase | `HVO:Source:SHA256` (String) |
| `HVOSRCID` | `10000000-0000-4000-8000-000000000001` (Mono16), `10000000-0000-4000-8000-000000000002` (Bayer) | `HVO:Source:ArtifactId` (String) |
| `HVOCAPID` | `20000000-0000-4000-8000-000000000001` (Mono16), `20000000-0000-4000-8000-000000000002` (Bayer) | `HVO:Source:CaptureId` (String) |
| `HVOSEQ` | `1` (Mono16), `2` (Bayer) | `HVO:Source:CaptureSequence` (Int64) |
| `HVOSOLVE` | Serialized synthetic retained assessment SHA-256 with ZPN, omitted otherwise | `HVO:Source:AstrometrySHA256` (String, ZPN only) |

Receipt media types were `image/fits`, `application/fits`, and
`application/xisf` respectively. The verifier checked each receipt against the
independently parsed header, source data, and whole-file digest.
[Metadata generation](../../src/HVO.SkyMonitor.Imaging/Scientific/ScientificExportMetadata.cs)
· [XISF writer](../../src/HVO.SkyMonitor.Imaging/Scientific/XisfScientificWriter.cs)

## WCS inclusion and omission

The representable fixture used an equidistant fisheye with radial coefficient
`0.02`, encoded as a zenithal polynomial with the CD matrix. The unsupported
fixture changed the native model to equisolid while retaining that coefficient
and a source-bound accepted assessment. The third case supplied no solve.
The following keyword values were read by Astropy from FITS and by ElementTree
from the XISF `FITSKeyword` elements. The two solve digests were also read from
the XISF String property `HVO:Source:AstrometrySHA256`.

| Keyword | ZPN Mono16 | ZPN Bayer RGGB16 | Unsupported or absent |
| --- | --- | --- | --- |
| `CTYPE1`, `CTYPE2` | `RA---ZPN`, `DEC--ZPN` | Same | Omitted |
| `RADESYS`, `EQUINOX`, `LONPOLE` | `FK5`, `2000`, `180` | Same | Omitted |
| `CUNIT1`, `CUNIT2` | `deg`, `deg` | Same | Omitted |
| `CRPIX1`, `CRPIX2` | `2048.5`, `1536.5` | `2328.5`, `1760.5` | Omitted |
| `CRVAL1`, `CRVAL2` | `122.63360604339982`, `24.871381263118714` | Same | Omitted |
| `CD1_1`, `CD1_2` | `0.02539458108379917`, `-0.019191849520088667` | Same | Omitted |
| `CD2_1`, `CD2_2` | `-0.019191849520088653`, `-0.025394581083799172` | Same | Omitted |
| `PV2_0`, `PV2_1`, `PV2_3` | `0`, `1`, `0.02` | Same | Omitted |
| `PCi_j`, `CDELTi`, `WCSAXES` | Omitted | Omitted | Omitted |
| `HVOSOLVE` | `3e5363fc83212bd57405f8efc5988ad91f7145cbdeb2bbf60ad1c25b1206c546` | `91332b6ff9cf740b02ddab4f2bba691ebe5edf7e6564ba1f1813e99378d2c6ba` | Omitted along with the XISF property |

WCSLIB evaluated the optical axis and two off-axis points per file with
one-based FITS coordinates. Across the six ZPN files, the largest absolute
RA or declination difference against the native mapping in FK5 J2000 was
`1.804778549e-12` degrees, within the `5e-8` degree check. All 12
unsupported and absent exports omitted WCS cards and solve provenance while
retaining the common source metadata.

## Existing Unit evidence

Both Release project builds passed with `-warnaserror`, zero warnings, and
zero errors. Counts are executed cases from the TRX reports, including data
rows. The Imaging subset is included in the project total. The CameraAgent
selection covers export capacity and cleanup, endpoint response and reuse,
and scientific download eligibility and lineage in Gallery. The Imaging
selection includes corruption, unsupported source, range of sample codes,
layout, and cancellation checks.

| Unit selection | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| Imaging project, all Unit cases excluding Performance | 602 | 0 | 0 |
| Imaging `ScientificCaptureExportTests` subset | 26 | 0 | 0 |
| CameraAgent export and Gallery selection | 31 | 0 | 0 |

[Imaging tests](../../tests/HVO.SkyMonitor.Imaging.Tests/ScientificCaptureExportTests.cs)
· [Staging tests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Capture/Processing/ScientificExportDurabilityTests.cs)
· [Endpoint tests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Capture/Processing/ScientificExportEndpointTests.cs)
· [Gallery tests](../../tests/HVO.SkyMonitor.CameraAgent.Tests/Components/GalleryDetailTests.cs)

## Remaining #141 open gates

- Roy needs to select representative DSLR and proprietary inputs such as CR3,
  NEF, ARW, or DNG. Prove that immutable camera-native bytes survive capture,
  quarantine, archive, and authenticated streaming or range retrieval with the
  same checksum. Show stable reason codes for corrupt and unsupported inputs
  while acquisition and unrelated lanes continue. [#141](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/141)
- Prove the ordered lineage from the retained native source to the canonical
  linear frame and its derivatives. Qualify decode layout, levels, CFA, and
  metadata with stable decoder and encoder identity, package hash, options
  and historical replay, including full-resolution memory, throughput, and
  storage bounds. This report verifies lineage from the synthetic canonical
  input to each scientific derivative. [#141](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/141)
- Installable third-party decoders and encoders depend on the certified
  extension lifecycle in #140. Built-in format work can proceed within its
  approved scope. [#140](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/140)
- Roy needs to decide on high-bit-depth TIFF, compressed XISF, short animation,
  and layered export products. Layered products need explicit base artifact,
  ordered compatible layers, profile, compositor and encoder selection, plus
  output identity and retrieval evidence. Reuse the delivered bounded
  time-lapse work. [#141 scope](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/141#issuecomment-6298539902)
  · [#433](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/433)
  · [#436](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/436)
  · [#1158](https://github.com/HualapaiValley/HVO.SkyMonitor/issues/1158)

## Reproduce

Run from the root of a Linux x86-64 checkout of the evidence source revision.
Use SDK 10.0.402 and runtime 10.0.15 for file digest comparison. Set `TMPDIR`
to a new, short absolute scratch directory, `HVO_HEAVY_GATE_LOCK` to the shared
build and test lockfile, and `HVO_UNIT_DOCKER_HOST` to a nonexistent Unix socket
URI. Keep these settings in the same shell for the following commands.

```bash
set -euo pipefail
test "$(git rev-parse HEAD)" = c520d37095909bb9aa8ac9a60e1c88dc520a6614
test "$(dotnet --version)" = 10.0.402
: "${TMPDIR:?set a new scratch directory}"
: "${HVO_HEAVY_GATE_LOCK:?set the shared lockfile}"
: "${HVO_UNIT_DOCKER_HOST:?set a nonexistent Unix socket URI}"
export TMPDIR HVO_UNIT_DOCKER_HOST MSBUILDDISABLENODEREUSE=1
unset DOCKER_HOST
umask 077
mkdir -m 0700 "$TMPDIR"
mkdir "$TMPDIR/harness" "$TMPDIR/artifacts"
cp global.json "$TMPDIR/harness/"
python3 -m venv "$TMPDIR/readers"
"$TMPDIR/readers/bin/python" -m pip --disable-pip-version-check --no-cache-dir install \
  astropy==7.2.0 astropy-iers-data==0.2026.11.30.0.36.9 numpy==2.4.1 \
  packaging==26.4 pyerfa==2.0.1.5 PyYAML==6.0.4 xisf==0.9.5 lz4==4.4.5 zstandard==0.25.0
```

<details>
<summary>Fixture generator, exporter harness, and independent verifier</summary>

Save as `fixture.py` under `$TMPDIR`.

```python
import sys
from pathlib import Path

import numpy as np

root = Path(sys.argv[1])
for name, width, height in (("mono", 4096, 3072), ("rggb", 4656, 3520)):
    x = np.arange(width, dtype=np.uint32)
    y = np.arange(height, dtype=np.uint32)[:, None]
    if name == "mono":
        plane = 5*x + 17*y + 59*((x//53) ^ (y//17))
    else:
        cfa = np.array([[1100, 7300], [13900, 25700]], dtype=np.uint32)
        plane = 11*x + 23*y + ((x*y) & 1023) + cfa[y % 2, x % 2]
    raster = (plane & 65535).astype("<u2")
    raster[0, :6] = [0, 1, 32767, 32768, 65534, 65535]
    raster.tofile(root / f"{name}.raw")
```

Save as `harness/Harness.csproj` under `$TMPDIR`.

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="$(SkyMonitorRoot)/src/HVO.SkyMonitor.Imaging/HVO.SkyMonitor.Imaging.csproj" />
  </ItemGroup>
</Project>
```

Save as `harness/Program.cs` under `$TMPDIR`.

```csharp
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using HVO.SkyMonitor.AgentCore;
using HVO.SkyMonitor.Astronomy;
using HVO.SkyMonitor.Imaging;

Console.WriteLine(RuntimeInformation.FrameworkDescription);
Console.WriteLine(typeof(ScientificCaptureExport).Assembly
    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion);

var directory = args.Single();
var start = new DateTimeOffset(2026, 11, 26, 12, 34, 56, TimeSpan.Zero);
var end = start.AddSeconds(1.25);
var site = new ObserverLocation(34.25, -113.5, 1250);
var siteMetadata = new ScientificExportObservation(site.LatitudeDegrees, site.LongitudeDegrees,
    site.ElevationMeters, "A & B Observatory", "O'Neil");
var fixtureHash = Hex(new byte[] { 141 });
var profile = new ProfileIdentityDescriptor("synthetic", "1", fixtureHash);

foreach (var (name, width, height, format, cfa, sequence) in new[]
{
    ("mono", 4096, 3072, CameraPixelFormat.Mono16, ColorFilterArrayPattern.None, 1),
    ("rggb", 4656, 3520, CameraPixelFormat.BayerRggb16, ColorFilterArrayPattern.Rggb, 2)
})
{
    var rawPath = Path.Combine(directory, name + ".raw");
    using var source = File.OpenRead(rawPath);
    var rawSha = Convert.ToHexString(SHA256.HashData(source));
    var layout = new FrameLayoutDescriptor(width, height, width * 2, format, FrameByteOrder.LittleEndian,
        16, 16, FrameSamplePacking.ByteAligned, cfa, 0, 65535, (long)width * height * 2)
    {
        Readout = new(width, height, 0, 0, width, height, 1, 1, FrameBinningAlgorithm.IdentityV1,
            cfa == ColorFilterArrayPattern.Rggb ? 0 : null, cfa == ColorFilterArrayPattern.Rggb ? 0 : null),
        StoredCodeTransform = FrameStoredCodeTransform.IdentityV1,
        LevelCodeSpace = FrameLevelCodeSpace.StoredContainer
    };
    var descriptor = new ReconstructionDescriptor(
        new("synthetic-agent", "synthetic-rig", sequence, Guid.Parse($"20000000-0000-4000-8000-00000000000{sequence}")),
        new(start, start, end, start.AddSeconds(2), start.AddSeconds(3)),
        new(TimeSpan.FromSeconds(1.25), TimeSpan.FromSeconds(1.25), 12, 12, null, null, null, -10.5),
        new(profile, profile, profile, profile, profile), layout,
        new(Guid.Parse($"10000000-0000-4000-8000-00000000000{sequence}"), FrameArtifactRole.Raw, "Test 'Camera'",
            "native", start.AddSeconds(2), [], RecipeIdentityDescriptor.Create("raw", "1.0.0", "capture-v1",
                JsonSerializer.SerializeToElement(new { })), "application/octet-stream", rawSha));

    foreach (var scenario in new[] { "zpn", "unsupported", "absent" })
    {
        var prefix = Path.Combine(directory, $"{name}-{scenario}");
        var observation = siteMetadata;
        if (scenario != "absent")
        {
            var optics = new ProjectionContext(
                scenario == "zpn" ? ProjectionModel.EquidistantFisheye : ProjectionModel.EquisolidFisheye,
                width / 2.0, height / 2.0, 1800, 1800, width, height, ProjectionAperture.Circular,
                Math.Min(width, height) / 2.0 - 16, 72, 243, 17, RadialDistortionK1: 0.02);
            var calibration = new AstrometricCalibration(optics, "synthetic-v1", fixtureHash);
            var frame = new AstrometricFrameContext(descriptor.Capture.CaptureId, descriptor.Artifact.ArtifactId,
                CaptureContractJson.ComputeDescriptorSha256(descriptor), rawSha, fixtureHash, site, start, end,
                "synthetic-v1", fixtureHash);
            var boresight = CoordinateTransforms.HorizontalToEquatorial(new(72, 243), frame.MidpointUtc,
                site.LatitudeDegrees, site.LongitudeDegrees);
            var assessment = new AstrometricFrameAssessment(AstrometricFrameAssessment.CurrentSchemaVersion, "",
                frame, calibration.IdentitySha256, fixtureHash, fixtureHash, AstrometricConventions.SolverVersion,
                fixtureHash, AstrometricConventions.CoordinateModel, AstrometricConventions.Refraction,
                AstrometricConventions.PixelCoordinates, AstrometricSolveMode.Blind, AstrometricAssessmentStatus.Accepted,
                "accepted", "Synthetic measured-fit fixture",
                new(72, 243, 17, 1, boresight.RightAscensionHours, boresight.DeclinationDegrees),
                new(100, 40, 5, 40, 0, 0, 0.7, 0.7), fixtureHash, null);
            assessment = assessment with { IdentitySha256 = Hex(JsonSerializer.SerializeToUtf8Bytes(assessment)) };
            var retained = AstrometricEvidenceJson.Serialize(assessment);
            File.WriteAllBytes(prefix + ".retained.json", retained);
            var mapping = new AstrometricMapping(calibration, AstrometricEvidenceJson.Parse(retained));
            var wcs = mapping.ToCelestialWcs();
            if ((scenario == "zpn") != (wcs?.Projection == "ZPN") || (scenario == "unsupported" && wcs is not null))
                throw new InvalidOperationException("Unexpected WCS representability.");
            // Supply the fixture digest even for the unsupported mapping to check clean provenance omission.
            observation = siteMetadata with { Wcs = wcs, SolutionSha256 = Hex(retained) };
            if (wcs is not null)
            {
                var c = mapping.PrincipalPoint;
                PixelPoint[] points = [c, new(c.X + 301.25, c.Y - 223.5), new(c.X - 755.5, c.Y + 490)];
                var world = points.Select(p => EquatorialPrecession.PrecessToJ2000(
                    mapping.PixelToSky(p)!.EquatorialMeanOfDate, frame.MidpointUtc))
                    .Select(p => new[] { 15 * p.RightAscensionHours, p.DeclinationDegrees });
                File.WriteAllText(prefix + ".wcs.json", JsonSerializer.Serialize(new
                {
                    Wcs = wcs, FitsPixels = points.Select(p => new[] { p.X + 0.5, p.Y + 0.5 }), J2000 = world
                }));
            }
        }

        foreach (var encoding in Enum.GetValues<ScientificExportFormat>())
        {
            var path = prefix + ScientificExportEncoding.For(encoding).Extension;
            source.Position = 0;
            await using var output = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
            var receipt = await ScientificCaptureExport.WriteAsync(source, output, descriptor, encoding, observation);
            if (receipt.ByteLength > ScientificCaptureExport.MaximumOutputBytes(descriptor, encoding, observation))
                throw new InvalidOperationException("Export exceeded its generator staging bound.");
            File.WriteAllText(path + ".receipt.json", JsonSerializer.Serialize(receipt));
        }
    }
}

static string Hex(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
```

Save as `verify.py` under `$TMPDIR`.

```python
import hashlib
import json
import struct
import sys
import xml.etree.ElementTree as ET
from decimal import Decimal
from importlib.metadata import version
from pathlib import Path

import numpy as np
from astropy.io import fits
from astropy.wcs import WCS, _wcs
from xisf import XISF

NS = "{http://www.pixinsight.com/xisf}"
FORMATS = {
    ".fits": ("image/fits", "hvo-fits", "compression=none"),
    ".fits.fz": ("application/fits", "hvo-fits", "compression=GZIP_1;zlib=6/Filtered;tileSamples=16384"),
    ".xisf": ("application/xisf", "hvo-xisf", "compression=none;checksum=sha256"),
}

def sha(data):
    return hashlib.sha256(data).hexdigest()

def assert_map(actual, expected):
    assert len(actual) == len(expected) and dict(actual) == expected, (dict(actual), expected)

def properties(node):
    items = node.findall(NS + "Property")
    result = {p.attrib["id"]: (p.attrib["type"], p.get("value", p.text)) for p in items}
    assert len(items) == len(result)
    return result

def keyword_value(value):
    if value.startswith("'"):
        return value[1:-1].replace("''", "'")
    return float(value) if any(c in value for c in ".eE") else int(value)

def check_xisf(path, expected, width, height, raw, bayer):
    with path.open("rb") as stream:
        signature, header_len, reserved = struct.unpack("<8sII", stream.read(16))
        assert signature == b"XISF0100" and reserved == 0
        root = ET.fromstring(stream.read(header_len))
        assert root.tag == NS + "xisf" and root.attrib == {"version": "1.0"}
        assert [e.tag for e in root] == [NS + "Image", NS + "Metadata"]
        image, meta = root
        mode, offset, size = image.attrib["location"].split(":")
        offset, size = int(offset), int(size)
        assert mode == "attachment" and offset % 4096 == 0 and size == len(raw)
        assert stream.read(offset - 16 - header_len) == bytes(offset - 16 - header_len)
        assert stream.read(size) == raw and stream.read(1) == b""
    assert_map(image.attrib, dict(geometry=f"{width}:{height}:1", sampleFormat="UInt16", colorSpace="Gray",
        imageType="Light", location=f"attachment:{offset}:{size}", checksum=f"sha256:{sha(raw)}"))
    cfa = image.findall(NS + "ColorFilterArray")
    assert [e.attrib for e in cfa] == (
        [{"pattern": "RGGB", "width": "2", "height": "2", "name": "RGGB Bayer Filter"}] if bayer else [])
    keyword_nodes = image.findall(NS + "FITSKeyword")
    keywords = {e.attrib["name"]: keyword_value(e.attrib["value"]) for e in keyword_nodes}
    assert len(keyword_nodes) == len(keywords)
    assert_map(keywords, expected)
    image_properties = {
        "Observation:Time:Start": ("TimePoint", expected["DATE-OBS"] + "Z"),
        "Instrument:ExposureTime": ("Float32", "1.25"),
        "HVO:Camera:ControlGain": ("Float64", "12"),
        "Instrument:Camera:Name": ("String", expected["INSTRUME"]),
        "Instrument:Sensor:Temperature": ("Float32", "-10.5"),
        "Observation:Location:Latitude": ("Float64", "34.25"),
        "Observation:Location:Longitude": ("Float64", "-113.5"),
        "Observation:Location:Elevation": ("Float64", "1250"),
        "Observation:Location:Name": ("String", expected["OBSERVAT"]),
        "Observer:Name": ("String", expected["OBSERVER"]),
    }
    for key, prop in {
        "HVOENC": "Encoder:Name", "HVOENCV": "Encoder:Version", "HVOOPT": "Encoder:Options",
        "HVOSRCID": "Source:ArtifactId", "HVOCAPID": "Source:CaptureId", "HVOHASH": "Source:SHA256",
        "HVOSOLVE": "Source:AstrometrySHA256",
    }.items():
        if key in expected:
            image_properties["HVO:" + prop] = ("String", expected[key])
    image_properties["HVO:Source:CaptureSequence"] = ("Int64", str(expected["HVOSEQ"]))
    assert_map(properties(image), image_properties)
    assert_map(properties(meta), {
        "XISF:CreationTime": ("TimePoint", "2026-11-26T12:34:58.0000000Z"),
        "XISF:CreatorApplication": ("String", "HVO.SkyMonitor 0.10.0-dev"),
        "XISF:BlockAlignmentSize": ("UInt16", "4096"),
    })
    pixels = XISF(str(path)).read_image(0)
    assert pixels.shape == (height, width, 1)
    return pixels[:, :, 0], keywords, (header_len, offset)

def check_fits(path, expected, width, height, length, tiled):
    image_cards = dict(SIMPLE=True, BITPIX=16, NAXIS=2, NAXIS1=width, NAXIS2=height,
        BSCALE=1, BZERO=32768)
    with fits.open(path, memmap=False, uint=True, disable_image_compression=True) as hdus:
        hdus.verify("exception")
        assert len(hdus) == (2 if tiled else 1)
        image = hdus[1 if tiled else 0]
        header = image.header
        offset = image.fileinfo()["datLoc"]
        assert offset % 2880 == 0
        if tiled:
            assert_map(hdus[0].header, dict(SIMPLE=True, BITPIX=8, NAXIS=0, EXTEND=True))
            assert image.fileinfo()["hdrLoc"] == 2880
            rows = 16384 // width
            count = (height + rows - 1) // rows
            heap = header["PCOUNT"]
            assert_map(header, dict(XTENSION="BINTABLE", BITPIX=8, NAXIS=2, NAXIS1=8, NAXIS2=count,
                PCOUNT=heap, GCOUNT=1, TFIELDS=1, TTYPE1="COMPRESSED_DATA", TFORM1="1PB",
                ZIMAGE=True, ZSIMPLE=True, ZCMPTYPE="GZIP_1", ZBITPIX=16, ZNAXIS=2,
                ZNAXIS1=width, ZNAXIS2=height, ZTILE1=width, ZTILE2=rows, BSCALE=1, BZERO=32768) | expected)
            payload = count * 8 + heap
            with path.open("rb") as stream:
                stream.seek(offset)
                tiles = list(struct.iter_unpack(">ii", stream.read(count * 8)))
                heap_start = offset + count * 8
                cursor = 0
                for size, relative in tiles:
                    assert size > 0 and relative == cursor
                    stream.seek(heap_start + relative)
                    assert stream.read(3) == b"\x1f\x8b\x08"
                    cursor += size
                assert cursor == heap
            details = (offset, heap, rows, count)
        else:
            assert_map(header, image_cards | expected)
            payload = width * height * 2
            details = (offset,)
        tail = (-payload) % 2880
        assert length == offset + payload + tail
        with path.open("rb") as stream:
            stream.seek(offset + payload)
            assert stream.read() == bytes(tail)
    with fits.open(path, memmap=False, uint=True) as images:
        image = images[1 if tiled else 0]
        assert isinstance(image, fits.CompImageHDU if tiled else fits.PrimaryHDU)
        assert_map(image.header, image_cards | expected)
        return image.data, dict(header), details

print("Python", sys.version.split()[0], "Astropy", version("astropy"), "WCSLIB", _wcs.WCSLIB_VERSION,
      "xisf", version("xisf"), "NumPy", np.__version__, "ElementTree", ET.VERSION)
root = Path(sys.argv[1])
for name, width, height, seq in (("mono", 4096, 3072, 1), ("rggb", 4656, 3520, 2)):
    raw = (root / f"{name}.raw").read_bytes()
    truth = np.frombuffer(raw, dtype="<u2").reshape(height, width)
    raw_sha = sha(raw)
    total = int(truth.sum(dtype=np.uint64))
    print("PIXELS", name, truth.size, len(raw), int(truth.min()), int(truth.max()),
          total, f"{Decimal(total)/truth.size:.12f}", raw_sha)
    common = {
        "DATE-OBS": "2026-11-26T12:34:56.0000000", "EXPTIME": 1.25, "GAIN": 12, "INSTRUME": "Test 'Camera'",
        "CCD-TEMP": -10.5, "SITELAT": 34.25, "SITELONG": -113.5, "SITEELEV": 1250,
        "OBSERVAT": "A & B Observatory", "OBSERVER": "O'Neil", "ROWORDER": "TOP-DOWN",
        "HVOENCV": "1.1", "HVOSEQ": seq, "HVOHASH": raw_sha.upper(),
        "HVOSRCID": f"10000000-0000-4000-8000-00000000000{seq}",
        "HVOCAPID": f"20000000-0000-4000-8000-00000000000{seq}",
    }
    if seq == 2:
        common |= dict(BAYERPAT="RGGB", XBAYROFF=0, YBAYROFF=0)
    digests = {}
    for scenario in ("zpn", "unsupported", "absent"):
        prefix = root / f"{name}-{scenario}"
        retained = Path(f"{prefix}.retained.json")
        if scenario != "absent":
            frame = json.loads(retained.read_bytes())["Frame"]
            assert frame["SourceArtifactId"] == common["HVOSRCID"]
            assert frame["CaptureId"] == common["HVOCAPID"]
            assert frame["SourcePayloadSha256"] == raw_sha.upper()
        else:
            assert not retained.exists()
        wcs = {}
        if scenario == "zpn":
            mapping = json.loads(Path(f"{prefix}.wcs.json").read_bytes())
            model = mapping["Wcs"]
            assert model["Projection"] == "ZPN" and model["ZenithalCubic"] == 0.02
            wcs = dict(RADESYS="FK5", EQUINOX=2000, CTYPE1="RA---ZPN", CTYPE2="DEC--ZPN",
                CUNIT1="deg", CUNIT2="deg", CRPIX1=width/2 + 0.5, CRPIX2=height/2 + 0.5,
                CRVAL1=model["RightAscensionDegrees"], CRVAL2=model["DeclinationDegrees"],
                CD1_1=model["Cd11"], CD1_2=model["Cd12"], CD2_1=model["Cd21"], CD2_2=model["Cd22"],
                LONPOLE=180, PV2_0=0, PV2_1=1, PV2_3=0.02, HVOSOLVE=sha(retained.read_bytes()))
            print("WCS", name, json.dumps(wcs))
        for extension, (media, encoder, options) in FORMATS.items():
            path = Path(f"{prefix}{extension}")
            with path.open("rb") as stream:
                digest = hashlib.file_digest(stream, "sha256").hexdigest()
            length = path.stat().st_size
            receipt = json.loads(Path(f"{path}.receipt.json").read_bytes())
            assert receipt == {
                "Encoding": dict(MediaType=media, Extension=extension, Encoder=encoder, Version="1.1", Options=options),
                "ByteLength": length, "Sha256": digest.upper(),
                "Source": dict(ArtifactId=common["HVOSRCID"], CaptureId=common["HVOCAPID"],
                    CaptureSequence=seq, Sha256=raw_sha.upper()),
            }
            expected = common | wcs | dict(HVOENC=encoder, HVOOPT=options)
            if extension == ".xisf":
                pixels, cards, details = check_xisf(path, expected, width, height, raw, seq == 2)
            else:
                pixels, cards, details = check_fits(path, expected, width, height, length, extension == ".fits.fz")
            assert pixels.shape == truth.shape and pixels.dtype.kind == "u" and pixels.dtype.itemsize == 2
            assert pixels.astype("<u2", copy=False).tobytes(order="C") == raw
            if wcs:
                header = fits.Header({k: cards[k] for k in wcs if k != "HVOSOLVE"})
                angles = WCS(header).all_pix2world(mapping["FitsPixels"], 1)
                error = float(np.max(np.abs(angles - mapping["J2000"])))
                assert error < 5e-8, (path.name, angles, mapping["J2000"], error)
                print("WCS_ERROR_DEG", path.name, f"{error:.10g}")
            digests[scenario, extension] = digest
            print("EXPORT", path.name, length, f"{len(raw)/length:.8f}", digest, *details)
    for extension in FORMATS:
        assert (root / f"{name}-unsupported{extension}").read_bytes() == (root / f"{name}-absent{extension}").read_bytes()
        assert digests["zpn", extension] != digests["absent", extension]
    print("SOLVED_UNCOMPRESSED_TO_TILED", name,
          f"{(root / f'{name}-zpn.fits').stat().st_size/(root / f'{name}-zpn.fits.fz').stat().st_size:.8f}")
```

</details>

The fixture script generates the raw buffers before the harness opens them.
The harness serializes the retained assessment and writes the exports through
the compiled Imaging assembly. The verifier reads the emitted files and
recalculates the results recorded above.

```bash
"$TMPDIR/readers/bin/python" "$TMPDIR/fixture.py" "$TMPDIR/artifacts"
flock --close "$HVO_HEAVY_GATE_LOCK" dotnet build "$TMPDIR/harness/Harness.csproj" \
  -c Release -warnaserror -p:SkyMonitorRoot="$PWD"
flock --close "$HVO_HEAVY_GATE_LOCK" dotnet --fx-version 10.0.15 \
  "$TMPDIR/harness/bin/Release/net10.0/Harness.dll" "$TMPDIR/artifacts"
"$TMPDIR/readers/bin/python" "$TMPDIR/verify.py" "$TMPDIR/artifacts"
```

Use the two explicit test projects. The invalid Docker socket is scoped to
the Unit invocations.

```bash
flock --close "$HVO_HEAVY_GATE_LOCK" bash -euo pipefail -c '
  imaging=tests/HVO.SkyMonitor.Imaging.Tests/HVO.SkyMonitor.Imaging.Tests.csproj
  camera=tests/HVO.SkyMonitor.CameraAgent.Tests/HVO.SkyMonitor.CameraAgent.Tests.csproj
  unit="TestCategory=Unit&TestCategory!=Performance"
  camera_export="FullyQualifiedName~ScientificExport|FullyQualifiedName~ScientificDownloads|FullyQualifiedName~Detail_RetainsExactLineageRecipesNodesAndDirectEndpointsInTechnicalDisclosure"

  dotnet build "$imaging" -c Release -warnaserror
  env DOCKER_HOST="$HVO_UNIT_DOCKER_HOST" dotnet test "$imaging" -c Release --no-build \
    --filter "$unit" --results-directory "$TMPDIR/results" --logger "trx;LogFileName=imaging.trx"
  dotnet build "$camera" -c Release -warnaserror
  env DOCKER_HOST="$HVO_UNIT_DOCKER_HOST" dotnet test "$camera" -c Release --no-build \
    --filter "$unit&($camera_export)" --results-directory "$TMPDIR/results" --logger "trx;LogFileName=cameraagent.trx"
'

python3 - <<'PY'
import os
import xml.etree.ElementTree as ET
from pathlib import Path

for report in sorted((Path(os.environ["TMPDIR"]) / "results").glob("*.trx")):
    root = ET.parse(report)
    totals = root.find(".//{*}Counters")
    print(report.name, {k: totals.attrib[k] for k in ("total", "passed", "failed", "notExecuted")})
    if report.name == "imaging.trx":
        ids = {t.attrib["id"] for t in root.findall(".//{*}UnitTest")
               if t.find("{*}TestMethod").attrib["className"].endswith(".ScientificCaptureExportTests")}
        cases = [r for r in root.findall(".//{*}UnitTestResult") if r.attrib["testId"] in ids]
        print("Imaging export cases", len(cases), "passed", sum(r.attrib["outcome"] == "Passed" for r in cases))
PY
```

From a checkout of the documentation candidate with `origin/development/v1`
fetched, run the classifier on the candidate range, the documentation and
changelog checks, and the merge simulation. The target profile is
`development/v1` Preflight and Build and Unit. Remove the scratch harness,
artifacts, and reader environment after collecting the results.

```bash
./scripts/ci:classify pull_request "$(git merge-base origin/development/v1 HEAD)" HEAD
./scripts/docs:audit-operations
./scripts/release:changelog --check
git diff --check origin/development/v1...HEAD
git merge-tree --write-tree origin/development/v1 HEAD
python3 -c 'import os, shutil; shutil.rmtree(os.environ["TMPDIR"])'
```
