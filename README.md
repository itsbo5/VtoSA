# VtoSA

VtoSA is a command-line converter with a .NET library and a local web interface for bringing GTA V and FiveM assets into Multi Theft Auto: San Andreas.

It handles common GTA V asset formats, including `.ydr`, `.ydd`, `.yft`, `.ytd`, `.ybn`, `.ymap`, and `.ytyp` files stored in unencrypted `RSC7` containers. It can also read unencrypted `OPEN` and `NONE` `.rpf` archives.

The main goal is to make these assets usable in MTA without having to manually rebuild every model, texture, collision file, or resource from scratch.

## What it converts

The converter produces the following file types:

### DFF – Models

Exports models in RenderWare 3.6 format (`0x1803FFFF`), with the plugins and structure expected by GTA San Andreas.

**World objects and buildings**
- Generates day and night vertex colours through a lighting bake.
- Handles 2DFX lights and the San Andreas day/night building pipeline.
- Merges YMAP placements into map chunks.
- Generates a separate `_lod.dff` for each merged chunk.

**Vehicles**
- Rebuilds the model hierarchy using San Andreas frames.
- Handles paint, light and other vehicle markers.
- Writes MatFX, reflection and specular material plugins.
- Supports embedded COL3 collision data.
- Includes optional triangle reduction for large models.

### TXD – Textures

Writes PC Direct3D 9 texture dictionaries.

- Supports DXT1 for textures without alpha.
- Supports DXT3 by default for alpha textures, with DXT5 and 8888 also available.
- Generates mipmaps.
- Resizes textures when they exceed the configured limit.
- Keeps texture names within the 31-character limit and matches them to the names used by DFF materials.

### COL – Collision

Creates San Andreas COL3 collision files using GTA V `.ybn` data or collision information embedded in the source asset.

If usable collision data is unavailable, the converter can generate a box or convex-hull fallback.

Vehicle collision uses the San Andreas vehicle layout, including spheres, damage pieces, faces and shadow geometry.

### Vehicle damage

Vehicle damage is generated using the native San Andreas damage system. No shaders are required.

The converter can:
- Generate `_ok` and `_dam` model parts.
- Create damaged versions of vehicle meshes.
- Split body panels into separate parts when the original GTA V model does not contain the required bones.
- Generate collision damage zones.
- Produce a suggested `handling.cfg` configuration.

More details are available in [docs/VEHICLE_DAMAGE.md](docs/VEHICLE_DAMAGE.md).

## MTA resource generation

The converter can also generate the resource files needed to use converted assets in MTA.

**Vehicle resources**

Each vehicle gets its own `mta_<vehicle>/` directory containing:

- `client.lua` – Model replacement and vehicle hit reporting.
- `server.lua` – Handling configuration, synchronized damage and vehicle commands.

The generated scripts include `/veh`, `/dmgtest` and `/dmgfix`.

**Map resources**

Converted maps are written to a `<map>_mta/` directory containing:

- `meta.xml`
- `client.lua`
- `lights.json`

These resources handle map placement, merged chunks, LOD models and generated lights. An optional HLSL glow shader can also be included.

## Reports and validation

Every conversion writes information to the `reports/` directory.

Depending on the asset and conversion stage, the output includes:
- Individual `.report.json` and `.report.log` files.
- `batch-report.json` for the complete conversion.
- `memory-report.txt` and `memory-report.json` for memory usage.

The converter also performs checks on the files it writes. It reopens DFF, TXD and COL files to verify their headers, versions, vertex limits, texture references, model bounds and triangle winding.

Vehicles receive additional QC checks for prelighting, glass transparency, texture names, collision data, light markers, lens reflections and coronas. A vehicle with no detected lights is treated as a failed QC check.

Map chunks are checked against sampled source vertices, and additional results are written to `reports/<map>_clusters.txt`.

A failed check marks the corresponding asset as Failed.

---

## Requirements

