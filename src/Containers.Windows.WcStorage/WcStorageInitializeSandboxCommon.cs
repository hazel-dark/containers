namespace Containers.Windows.WcStorage;

public static partial class WcStorageInitializeSandboxEx
{
    internal static void InitializeFileSystem(string sandboxRoot, ReadOnlySpan<WcStorageLayerDescriptor> layers, uint nestingMode)
    {
        if (layers.IsEmpty)
            throw new ArgumentException("Sandbox initialization requires at least one layer.", nameof(layers));

        var preparedLayers = WcStorageFileLayers.CreateFileSystemDescriptors(layers);
        if (nestingMode is not (0 or 1))
            throw new ArgumentException("The nesting mode must select the inner or outer WCIFS instance.", nameof(nestingMode));

        using var sandbox = WcStorageSandboxStubFiles.Attach(sandboxRoot, preparedLayers, nestingMode, detachTargetOnDispose: true);
        var first = preparedLayers[0];
        var sourceDirectory = first.Path ?? throw new ArgumentException("The first layer requires a Files root.", nameof(layers));
        sandbox.PopulateDirectory(sourceDirectory, sandboxRoot, first.Id, expandDirectories: false, excludeRecycleBin: (first.Flags & WcStorageFileLayers.ExcludeRecycleBin) != 0);
    }
}
