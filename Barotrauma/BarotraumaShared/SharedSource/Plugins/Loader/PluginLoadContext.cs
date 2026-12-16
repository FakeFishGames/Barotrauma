#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

namespace Barotrauma.Plugins
{
    public class PluginLoadContext : AssemblyLoadContext
    {
        private readonly PluginInfoFile pluginInfoFile;

        /// <summary>
        /// The assembly dependency resolver is a special class provided by dotnet that is used to do 
        /// most of the heavy lifting of dependency resolution, having all the logic that locates the 
        /// right versions of dependencies that need to be loaded.
        /// You can read more on <see href="https://learn.microsoft.com/en-us/dotnet/core/tutorials/creating-app-with-plugin-support"/>
        /// </summary>
        private readonly AssemblyDependencyResolver resolver;

        /// <summary>
        /// Directory of the main plugin assembly, as given by the content package.
        /// </summary>
        private readonly string mainAssemblyDir;

        /// <summary>
        /// Directory of the main plugin assembly, as seen by <see cref="resolver"/>. On Unix the resolver resolves
        /// symlinks (realpath), so this can differ from <see cref="mainAssemblyDir"/>, e.g. on Flatpak Steam.
        /// </summary>
        private readonly string resolvedMainAssemblyDir;

        public PluginLoadContext(PluginInfoFile pluginInfoFile, string? name, bool isCollectible = false) : base(name, isCollectible)
        {
            this.pluginInfoFile = pluginInfoFile;

            // Dependency resolution has the following order in the ALC:
            // 1. Try to get from the Assemblies list
            // 2. Call overriden Load()
            // 3. Look in the default ALC context
            // 4. Resolving event

            string mainAssemblyPath = pluginInfoFile.MainPluginInfo.AssemblyPath.FullPath;
            resolver = new AssemblyDependencyResolver(mainAssemblyPath);

            mainAssemblyDir = System.IO.Path.GetDirectoryName(mainAssemblyPath) ?? "";
            string? resolvedMainAssemblyPath = resolver.ResolveAssemblyToPath(AssemblyName.GetAssemblyName(mainAssemblyPath));

            resolvedMainAssemblyDir = System.IO.Path.GetDirectoryName(resolvedMainAssemblyPath ?? mainAssemblyPath) ?? "";

            Resolving += OnResolving;
            Unloading += OnUnloading;
        }

        /// <summary>
        /// Converts a path returned by <see cref="resolver"/> into the corresponding path under the content package's folder,
        /// so it can be compared against the content package's paths (which may go through symlinks the resolver has resolved).
        /// </summary>
        private string ToContentPackagePath(string resolvedPath)
        {
            string relativePath = System.IO.Path.GetRelativePath(resolvedMainAssemblyDir, resolvedPath);
            return System.IO.Path.GetFullPath(System.IO.Path.Combine(mainAssemblyDir, relativePath));
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // Before proceeding to the rest of the dependency resolution, we !!need!! to first try to resolve this dependency locally,
            // if we don't do this first, we could be resolving an assembly from the default ALC that has a different version, potentially
            // causing weird issues in the future when we, for example, update our nuget packages!

            string? assemblyPath = resolver.ResolveAssemblyToPath(assemblyName);
            if (assemblyPath != null)
            {
                assemblyPath = ToContentPackagePath(assemblyPath);
                if (!PluginLoader.IsAllowedAssemblyPath(pluginInfoFile, assemblyPath))
                { 
                    return null; 
                }

                return LoadFromAssemblyPath(assemblyPath);
            }

            return null;
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            string? libraryPath = resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            if (libraryPath != null)
            {
                libraryPath = ToContentPackagePath(libraryPath);
                if (!PluginLoader.IsAllowedNativeLibraryPath(pluginInfoFile, libraryPath)) 
                { 
                    return IntPtr.Zero; 
                }

                return LoadUnmanagedDllFromPath(libraryPath);
            }

            return IntPtr.Zero;
        }

        private Assembly? OnResolving(AssemblyLoadContext assemblyLoadContext, AssemblyName assemblyName)
        {
            // At this point we failed all resolutions, lets try to see if this assembly is from a content package we depend on

            List<(ContentPackage ContentPackage, Assembly Assembly)> matchingDependencies = [];

            foreach (var loadedPlugin in PluginLoader.LoadedPlugins)
            {
                if (loadedPlugin.PluginLoadContext == this) { continue; }

                Assembly? dependencyAssembly = loadedPlugin.PluginLoadContext.Assemblies
                    .FirstOrDefault(a => AssemblyName.ReferenceMatchesDefinition(a.GetName(), assemblyName));

                if (dependencyAssembly != null)
                {
                    matchingDependencies.Add((loadedPlugin.Info.ContentPackage, dependencyAssembly));
                }
            }

            if (matchingDependencies.Count > 0)
            {
                // Do we actually depend on any of these we found?
                foreach (var matchingDependency in matchingDependencies)
                {
                    if (pluginInfoFile.ContentPackage.Dependencies.Any(d => d.Matches(matchingDependency.ContentPackage)))
                    {
                        // Matched, good to go!
                        return matchingDependency.Assembly;
                    }
                }

                // We found matching dependencies in other content packages, but they weren't explictly marked as dependencies,
                // fail here since the mod developer probably forgot to add an explicit dependency to the content package
                string packagesString = String.Join(", ", matchingDependencies.Select(m => m.ContentPackage.Name));
                DebugConsole.ThrowError($"Content package {pluginInfoFile.ContentPackage.Name} has a plugin assembly that depends " +
                    $"on another plugin assembly defined in another content package, but this content package doesn't explictly " +
                    $"define a dependency to this other content package. Matched content packages: {packagesString}");
            }

            return null;
        }

        private void OnUnloading(AssemblyLoadContext context)
        {
            Resolving -= OnResolving;
            Unloading -= OnUnloading;
        }
    }
}