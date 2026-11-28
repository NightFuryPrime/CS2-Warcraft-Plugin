using CounterStrikeSharp.API.Modules.Timers;
using Microsoft.CodeAnalysis;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using WarcraftPlugin.Compiler;
using WarcraftPlugin.Models;


namespace WarcraftPlugin.Core
{
    internal class ClassManager
    {
        private readonly Dictionary<string, Type> _classes = [];
        private readonly Dictionary<string, WarcraftClass> _classObjects = [];
        private WarcraftClass[] _cachedClasses;

        private DirectoryInfo _customHeroesFolder;
        private long _customHeroesFilesTimestamp = 0;
        private bool _checkingCustomHeroFiles;
        private Timer _customHeroWatcherTimer;
        private Config _config;
        private HashSet<string> _customHeroResources = new(StringComparer.OrdinalIgnoreCase);

        internal void Initialize(string moduleDirectory, Config config)
        {
            _config = config;
            RegisterDefaultClasses();

            _customHeroesFolder = Directory.CreateDirectory(Path.Combine(moduleDirectory, "CustomHeroes"));
            RegisterCustomClasses();
            TrackCustomClassesChanges();
        }

        private void RegisterCustomClasses()
        {
            var customHeroFiles = Directory.GetFiles(_customHeroesFolder.FullName, "*.cs");

            if (customHeroFiles.Length > 0)
            {
                _customHeroesFilesTimestamp = GetLatestTimestamp(customHeroFiles);

                try
                {
                    Console.WriteLine();
                    Console.ForegroundColor = ConsoleColor.Red;
                    var assembly = CustomHero.CompileAndLoadAssemblies(customHeroFiles);
                    Console.ResetColor();
                    if (assembly != null)
                    {
                        RegisterClasses(assembly);
                    }
                }
                catch
                {
                    Console.ForegroundColor = ConsoleColor.White;
                    Console.Error.WriteLine($"Error compiling and loading custom heroes");
                }
                finally
                {
                    Console.WriteLine();
                    Console.ResetColor();
                }
            }

            LoadCustomHeroResources();
        }

        private void RegisterDefaultClasses()
        {
            RegisterClasses(Assembly.GetExecutingAssembly());
        }

        private void RegisterClasses(Assembly assembly)
        {
            var heroClasses = assembly.GetTypes()
                .Where(t =>
                    t.Namespace == "WarcraftPlugin.Classes" && // Ensure it’s in the right namespace
                    t.IsClass &&                             // Ensure it's a class
                    !t.IsAbstract &&                         // Exclude abstract classes
                    typeof(WarcraftClass).IsAssignableFrom(t) // Ensure it derives from WarcraftClass
                );

            foreach (var heroClass in heroClasses)
            {
                try
                {
                    RegisterClass(heroClass);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[Warcraft] Skipping class '{heroClass.Name}' due to registration error: {ex.Message}");
                }
            }
        }

        private void RegisterClass(Type type)
        {
            if (_config.DeactivatedClasses.Contains(type.Name, StringComparer.InvariantCultureIgnoreCase))
            {
                Console.WriteLine($"Skipping deactivated class: {type.Name}");
                return;
            }

            WarcraftClass heroClass;
            try
            {
                heroClass = InstantiateClass(type);
                heroClass.Register();
            }
            catch (Exception)
            {
                Console.WriteLine($"Error registering class {type.Name}");
                throw;
            }

            if (_config.DeactivatedClasses.Contains(heroClass.InternalName, StringComparer.InvariantCultureIgnoreCase) ||
                _config.DeactivatedClasses.Contains(heroClass.DisplayName, StringComparer.InvariantCultureIgnoreCase) ||
                _config.DeactivatedClasses.Contains(heroClass.LocalizedDisplayName, StringComparer.InvariantCultureIgnoreCase)
                )
            {
                Console.WriteLine($"Skipping deactivated class: {heroClass.DisplayName}");
                return;
            }

            Console.WriteLine($"Registered class: {heroClass.DisplayName}");
            _classes[heroClass.InternalName] = type;
            _classObjects[heroClass.InternalName] = heroClass;
            _cachedClasses = null;
        }

        internal WarcraftClass InstantiateClassByName(string name)
        {
            if (!_classes.ContainsKey(name)) throw new Exception("Race not found: " + name);

            var heroClass = InstantiateClass(_classes[name]);
            heroClass.Register();

            return heroClass;
        }

        internal static WarcraftClass InstantiateClass(Type type)
        {
            WarcraftClass heroClass;
            heroClass = (WarcraftClass)Activator.CreateInstance(type);

            return heroClass;
        }

