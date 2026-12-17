using System;
using System.IO;
using System.Reflection;

namespace PluginForRevit2022.Core
{
    /// <summary>Разрешает зависимости AerBIM из папки надстройки после отказа CLR.</summary>
    internal static class DependencyResolver
    {
        private static readonly object Sync = new object();
        private static readonly Assembly PluginAssembly = typeof(DependencyResolver).Assembly;
        private static readonly string PluginDirectory = Path.GetDirectoryName(PluginAssembly.Location);
        private static bool _registered;

        internal static void Register()
        {
            lock (Sync)
            {
                if (_registered) return;
                AppDomain.CurrentDomain.AssemblyResolve += Resolve;
                _registered = true;
            }
        }

        private static Assembly Resolve(object sender, ResolveEventArgs args)
        {
            try
            {
                var requested = new AssemblyName(args.Name);
                var requester = args.RequestingAssembly;
                if (!IsBundledName(requested.Name) || (requester != null && !IsPluginRequester(requester))) return null;

                string path = Path.Combine(PluginDirectory, requested.Name + ".dll");
                if (!File.Exists(path)) return null;
                AssemblyName candidate = AssemblyName.GetAssemblyName(path);
                if (!SameIdentity(requested, candidate)) return null;

                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                    if (HasPath(assembly, path))
                        return Report(assembly, requested, requester);

                Assembly resolved = Assembly.LoadFrom(path);
                return HasPath(resolved, path) ? Report(resolved, requested, requester) : null;
            }
            catch (Exception ex)
            {
                PluginLog.Error("dependency.resolve_error", ex);
                return null;
            }
        }

        private static bool IsPluginRequester(Assembly assembly) =>
            assembly == PluginAssembly || (assembly != null && !assembly.IsDynamic &&
                IsBundledName(assembly.GetName().Name) &&
                string.Equals(Path.GetDirectoryName(assembly.Location), PluginDirectory, StringComparison.OrdinalIgnoreCase));

        private static bool HasPath(Assembly assembly, string path) =>
            !assembly.IsDynamic && string.Equals(assembly.Location, path, StringComparison.OrdinalIgnoreCase);

        private static bool SameIdentity(AssemblyName requested, AssemblyName candidate)
        {
            if (!string.Equals(requested.Name, candidate.Name, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(requested.CultureName ?? "", candidate.CultureName ?? "", StringComparison.OrdinalIgnoreCase))
                return false;

            byte[] token = requested.GetPublicKeyToken();
            if (token == null || token.Length == 0) return true;
            byte[] candidateToken = candidate.GetPublicKeyToken();
            if (candidateToken == null || candidateToken.Length != token.Length) return false;
            for (int i = 0; i < token.Length; i++)
                if (token[i] != candidateToken[i]) return false;
            return true;
        }

        private static Assembly Report(Assembly assembly, AssemblyName requested, Assembly requester)
        {
            var resolved = assembly.GetName();
            PluginLog.Info("dependency.resolved", $"{resolved.Name} {resolved.Version} (запрошена {requested.Version}), requester={requester?.GetName().Name ?? "null"}");
            return assembly;
        }

        private static bool IsBundledName(string name)
        {
            switch (name)
            {
                case "EPPlus":
                case "EPPlus.Interfaces":
                case "Microsoft.IO.RecyclableMemoryStream":
                case "System.Buffers":
                case "System.ComponentModel.Annotations":
                case "System.Memory":
                case "System.Numerics.Vectors":
                case "System.Runtime.CompilerServices.Unsafe":
                case "System.Security.Cryptography.Xml":
                    return true;
                default:
                    return false;
            }
        }
    }
}