- .NET 8 SDK
- CodeWalker.Core (included in `third_party/`) for RSC7 parsing.
- BCnEncoder.Net 2.3.0 for BC1–BC7 decoding and DXT encoding.

No external image library is used. Texture resizing, mipmap generation and PNG previews are handled by the converter itself in `Textures/RgbaImage.cs`.

## Building

Build the solution in Release mode:

```powershell
dotnet build GTA5toMTA.sln -c Release
```

## Running

The CLI accepts either an individual file or a directory. When given a directory, it scans its contents recursively, making it suitable for processing a FiveM `stream/` folder.

```powershell
./src/GTA5toMTA.Cli/bin/Release/net8.0/gta5tomta.exe convert ./stream ./output
```

The output directory contains the converted assets and a `reports/` folder.

## Commands

| Command | Description |
|---|---|
| `convert <input> <output> [options]` | Convert an asset or scan a directory recursively. |
| `dump-profile <file.json>` | Generate a default vehicle profile for editing. |
| `check-profile <file.json>` | Validate a vehicle profile and show the changes it applies. |
| `dump-light-presets <file.json>` | Export the built-in light presets used for base-game props in YMAPs. |
| `dffopt <file.dff\|folder>... -o <folder> [options]` | Optimize DFF files. |
| `txdopt <file.txd\|folder>... -o <folder> [--max-size N]` | Optimize TXD files by resizing and recompressing textures. |
| `dump-dffopt-profile <vehicle\|map\|prop\|ped> <file.json>` | Generate an optimizer profile for editing. |
| `ids list \| assign <name> <id> \| free <name> \| pool <from> <to> \| check [--output dir] [--registry file]` | Manage and validate model IDs. |

The DFF optimizer supports lossless cleanup, stripping, trimming, optional hidden-face removal and mesh simplification. Its simplification presets are `light`, `medium` and `heavy`.

See [docs/DFF_OPTIMIZER.md](docs/DFF_OPTIMIZER.md) for details.

