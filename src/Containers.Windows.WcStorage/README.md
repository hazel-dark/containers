# Windows Container Storage

Call `WcStorageExports` in the `Containers.Windows.WcStorage` namespace for the eight managed entry points. The assembly selects the underlying behavior for the running Windows build. Each method returns a signed HRESULT. A descriptor span supplies the native array and count. The existing component APIs are also available. [Managed signatures](WcStorageExports.cs)

| Method                     | Arguments in order                                                                         |
|----------------------------|--------------------------------------------------------------------------------------------|
| `WcAttachFilterEx`         | Job handle, isolation mode, scratch root, parent layers, nesting mode                      |
| `WcCreateSandboxStubFiles` | Sandbox root, parent layers, source directory, target directory, expand flag, nesting mode |
| `WcDestroyLayer`           | Layer path, 32-bit recursion flag                                                          |
| `WcDetachFilterEx`         | Volume mount point, nesting mode                                                           |
| `WcExportLayerEx`          | Layer root, optional scratch root, transport directory, parent layers, nesting mode        |
| `WcImportLayerEx`          | Transport directory, layer root, parent layers, layer format, nesting mode                 |
| `WcInitializeSandbox`      | Sandbox root, parent layers, nesting mode                                                  |
| `WcInitializeSandboxEx`    | Sandbox root, registry root, parent layers, nesting mode                                   |

`WcInitializeSandboxEx` waits for the filesystem and registry callbacks. Each logs its own operation failure. Successful dispatch can return `S_OK` with an incomplete sandbox. Managed callback diagnostics carry the component and HRESULT on EventSource `Containers-Windows-WcStorage-SandboxInitialization`. The synchronous `WcInitializeSandbox` returns its filesystem failure directly.

## Volume detach

`Containers.Windows.WcStorage.dll` is a .NET 10 x64 assembly for Windows Server 2022 and 2025. Call `WcStorageFilter.Detach(volumeMountPoint, mode)` to detach a WCIFS instance from a volume. The project can be copied and built on its own. CsWin32 and its SDK metadata are build-time dependencies.

Pass a drive root, mounted folder, or volume GUID path ending in `\`. Mode `0` selects `wcifs Instance`, and mode `1` selects `wcifs Outer Instance`. Detach affects the selected named instance for the entire volume. Use a volume whose WCIFS lifecycle you control. The API returns a signed HRESULT, with zero for success. [GetVolumeNameForVolumeMountPointW](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-getvolumenameforvolumemountpointw) · [FilterDetach](https://learn.microsoft.com/en-us/windows/win32/api/fltuser/nf-fltuser-filterdetach)

An invalid mode or null mount point returns `E_INVALIDARG`. An embedded NUL terminates the mount path. If volume resolution fails, the method returns the resolver’s last error as an HRESULT, or `E_FAIL` if the resolver supplies no error code. An empty or unterminated volume name returns an invalid-data error. A failed detach returns the HRESULT from `FilterDetach`.

## Layer transport manifests

`WcStorageLayerTombstones.Read(transportDirectory)` returns the ordered paths from a layer export's `tombstones.txt`. `Write(transportDirectory, paths)` emits the same text format to a caller-owned transport directory. To work with buffers, use `Parse(ReadOnlySpan<byte>)` and `Serialize(IReadOnlyList<string>)`. The native readers and writers form part of the larger WC Storage layer import and export operations.

## Offline registry and prepared layers

`WcStorageLayerCleanup.DestroyOwnedLayer(ownedImageDirectory, layerName, recursive)` removes one direct child of an owned image directory on a directly mounted NTFS volume. Use the directory's exact on-disk spelling and run after its users release the layer. A failure can leave a partially removed layer. A nonrecursive call can remove files and then fail because a child directory still exists. Use `DestroyLayer(layerPath, recursive)` when you have the full layer path. Access-denied recovery enables the primary process token’s assigned take-ownership and restore privileges, in that order, and leaves them enabled. An impersonating thread continues to perform file operations under its own identity.

`WcStorageLayerImport.ImportBaseLayer(transportDirectory, layerRoot)` imports an ordinary base layer into an existing local directory under the caller’s exclusive control. Existing files outside the incoming entry names can remain. A colliding entry stops import at that point. `ImportWithRegistryFinalization(transportDirectory, layerRoot, parents)` extracts entries using native format 1 and runs registry finalization. Parents are ordered nearest first. An import failure can leave files in the destination. The caller needs the Windows access rights for a backup restore, including file security.

`WcStorageLayerExport.ExportLayer(layerRoot, scratchRoot, transportDirectory, parentLayers)` takes image directory descriptors and an optional nesting mode. Use a stable output directory outside the layer, scratch and parent trees. A parentless export can write the transport on the same volume. Existing unrelated output files are permitted. Entries colliding with `Files`, `Hives` or their sidecars fail as encountered. The final write replaces an existing ordinary `tombstones.txt`. File data referenced by a placeholder must come from a supplied image layer.

`WcStorageRegistrySandbox.Initialize(stateDirectory)` creates the five new delta hives in a fresh sandbox state directory. `WcStorageRegistryLayer.Import(layerRoot, parents)` consumes the offline hives already extracted into a layer. Supply parents in order from immediate parent to base image, or an empty span for a base layer. A failure can leave completed files in place.

`WcStorageLayerExport.ExportPreparedLayer(layerRoot, scratchRoot, fileSystemLayers, nestingMode, transportDirectory)` exports from caller-owned prepared filesystem roots. Supply the original layer IDs, an existing output directory outside the input trees, and `null` for scratchRoot to read the layer’s Files directory. Each callback stream carries at most one entry. The standalone transport reader and writer are also available individually.

The offline registry primitives use System32 `offreg.dll`.

When the input is a fully staged parentless layer, `WcStorageBaseLayer.FinalizePreparedBase` copies its five registry hives and restores the imported directories’ basic metadata. Pass the imported directory paths and metadata in encounter order and close the last staged entry first. `registryOnly: true` selects the native format that omits directory restoration. The exporter captures an existing caller impersonation token before starting the read worker.

`WcStorageImportedFiles.FinalizeAfterParentImport` runs the deletion and timestamp stages for a prepared parented layer. Pass the deletion names emitted by the transport reader, including their leading `\Files\`, and the cached directories in import order. The caller must have completed the parent filesystem setup. The standalone importer does not yet perform that setup.

`WcStorageFilter.AttachInstance(path, WcStorageFilterInstance.Inner, out bool created)` ensures an existing path’s volume has the named WCIFS instance on either server version. Use `Outer` for the outer instance. It returns a signed HRESULT. A successful call with `created == false` found an existing instance or raced with another successful attachment. This stage precedes the WCIFS identity and per-layer operations.

`WcStorageSandboxStubSelection.ScanDirectory` takes a source directory, a target directory, the expand-directories flag, the first prepared layer’s flags, and a visitor. It calls the visitor for each candidate in Windows enumeration order before advancing the search. Each candidate carries its source name and attributes, target path, and the target-open result when probed. Stub creation is a later stage.
