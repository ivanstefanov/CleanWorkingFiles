using System.Collections.Concurrent;
using System.Text.Json;

namespace CleanWorkingFiles
{
    class Program
    {
        static int Main(string[] args)
        {
            try
            {
                var exeDir = AppContext.BaseDirectory;
                var configPath = Path.Combine(exeDir, "config.json");

                if (!File.Exists(configPath))
                {
                    Console.Error.WriteLine($"Config file not found: {configPath}");
                    return 2;
                }

                var settings = Load(configPath);
                if (!Directory.Exists(settings.Root))
                {
                    Console.Error.WriteLine($"Root does not exist: {settings.Root}");
                    return 2;
                }

                var dirNames = new HashSet<string>(settings.DirectoriesToDelete ?? Array.Empty<string>(),
                                                   StringComparer.OrdinalIgnoreCase);
                var exts = new HashSet<string>((settings.ExtensionsToDelete ?? Array.Empty<string>())
                                                .Select(NormalizeExt),
                                                StringComparer.OrdinalIgnoreCase);
                var excluded = (settings.ExcludePaths ?? Array.Empty<string>())
                                .Select(p => Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                                .ToArray();

                var dirsToDelete = new ConcurrentBag<string>();
                var filesToDelete = new ConcurrentBag<string>();

                int scannedDirs = 0, scannedFiles = 0;

                // === Scan directories
                foreach (var dir in EnumerateDirectoriesSafe(settings.Root))
                {
                    scannedDirs++;
                    if (scannedDirs % 500 == 0)
                    {
                        Console.Write($"\rScanning directories... {scannedDirs:N0}");
                    }

                    if (IsExcluded(dir, excluded)) continue;
                    var name = Path.GetFileName(dir);
                    if (name.Length > 0 && dirNames.Contains(name))
                        dirsToDelete.Add(dir);
                }
                Console.WriteLine($"\rScanning directories... {scannedDirs:N0} (done)");

                // === Scan files
                foreach (var file in EnumerateFilesSafe(settings.Root))
                {
                    scannedFiles++;
                    if (scannedFiles % 1000 == 0)
                    {
                        Console.Write($"\rScanning files... {scannedFiles:N0}");
                    }

                    if (IsExcluded(file, excluded)) continue;
                    var ext = NormalizeExt(Path.GetExtension(file));
                    if (!string.IsNullOrEmpty(ext) && exts.Contains(ext))
                        filesToDelete.Add(file);
                }
                Console.WriteLine($"\rScanning files... {scannedFiles:N0} (done)");

                Console.WriteLine($"\nScan complete. Found {dirsToDelete.Count} directories and {filesToDelete.Count} files to delete.");

                if (dirsToDelete.Count == 0 && filesToDelete.Count == 0)
                {
                    Console.WriteLine("Nothing to delete.");
                    return 0;
                }

                Console.WriteLine("=== Planned deletions ===");
                if (dirsToDelete.Count > 0)
                {
                    Console.WriteLine("\n[Directories]");
                    foreach (var d in dirsToDelete.OrderBy(s => s)) Console.WriteLine(d);
                }

                if (filesToDelete.Count > 0)
                {
                    Console.WriteLine("\n[Files]");
                    foreach (var f in filesToDelete.OrderBy(s => s)) Console.WriteLine(f);
                }

                Console.Write("\nType YES to confirm deletion: ");
                var confirm = Console.ReadLine();
                if (!string.Equals(confirm, "YES", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("Cancelled.");
                    return 0;
                }

                // === Delete files
                Console.WriteLine();
                Console.Write("Deleting files... 0");
                int fDel = 0, fFail = 0;
                int totalFiles = filesToDelete.Count;
                Parallel.ForEach(filesToDelete,
                    new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
                    f =>
                    {
                        if (DeleteFileRobust(f)) Interlocked.Increment(ref fDel);
                        else Interlocked.Increment(ref fFail);

                        int done = fDel + fFail;
                        if (done % 1000 == 0 || done == totalFiles)
                        {
                            Console.Write($"\rDeleting files... {done:N0}/{totalFiles:N0}");
                        }
                    });
                Console.WriteLine($"\rDeleting files... {fDel}/{totalFiles} (done)");

                // === Delete directories
                Console.Write("Deleting directories... 0");
                int dDel = 0, dFail = 0;
                int totalDirs = dirsToDelete.Count;
                int current = 0;
                foreach (var d in dirsToDelete.OrderByDescending(p => p.Length))
                {
                    if (DeleteDirectoryRobust(d)) dDel++; else dFail++;
                    current++;

                    if (current % 50 == 0 || current == totalDirs)
                    {
                        Console.Write($"\rDeleting directories... {current:N0}/{totalDirs:N0}");
                    }
                }
                Console.WriteLine($"\rDeleting directories... {dDel}/{totalDirs} (done)");

                Console.WriteLine($"\nSummary: Files deleted {fDel}, failed {fFail}. Dirs deleted {dDel}, failed {dFail}.");
                return (fFail + dFail) == 0 ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                return 1;
            }
        }

        static Settings Load(string path)
        {
            var json = File.ReadAllText(path);
            var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            var s = JsonSerializer.Deserialize<Settings>(json, opts) ?? throw new Exception("Invalid JSON.");
            return s with
            {
                DirectoriesToDelete = s.DirectoriesToDelete ?? Array.Empty<string>(),
                ExtensionsToDelete = s.ExtensionsToDelete ?? Array.Empty<string>(),
                ExcludePaths = s.ExcludePaths ?? Array.Empty<string>()
            };
        }

        static IEnumerable<string> EnumerateDirectoriesSafe(string root)
        {
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                IEnumerable<string> children;
                try { children = Directory.EnumerateDirectories(current); }
                catch { continue; }

                foreach (var d in children)
                {
                    yield return d;
                    stack.Push(d);
                }
            }
        }

        static IEnumerable<string> EnumerateFilesSafe(string root)
        {
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                IEnumerable<string> files;
                IEnumerable<string> children;
                try
                {
                    files = Directory.EnumerateFiles(current);
                    children = Directory.EnumerateDirectories(current);
                }
                catch { continue; }

                foreach (var f in files) yield return f;
                foreach (var d in children) stack.Push(d);
            }
        }

        static string NormalizeExt(string ext) =>
            string.IsNullOrWhiteSpace(ext) ? string.Empty :
            (ext.StartsWith('.') ? ext : "." + ext);

        static bool IsExcluded(string path, string[] excluded)
        {
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return excluded.Any(e => full.StartsWith(e, StringComparison.OrdinalIgnoreCase));
        }

        static bool DeleteFileRobust(string path)
        {
            try
            {
                var attr = File.GetAttributes(path);
                if ((attr & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(path, attr & ~FileAttributes.ReadOnly);
                File.Delete(path);
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[file fail] {path} -> {ex.Message}");
                return false;
            }
        }

        static bool DeleteDirectoryRobust(string dir)
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        var a = File.GetAttributes(f);
                        if ((a & FileAttributes.ReadOnly) != 0)
                            File.SetAttributes(f, a & ~FileAttributes.ReadOnly);
                    }
                    catch { }
                }
                Directory.Delete(dir, true);
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[dir fail] {dir} -> {ex.Message}");
                return false;
            }
        }
    }
}
