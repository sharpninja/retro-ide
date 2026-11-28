using System.Reflection;
using System.Runtime.Loader;
using RetroIde.Emulation;

namespace RetroIde.Application.Emulators;

internal sealed class InstalledEmulatorAdapter : IEmulatorAdapterFactory, IEmulatorLaunchRecovery, IDisposable
{
    private BindingLoadContext? _context;
    private readonly IEmulatorAdapterFactory _factory;

    private InstalledEmulatorAdapter(BindingLoadContext context, IEmulatorAdapterFactory factory)
    {
        _context = context;
        _factory = factory;
    }

    internal static InstalledEmulatorAdapter Load(EmulatorBundleStore.InstalledBundle bundle)
    {
        var path = Path.GetFullPath(bundle.EntryPoint("binding"));
        var context = new BindingLoadContext(Path.Combine(bundle.Directory, "files"), path);
        try
        {
            var assembly = context.LoadManagedAssembly(path);
            var factoryType = assembly.ExportedTypes.SingleOrDefault(type => type.IsClass && !type.IsAbstract &&
                typeof(IEmulatorAdapterFactory).IsAssignableFrom(type) && type.GetConstructor(Type.EmptyTypes) is not null);
            if (factoryType is null || Activator.CreateInstance(factoryType) is not IEmulatorAdapterFactory factory)
                throw new InvalidDataException("The installed binding must expose one public parameterless adapter factory.");
            return new InstalledEmulatorAdapter(context, factory);
        }
        catch
        {
            context.Unload();
            throw;
        }
    }

    public ValueTask<AdapterResult<AdapterDescriptor>> DescribeAsync(CancellationToken cancellationToken) =>
        _factory.DescribeAsync(cancellationToken);

    public ValueTask<AdapterResult<IEmulatorSession>> OpenAsync(SessionRequest request, CancellationToken cancellationToken) =>
        _factory.OpenAsync(request, cancellationToken);

    public ValueTask<bool> IsLaunchStoppedAsync(SessionRequest request, SessionIdentity identity, string? authority, CancellationToken cancellationToken) =>
        _factory is IEmulatorLaunchRecovery recovery
            ? recovery.IsLaunchStoppedAsync(request, identity, authority, cancellationToken)
            : ValueTask.FromResult(false);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _context, null) is not { } context)
            return;
        try { (_factory as IDisposable)?.Dispose(); }
        finally { context.Unload(); }
    }

    private sealed class BindingLoadContext(string root, string bindingPath) : AssemblyLoadContext(isCollectible: true)
    {
        private static readonly Assembly Contract = typeof(IEmulatorAdapterFactory).Assembly;
        private readonly AssemblyDependencyResolver _dependencies = new(bindingPath);

        // Bundle removal can follow session close immediately. Windows keeps path-loaded
        // assemblies mapped until the collectible context has been garbage collected.
        internal Assembly LoadManagedAssembly(string path)
        {
            using var stream = File.OpenRead(PackagedPath(path));
            return LoadFromStream(stream);
        }

        protected override Assembly? Load(AssemblyName name)
        {
            if (AssemblyName.ReferenceMatchesDefinition(name, Contract.GetName()))
                return Contract;
            return _dependencies.ResolveAssemblyToPath(name) is { } path ? LoadManagedAssembly(path) : null;
        }

        protected override nint LoadUnmanagedDll(string unmanagedDllName) =>
            _dependencies.ResolveUnmanagedDllToPath(unmanagedDllName) is { } path
                ? LoadUnmanagedDllFromPath(PackagedPath(path)) : default;

        private string PackagedPath(string path)
        {
            var relative = Path.GetRelativePath(ComparisonPath(root), ComparisonPath(path)).Replace('\\', '/');
            if (relative is ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative))
                throw new InvalidDataException("The adapter dependency is outside the installed bundle.");
            return path;
        }

        private static string ComparisonPath(string path)
        {
            if (!OperatingSystem.IsWindows())
                return path;

            // The Windows dependency resolver can return the extended form of an ordinary path.
            var normalized = path.Replace('\\', '/');
            if (normalized.StartsWith("//?/UNC/", StringComparison.OrdinalIgnoreCase))
                return "//" + normalized[8..];
            if (normalized.StartsWith("//?/", StringComparison.Ordinal) && normalized.Length >= 7 &&
                char.IsAsciiLetter(normalized[4]) && normalized[5] == ':' && normalized[6] == '/')
                return normalized[4..];
            return normalized;
        }
    }
}
