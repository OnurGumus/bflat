// Zero mode: the runtime helpers the compiled code calls (RhpNewFast,
// RhpResolveInterfaceMethod, RhpThrowEx...) are C# methods of zerocore marked
// [RuntimeExport("Rhp...")]. ILC roots every export of the system module, so
// each program carried all of them, and everything they call, whether its code
// called them or not: a program that only calls puts had the allocator,
// interface dispatch and throwing in it.
//
// Here the Rhp* exports are compiled in only when the code generator asks for
// them by name: when the code generator's dependency graph marks the external
// symbol RhpNewFast (some compiled code refers to it), zerocore's method of
// that name is added to the graph, exported under the name.
//
// Only Rhp* names: they are the helpers' interface with the code generator.
// zerocore's own exports (ZeroShutdownLibrary...) are called from native code
// ILC doesn't see, so they stay rooted. The scanner (optimized builds) still
// starts from every export: what it sees must include all the code generator
// may compile.
using System;
using System.Collections.Generic;
using System.Reflection;

using ILCompiler;
using ILCompiler.DependencyAnalysis;
using ILCompiler.DependencyAnalysisFramework;

using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

static class ZeroHelperExports
{
    public static bool IsHelperName(string name) => name.StartsWith("Rhp", StringComparison.Ordinal);

    // The Rhp* exports of the system module, by name.
    public static Dictionary<string, MethodDesc> Find(UnmanagedEntryPointsRootProvider systemExports)
    {
        var helpers = new Dictionary<string, MethodDesc>(StringComparer.Ordinal);
        foreach (EcmaMethod method in systemExports.ExportedMethods)
        {
            var attribute = method.GetDecodedCustomAttribute("System.Runtime", "RuntimeExportAttribute");
            if (attribute == null || attribute.Value.FixedArguments.Length == 0)
                continue;
            if (attribute.Value.FixedArguments[0].Value is string name && IsHelperName(name))
                helpers[name] = method;
        }
        return helpers;
    }

    // Interface calls go through RhpInitialDynamicInterfaceDispatch,
    // zerocore's assembly stub (zerocore/native), which calls
    // RhpResolveInterfaceMethod by name where ILC can't see it.
    const string DispatchStub = "RhpInitialDynamicInterfaceDispatch";
    const string DispatchResolver = "RhpResolveInterfaceMethod";

    // Watches the code generator's dependency graph: when compiled code refers
    // to a helper's name (an external symbol), the helper's method becomes a
    // root, exported (hidden) under that name, which the linker binds the
    // references to. ILC keeps the graph private; bflat pins its ILC, and a
    // change there stops the build here or at the link, never silently.
    public static void Install(ILCompiler.Compilation compilation, Dictionary<string, MethodDesc> helpers)
    {
        FieldInfo field = typeof(ILCompiler.Compilation).GetField("_dependencyGraph", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("ILC's Compilation has no _dependencyGraph: zero mode's on-demand helpers need updating for this ILC");
        var graph = (DependencyAnalyzerBase<NodeFactory>)field.GetValue(compilation);
        NodeFactory factory = compilation.NodeFactory;
        var added = new HashSet<string>(StringComparer.Ordinal);
        graph.NewMarkedNode += node =>
        {
            if (node is not ExternSymbolNode symbol)
                return;
            string name = symbol.GetMangledName(factory.NameMangler);
            if (name == DispatchStub)
                name = DispatchResolver;
            if (!helpers.TryGetValue(name, out MethodDesc method) || !added.Add(name))
                return;
            IMethodNode entrypoint = factory.MethodEntrypoint(method, false);
            lock (factory.NodeAliases)
                factory.NodeAliases[entrypoint] = (name, true);
            graph.AddRoot(entrypoint, "zerocore helper the code calls");
        };
    }

    // zerocore's assembly stub for interface calls refers to the resolver by
    // name. lld drops the stub (in a section of its own, zerocore/native) with
    // that reference from an ELF program that makes no interface call; lld-link
    // and ld64 report the undefined name even in what they drop, so for PE and
    // Mach-O programs the resolver stays rooted.
    public static void KeepDispatchResolver(Dictionary<string, MethodDesc> helpers) => helpers.Remove(DispatchResolver);

    // The system module's exports as roots, without the helpers compiled in on
    // demand.
    public sealed class WithoutHelpers : ICompilationRootProvider
    {
        private readonly ICompilationRootProvider _inner;
        private readonly Dictionary<string, MethodDesc> _helpers;
        public WithoutHelpers(ICompilationRootProvider inner, Dictionary<string, MethodDesc> helpers) => (_inner, _helpers) = (inner, helpers);
        public void AddCompilationRoots(IRootingServiceProvider rooter) => _inner.AddCompilationRoots(new Filter(rooter, _helpers));

        sealed class Filter : IRootingServiceProvider
        {
            private readonly IRootingServiceProvider _r;
            private readonly Dictionary<string, MethodDesc> _helpers;
            public Filter(IRootingServiceProvider r, Dictionary<string, MethodDesc> helpers) => (_r, _helpers) = (r, helpers);
            public void AddCompilationRoot(MethodDesc method, string reason, string exportName = null, bool exportHidden = false)
            {
                if (exportName != null && _helpers.ContainsKey(exportName))
                    return;
                _r.AddCompilationRoot(method, reason, exportName, exportHidden);
            }
            public void AddCompilationRoot(TypeDesc type, string reason) => _r.AddCompilationRoot(type, reason);
            public void AddReflectionRoot(TypeDesc type, string reason) => _r.AddReflectionRoot(type, reason);
            public void AddReflectionRoot(MethodDesc method, string reason) => _r.AddReflectionRoot(method, reason);
            public void AddReflectionRoot(FieldDesc field, string reason) => _r.AddReflectionRoot(field, reason);
            public void RootThreadStaticBaseForType(TypeDesc type, string reason) => _r.RootThreadStaticBaseForType(type, reason);
            public void RootGCStaticBaseForType(TypeDesc type, string reason) => _r.RootGCStaticBaseForType(type, reason);
            public void RootNonGCStaticBaseForType(TypeDesc type, string reason) => _r.RootNonGCStaticBaseForType(type, reason);
            public void RootModuleMetadata(ModuleDesc module, string reason) => _r.RootModuleMetadata(module, reason);
            public void RootReadOnlyDataBlob(byte[] data, int alignment, string reason, string exportName, bool exportHidden) => _r.RootReadOnlyDataBlob(data, alignment, reason, exportName, exportHidden);
            public void RootDelegateMarshallingData(DefType type, string reason) => _r.RootDelegateMarshallingData(type, reason);
            public void RootStructMarshallingData(DefType type, string reason) => _r.RootStructMarshallingData(type, reason);
            public void AddCompilationRoot(object o, string reason) => _r.AddCompilationRoot(o, reason);
        }
    }
}
