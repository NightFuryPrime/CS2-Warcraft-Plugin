using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Collections.Generic;
using System.Runtime.Loader;

namespace WarcraftPlugin.Compiler
{
    internal class CustomHero
    {
        internal static Assembly CompileAndLoadAssemblies(string[] heroFiles)
        {
            if (heroFiles == null || heroFiles.Length == 0)
                return null;

            UnloadAssembly();

            // Parse the C# code into syntax trees
            var syntaxTrees = new List<SyntaxTree>();
            foreach (var heroFile in heroFiles)
            {
                try
                {
                    var syntaxTree = CSharpSyntaxTree.ParseText(File.ReadAllText(heroFile), path: heroFile);
                    syntaxTrees.Add(syntaxTree);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error loading custom hero {heroFile}: {ex.Message}");
                }
            }

            if (syntaxTrees.Count == 0)
                return null;

            // Add shared core + loaded assembly references once without duplicates or leaked metadata handles.
            var references = new List<MetadataReference>();
            var seenLocations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var disposableMetadata = new List<IDisposable>();

            try
            {
                var coreDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
                if (!string.IsNullOrEmpty(coreDir) && Directory.Exists(coreDir))
                {
                    foreach (var dll in Directory.GetFiles(coreDir, "*.dll"))
                    {
                        if (!seenLocations.Add(dll))
                            continue;

                        try
                        {
                            using var peStream = new FileStream(dll, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                            using var peReader = new System.Reflection.PortableExecutable.PEReader(peStream);
                            if (peReader.HasMetadata)
                            {
                                seenNames.Add(Path.GetFileNameWithoutExtension(dll));
                                references.Add(MetadataReference.CreateFromFile(dll));
                            }
                        }
                        catch
                        {
                            // Skip non-PE or inaccessible native binaries.
                        }
                    }
                }

                // Always include current plugin assembly first.
                var pluginAsm = typeof(CustomHero).Assembly;
                if (!string.IsNullOrEmpty(pluginAsm.Location) && seenLocations.Add(pluginAsm.Location))
                {
                    seenNames.Add(pluginAsm.GetName().Name ?? string.Empty);
                    references.Add(MetadataReference.CreateFromFile(pluginAsm.Location));
                }

                foreach (Assembly loadedAssembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var asmName = loadedAssembly.GetName().Name;
                    if (!string.IsNullOrEmpty(asmName) && asmName.Contains("W3CustomHeroes", StringComparison.Ordinal))
                        continue;

                    if (!string.IsNullOrEmpty(loadedAssembly.Location))
                    {
                        if (seenLocations.Add(loadedAssembly.Location) && (string.IsNullOrEmpty(asmName) || seenNames.Add(asmName)))
                            references.Add(MetadataReference.CreateFromFile(loadedAssembly.Location));
                    }
                    else if (string.IsNullOrEmpty(asmName) || seenNames.Add(asmName))
                    {
                        unsafe
                        {
                            if (loadedAssembly.TryGetRawMetadata(out byte* blob, out int length))
                            {
                                var moduleMetadata = ModuleMetadata.CreateFromMetadata((nint)blob, length);
                                var assemblyMetadata = AssemblyMetadata.Create(moduleMetadata);
                                disposableMetadata.Add(assemblyMetadata);
                                disposableMetadata.Add(moduleMetadata);
                                references.Add(assemblyMetadata.GetReference());
                            }
                        }
                    }
                }

                var compilationOptions = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                   .WithGeneralDiagnosticOption(ReportDiagnostic.Suppress);

                var compilation = CSharpCompilation.Create(
                    $"W3CustomHeroes-{Guid.NewGuid()}",
                    syntaxTrees: syntaxTrees,
                    references: references,
                    options: compilationOptions);

                using var memoryStream = new MemoryStream();
                EmitResult result = compilation.Emit(memoryStream);

                if (!result.Success)
                {
                    foreach (var diagnostic in result.Diagnostics)
                    {
                        if (diagnostic.Location.IsInSource)
                        {
                            var lineSpan = diagnostic.Location.GetLineSpan();
                            var fileName = lineSpan.Path;
                            Console.WriteLine($"{fileName}({lineSpan.StartLinePosition.Line + 1},{lineSpan.StartLinePosition.Character + 1}):");
                            Console.WriteLine($"{diagnostic.GetMessage()}");
                            Console.WriteLine();
                        }
                        else
                        {
                            Console.WriteLine(diagnostic.GetMessage());
                        }
                    }
                    return null;
                }

                Console.WriteLine("Loading custom heroes...");
                memoryStream.Seek(0, SeekOrigin.Begin);
                var customLoadContext = new CustomLoadContext();
                return customLoadContext.LoadFromStream(memoryStream);
            }
            finally
            {
                foreach (var disposable in disposableMetadata)
                {
                    disposable.Dispose();
                }
            }
        }

        internal static void UnloadAssembly()
        {
            foreach (var previousAssembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                var name = previousAssembly.GetName().Name;
                if (name != null && name.Contains("W3CustomHeroes", StringComparison.Ordinal))
                {
                    AssemblyLoadContext.GetLoadContext(previousAssembly)?.Unload();
                }
            }
        }

        internal class CustomLoadContext : AssemblyLoadContext
        {
            internal CustomLoadContext() : base(isCollectible: true) { }

            protected override Assembly Load(AssemblyName assemblyName)
            {
                if (string.Equals(assemblyName.Name, "WarcraftPlugin", StringComparison.Ordinal))
                {
                    return typeof(CustomHero).Assembly;
                }
                return AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == assemblyName.Name);
            }
        }
    }
}