Model ID management uses `model_ids.json` by default. See [docs/PART8_FIXES.md](docs/PART8_FIXES.md#87-model-id-registry).

## Conversion options

The `convert` command supports the following options:

| Option | Description |
|---|---|
| `--config <file.json>` | Load conversion settings from a JSON configuration file. |
| `--dry-run` | Parse the input and generate reports without writing converted files or updating the cache. |
| `--vehicle-profile <file.json>` | Load vehicle mapping tables for shaders, frame names and marker colours. |
| `--shared-ytd <file.ytd>` | Add an external texture dictionary. Can be specified more than once. |
| `--decimate off\|150k\|100k\|60k\|light\|balanced\|aggressive\|<triangles>` | Set the vehicle triangle budget. |
| `--fidelity-obj` | Export source and converted OBJ files for geometry comparison. |
| `--alpha-format dxt3\|dxt5\|8888` | Select the format used for textures with alpha. |
| `--debug-preview` | Generate OBJ previews of converted vehicles. |
| `--light-presets <file.json>` | Load custom light presets for YMAP props. |
| `--hlsl` | Include the optional emissive glow shader in map resources. |
| `--no-lod` | Disable LOD generation. |
| `--no-mta-resource` | Skip MTA resource generation. |
| `--no-light-bake` | Disable the lighting bake. |
| `--threads N` | Set the number of worker threads. Defaults to all available cores. |
| `--max-memory MB` | Limit how much memory the job scheduler allows active jobs to use. |
| `--memory-warn MB` | Print warnings when DFF or TXD files exceed the specified size. |
| `--no-cache` | Ignore cached conversion results and process everything again. |
| `--allow-standins` | Use grey placeholder textures when a texture cannot be found. |
| `--id-registry <file.json>` | Load a model ID registry. Defaults to `engineRequestModel`. |
| `--cluster auto\|small\|medium\|large\|manual` | Choose how YMAP entities are grouped into merged chunks. |
| `--clusters N` | Set the number of clusters when using manual clustering. |
| `--cluster-radius M` | Set the maximum cluster radius in metres. Defaults to 100. |
| `--no-instancing` | Disable instancing and merge repeated props and doors into the map chunks instead. |

### A few option details

Vehicle decimation is disabled by default, meaning the original triangle count is preserved.

The available presets are:

| Preset | Triangle budget |
|---|---:|
| `light` | 150,000 |
| `balanced` | 100,000 |
| `aggressive` | 60,000 |

The damaged vehicle meshes are included in the budget. Simplification uses bounded-error reduction and a separate fidelity check. With `--dry-run`, the converter prints the planned reduction for each part without processing the geometry.

For external textures, `--shared-ytd` can be useful when a vehicle references shared dictionaries such as GTA V's `vehshare.ytd`.

## Configuration

Conversion settings can also be loaded from a JSON file using `--config`.

All configuration keys are optional and case-insensitive. The parser accepts comments and trailing commas. Unknown keys are treated as errors; the converter reports them, suggests similar known keys when possible and exits before writing any output.

The sample configuration is available in [config.sample.json](config.sample.json).

| Setting | Default | Description |
|---|---|---|
| `MaxTextureSize` | `1024` | Maximum texture dimension before resizing. |
| `ForcePowerOfTwo` | `true` | Resize textures to power-of-two dimensions. |
| `TextureQuality` | `Balanced` | Texture processing quality: `Fast`, `Balanced` or `Best`. |
| `AlphaTextureFormat` | `Dxt3` | Alpha texture format: `Dxt3`, `Dxt5` or `Rgba8888`. |
| `VehicleDecimation` / `VehicleTriangleBudget` | `Off` / `0` | Vehicle simplification preset or explicit triangle budget. |
| `WriteFidelityObj` | `false` | Export OBJ files for source/output geometry comparison. |
| `VehicleProfilePath` / `SharedYtdPaths` | – | Vehicle profile and additional texture dictionary paths. |
| `PolyBudget` | `0` | Triangle budget for props. Zero disables reduction. |
| `VehicleMode` | `Auto` | Vehicle detection mode: `Auto`, `ForceVehicle` or `PropOnly`. |
| `CollisionMode` | `YbnOrAuto` | Collision generation mode. |
| `UseMapCollisionYbn` | `true` | Use YBN collision data when generating merged map chunks. |
| `GtaMaterialsDatPath` / `SurfaceOverrides` | – | GTA V material mapping and custom surface overrides. |
| `CollisionMinPartSize` | `1.0` | Minimum collision part size in metres. |
| `DoorwayMinWidth` | `0.7` | Minimum doorway width used when filtering render-mesh collision. |
| `WriteCollisionPreview` | `true` | Export OBJ previews of generated collision. |
| `PivotMode` | `Keep` | Pivot handling mode. |
| `ScaleFactor` | `1.0` | Uniform scale applied to geometry and collision. |
| `OutputPrefix` / `OutputSuffix` | `""` | Prefix or suffix added to output filenames. |
| `MergeYmapEntities` | `true` | Merge YMAP placements into map chunks. |
| `YmapMergeTargetChunks` | `3` | Target number of chunks for automatic merging. |
| `YmapMaxPieceTriangles` | `40000` | Maximum triangle count for a single placed-model piece. |
| `EnableDayNightLighting` / `Bake*` | `true` | Enable vertex lighting and day/night baking. |
| `GenerateLodModels` | `true` | Generate LOD models for map chunks. |
| `LodTriangleRatio` | `0.2` | Target LOD triangle ratio. |
| `HdDrawDistance` / `LodDrawDistance` | `170` / `300` | Upper draw-distance limits for HD and LOD models. |
| `DrawDistanceRadiusMultiplier` / `LodDrawDistanceRadiusMultiplier` | `3` / `6` | Draw-distance multipliers based on chunk radius. |
| `MinDrawDistance` | `80` | Minimum chunk draw distance. |
| `MaxChunkRadius` | `100` | Maximum chunk radius before further tiling. |
| `ClusterPreset` | `Auto` | YMAP clustering preset. |
| `InstanceRepeatedProps` | `true` | Instance repeated props instead of merging them. |
| `InstanceMinRepeats` | `3` | Minimum repeat count before instancing. |
| `SeparateModelPatterns` | door/gate/... | Model name patterns that should remain separate. |
| `MaxClusterTextureMB` | `16` | Maximum texture memory per cluster. |
| `ModelIdRegistryPath` | – | Path to a model ID registry. |
| `AllowTextureStandIns` | `false` | Allow placeholder textures for missing references. |
| `MaxThreads` | `0` | Worker thread limit. Zero uses all available cores. |
| `MaxMemoryMB` | `0` | Memory limit. Zero disables the limit. |
| `EnableCache` | `true` | Enable conversion caching. |

For collision generation, `CollisionMode` supports:

- `Disabled`
- `YbnOrAuto`
- `YbnOrBox`
- `YbnOrConvexHull`
- `YbnOnly`

With `YbnOrAuto`, assets without YBN collision can use their render geometry when it is at least `MeshCollisionMinSize` metres across. This collision is generated from the visible mesh, so it can preserve openings and doorways rather than producing a solid bounding box.

The complete list of configuration settings and their comments is available in `ConversionConfig.cs`.

## Web interface

A local web interface is included for users who prefer not to work entirely through the command line.

Start it with:

```powershell
dotnet run --project src/GTA5toMTA.Web/GTA5toMTA.Web.csproj -c Release
```

By default, the interface is available at:

`http://127.0.0.1:5085`

If that port is already in use, the application selects the next available port.

The interface allows you to upload assets, adjust conversion settings, inspect reports and download the results as a ZIP archive.

The web interface was not included in the stage 1–6 verification process and has not been fully retested. The DFF optimizer page (`/dffopt.html`), accessible from the home page, was manually tested in a browser.

## Cache and interrupted conversions

Conversion jobs are recorded in a cache journal. When a job finishes, its result is recorded so it does not need to be repeated on the next run.

If the process is interrupted by Ctrl+C, the converter finishes active jobs, saves the cache and exits with code `2`. Running the same command again resumes the unfinished work.

The same recovery mechanism applies after a crash or forced termination, using the last completed entries in the journal.

Exit codes:

| Code | Meaning |
|---|---|
| `0` | Conversion completed successfully. |
| `1` | Conversion failure or invalid arguments. |
| `2` | Conversion cancelled or interrupted. |

The output is designed to be byte-identical regardless of the number of worker threads used.



## Current status

The converter has been tested through its automated tests and by inspecting the files produced from the available sample assets.

The written output is reopened and checked after conversion, and the individual stage documents describe what was tested and what remains unverified.

**Important:** Converted assets have not yet been tested inside GTA San Andreas or Multi Theft Auto in-game. Passing the file checks does not guarantee that every model, texture, collision or script will behave correctly in the game.

Some limitations are worth keeping in mind:

- **Materials:** Diffuse textures, material colours, alpha and supported San Andreas plugins are handled. GTA V normal and specular maps are not transferred because the San Andreas fixed-function pipeline does not provide equivalent material slots.
- **Vehicle handling:** The generated `handling.txt` is an estimate based on the vehicle's dimensions. Mass, turn mass, drag and centre of mass are calculated from the model, while the remaining values are based on the stock Huntley. GTA V `handling.meta` is not read.
- **Collision range:** COL3 collision vertices use 16-bit fixed-point coordinates, limiting them to approximately ±256 metres from the model origin. Merged map chunks keep their entities within 240 metres.
- **Encrypted assets:** Encrypted FiveM escrow (`FXAP`), `RSC8` containers and encrypted RPF archives are not supported and are skipped.


## Legal

Only use this tool with assets you own or have permission to convert.
VtoSA does not attempt to decrypt protected files, bypass FiveM escrow, remove DRM or circumvent access controls. Encrypted and unsupported files are reported and skipped rather than processed.