        private void TrackCustomClassesChanges()
        {
            _customHeroWatcherTimer?.Kill();
            _customHeroWatcherTimer = WarcraftPlugin.Instance.AddTimer(5, () =>
            {
                if (_checkingCustomHeroFiles) return;
                _checkingCustomHeroFiles = true;

                try
                {
                    if (_customHeroesFolder == null || !_customHeroesFolder.Exists)
                        return;

                    var customHeroFiles = Directory.GetFiles(_customHeroesFolder.FullName, "*.cs");
                    if (customHeroFiles.Length > 0)
                    {
                        var latest = GetLatestTimestamp(customHeroFiles);
                        if (_customHeroesFilesTimestamp != latest)
                        {
                            _customHeroesFilesTimestamp = latest;
                            TouchPluginForHotReload();
                        }
                    }
                    else if (_customHeroesFilesTimestamp != 0)
                    {
                        _customHeroesFilesTimestamp = 0;
                        TouchPluginForHotReload();
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Warcraft] Custom hero watcher check skipped: {ex.Message}");
                }
                finally
                {
                    _checkingCustomHeroFiles = false;
                }
            }, TimerFlags.REPEAT);
        }

        private void TouchPluginForHotReload()
        {
            Console.WriteLine("Reloading custom hero files...");
            var dllPath = Path.Combine(_customHeroesFolder.Parent.FullName, "WarcraftPlugin.dll");
            if (!File.Exists(dllPath))
                return;

            try
            {
                File.SetLastWriteTime(dllPath, DateTime.Now);
            }
            catch (IOException ex)
            {
                Console.WriteLine($"[Warcraft] Deferred custom hero reload because plugin DLL is locked: {ex.Message}");
            }
        }

        internal void Dispose()
        {
            _customHeroWatcherTimer?.Kill();
            _customHeroWatcherTimer = null;
            CustomHero.UnloadAssembly();
        }

        internal WarcraftClass[] GetAllClasses()
        {
            if (_classObjects.Count == 0)
            {
                throw new Exception("No warcraft classes registered!!!");
            }

            return _cachedClasses ??= _classObjects.Values.ToArray();
        }

        internal WarcraftClass GetDefaultClass()
        {
            var allClasses = GetAllClasses();
            WarcraftClass defaultClass = null;

            if (_config.DefaultClass != null)
            {
                defaultClass = allClasses.FirstOrDefault(x =>
                    x.InternalName.Equals(_config.DefaultClass, StringComparison.InvariantCultureIgnoreCase) ||
                    x.DisplayName.Equals(_config.DefaultClass, StringComparison.InvariantCultureIgnoreCase) ||
                    x.LocalizedDisplayName.Equals(_config.DefaultClass, StringComparison.InvariantCultureIgnoreCase));
            }

            defaultClass ??= allClasses.First();

            return defaultClass;
        }

        private static long GetLatestTimestamp(string[] files)
        {
            return files.Select(file => File.GetLastWriteTime(file).Ticks).Max();
        }

        private void LoadCustomHeroResources()
        {
            var resources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (_customHeroesFolder.Exists)
            {
                var manifestFiles = Directory.GetFiles(_customHeroesFolder.FullName, "*.resources", SearchOption.AllDirectories).ToList();
                var legacyList = Path.Combine(_customHeroesFolder.FullName, "resources.txt");
                if (File.Exists(legacyList))
                {
                    manifestFiles.Add(legacyList);
                }

                foreach (var manifest in manifestFiles)
                {
                    try
                    {
                        foreach (var rawLine in File.ReadAllLines(manifest))
                        {
                            var trimmed = StripComments(rawLine).Trim();
                            if (string.IsNullOrWhiteSpace(trimmed)) continue;

                            resources.Add(trimmed.Replace('\\', '/'));
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[Warcraft] Failed to read custom hero resource list '{manifest}': {ex.Message}");
                    }
                }
            }

            _customHeroResources = resources;
        }

        private static string StripComments(string line)
        {
            if (string.IsNullOrEmpty(line))
                return string.Empty;

            var span = line;
            var doubleSlash = span.IndexOf("//", StringComparison.Ordinal);
            if (doubleSlash >= 0)
            {
                span = span[..doubleSlash];
            }

            var hashIndex = span.IndexOf('#');
            if (hashIndex >= 0)
            {
                span = span[..hashIndex];
            }

            return span;
        }

        internal IEnumerable<string> GetCustomHeroResources()
        {
            return _customHeroResources;
        }
    }
}
