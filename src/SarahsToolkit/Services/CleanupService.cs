using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SarahsToolkit.Models;

namespace SarahsToolkit.Services
{
    public class CleanupProgress
    {
        public string Category { get; set; }
        public string CurrentFile { get; set; }
        public long FilesDeleted { get; set; }
        public long BytesFreed { get; set; }
        public long SkippedFiles { get; set; }
        public string SkipKind { get; set; }
    }

    public class ScanResult
    {
        public long Bytes { get; set; }
        public long Files { get; set; }
    }

    public class CleanupService
    {
        public List<CleanupCategory> LoadCategories()
        {
            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Data", "cleanup.json");
                var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                return JsonSerializer.Deserialize<List<CleanupCategory>>(File.ReadAllText(path), opts)
                       ?? new List<CleanupCategory>();
            }
            catch
            {
                // Missing/corrupt cleanup.json must never kill Analyze (or the
                // Quick/Full Clean and post-clean re-analyze paths that route
                // through it). Callers treat an empty list as a load failure
                // and show an error instead of cleaning nothing silently.
                return new List<CleanupCategory>();
            }
        }

        public Task<long> ScanAsync(CleanupCategory cat)
        {
            return Task.Run(() => MeasureCategory(cat).bytes);
        }

        /// <summary>
        /// Measures a category's size AND file count (for determinate progress).
        /// </summary>
        public Task<ScanResult> ScanDetailedAsync(CleanupCategory cat)
        {
            return Task.Run(() =>
            {
                var (bytes, files) = MeasureCategory(cat);
                return new ScanResult { Bytes = bytes, Files = files };
            });
        }

        public Task<long> CleanAsync(IEnumerable<CleanupCategory> cats, IProgress<CleanupProgress> progress, CancellationToken ct)
        {
            return Task.Run(() =>
            {
                long totalBytes = 0;
                long totalFiles = 0;
                long totalSkipped = 0;
                string lastSkipKind = "";

                foreach (var cat in cats)
                {
                    ct.ThrowIfCancellationRequested();
                    Report(progress, cat.Name, "", totalFiles, totalBytes, totalSkipped, lastSkipKind);

                    if (cat.Special == "recyclebin")
                    {
                        PowerShellRunner.RunScript("Clear-RecycleBin -Force -ErrorAction SilentlyContinue", 2);
                        continue;
                    }

                    if (cat.StopServices != null && cat.StopServices.Count > 0)
                    {
                        string names = string.Join(",", cat.StopServices.Select(n => "'" + n.Replace("'", "''") + "'"));
                        PowerShellRunner.RunScript("Stop-Service -Name " + names + " -Force -ErrorAction SilentlyContinue", 1);
                    }

                    try
                    {
                        var exclude = ResolveExcludeDirs(cat);
                        foreach (var rawPath in cat.Paths)
                        {
                            foreach (var search in ResolveSearchPaths(rawPath))
                            {
                                foreach (var file in SafeEnumerateFiles(search.Dir, search.Pattern, exclude))
                                {
                                    ct.ThrowIfCancellationRequested();
                                    try
                                    {
                                        long len = new FileInfo(file).Length;
                                        DeleteWithAclRetry(file);
                                        totalFiles++;
                                        totalBytes += len;
                                        if (totalFiles % 50 == 0)
                                            Report(progress, cat.Name, file, totalFiles, totalBytes, totalSkipped, lastSkipKind);
                                    }
                                    catch (Exception ex)
                                    {
                                        // in use, access denied, or other -> count it with the
                                        // reason instead of silently swallowing it
                                        totalSkipped++;
                                        lastSkipKind = ex is UnauthorizedAccessException ? "access denied"
                                            : ex is IOException ? "in use" : "error";
                                    }
                                }
                            }
                        }
                        // Prune the empty folders the clean left behind,
                        // deepest first — the cleaned roots themselves stay.
                        foreach (var rawPath in cat.Paths)
                        {
                            foreach (var search in ResolveSearchPaths(rawPath))
                                DeleteEmptyDirectories(search.Dir, exclude);
                        }
                    }
                    finally
                    {
                        // Always restart category services, even if the run was
                        // cancelled or blew up mid-category.
                        if (cat.StartServices != null && cat.StartServices.Count > 0)
                        {
                            string names = string.Join(",", cat.StartServices.Select(n => "'" + n.Replace("'", "''") + "'"));
                            PowerShellRunner.RunScript("Start-Service -Name " + names + " -ErrorAction SilentlyContinue", 1);
                        }
                    }
                }

                Report(progress, "Done", "", totalFiles, totalBytes, totalSkipped, lastSkipKind);
                return totalBytes;
            }, ct);
        }

        /// <summary>
        /// Deletes a file, retrying once after resetting its ACL when access is
        /// denied (updaters and crash handlers often leave temp files with
        /// restrictive DACLs that even admins can't delete directly).
        /// </summary>
        private static void DeleteWithAclRetry(string file)
        {
            try
            {
                File.Delete(file);
            }
            catch (UnauthorizedAccessException)
            {
                var fi = new FileInfo(file);
                var acl = fi.GetAccessControl();
                acl.SetAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                    FileSystemRights.FullControl, AccessControlType.Allow));
                fi.SetAccessControl(acl);
                File.Delete(file);
            }
        }

        private static void Report(IProgress<CleanupProgress> progress, string category, string file,
            long files, long bytes, long skipped, string skipKind)
        {
            progress.Report(new CleanupProgress
            {
                Category = category,
                CurrentFile = file,
                FilesDeleted = files,
                BytesFreed = bytes,
                SkippedFiles = skipped,
                SkipKind = skipKind
            });
        }

        private static (long bytes, long files) MeasureCategory(CleanupCategory cat)
        {
            if (cat.Special == "recyclebin") return (0, 0);
            long total = 0;
            long files = 0;
            var exclude = ResolveExcludeDirs(cat);
            foreach (var rawPath in cat.Paths)
            {
                foreach (var search in ResolveSearchPaths(rawPath))
                {
                    foreach (var file in SafeEnumerateFiles(search.Dir, search.Pattern, exclude))
                    {
                        try { total += new FileInfo(file).Length; files++; }
                        catch { }
                    }
                }
            }
            return (total, files);
        }

        private struct SearchPath
        {
            public string Dir;
            public string Pattern;
        }

        private static List<SearchPath> ResolveSearchPaths(string rawPath)
        {
            string expanded = Environment.ExpandEnvironmentVariables(rawPath);
            string dirPart;
            string pattern;
            if (expanded.EndsWith("\\*"))
            {
                dirPart = expanded.Substring(0, expanded.Length - 2);
                pattern = "*";
            }
            else
            {
                dirPart = Path.GetDirectoryName(expanded);
                pattern = Path.GetFileName(expanded);
                if (string.IsNullOrEmpty(pattern)) pattern = "*";
            }
            if (string.IsNullOrEmpty(dirPart)) return new List<SearchPath>();
            return ResolveDirectories(dirPart)
                .Select(d => new SearchPath { Dir = d, Pattern = pattern })
                .ToList();
        }

        // Expands wildcard segments in the middle of a path (e.g. Firefox profiles).
        private static IEnumerable<string> ResolveDirectories(string dirPart)
        {
            int wc = dirPart.IndexOf('*');
            int q = dirPart.IndexOf('?');
            if (q >= 0 && (wc < 0 || q < wc)) wc = q;
            if (wc < 0)
            {
                if (Directory.Exists(dirPart)) yield return dirPart;
                yield break;
            }
            int sepBefore = dirPart.LastIndexOf('\\', wc);
            string parentPart = sepBefore < 0 ? "" : dirPart.Substring(0, sepBefore);
            string rest = dirPart.Substring(sepBefore + 1);
            int sepAfter = rest.IndexOf('\\');
            string wcSegment = sepAfter < 0 ? rest : rest.Substring(0, sepAfter);
            string remainder = sepAfter < 0 ? "" : rest.Substring(sepAfter + 1);
            foreach (var parent in ResolveDirectories(parentPart))
            {
                string[] matches;
                try { matches = Directory.GetDirectories(parent, wcSegment); }
                catch { continue; }
                foreach (var m in matches)
                {
                    string full = string.IsNullOrEmpty(remainder) ? m : m + "\\" + remainder;
                    foreach (var d in ResolveDirectories(full)) yield return d;
                }
            }
        }

        // A directory-junction/symlink cycle inside a cleaned tree used to
        // loop until OOM/hang: every cycle hop re-queues the same subtree.
        // Reparse points are never descended into, and depth is capped, so
        // a cycle terminates instead of looping forever.
        private const int MaxEnumerateDepth = 32;

        private static IEnumerable<string> SafeEnumerateFiles(string dir, string pattern,
            HashSet<string> exclude = null)
        {
            var stack = new Stack<(string Dir, int Depth)>();
            stack.Push((dir, 0));
            while (stack.Count > 0)
            {
                var (current, depth) = stack.Pop();
                if (depth > MaxEnumerateDepth) continue;
                string[] subdirs = Array.Empty<string>();
                string[] files = Array.Empty<string>();
                try { subdirs = Directory.GetDirectories(current); }
                catch { }
                try { files = Directory.GetFiles(current, pattern); }
                catch { }
                foreach (var f in files) yield return f;
                foreach (var d in subdirs)
                {
                    bool isReparse = false;
                    try { isReparse = (File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0; }
                    catch { continue; }
                    if (isReparse) continue;
                    if (exclude != null && exclude.Contains(NormalizeDir(d))) continue;
                    stack.Push((d, depth + 1));
                }
            }
        }

        /// <summary>
        /// Deletes directories left empty by a clean, deepest first, so a
        /// cleaned tree doesn't leave a skeleton of empty folders behind.
        /// Never deletes the cleaned root itself, reparse points, or
        /// excluded directories (e.g. %TEMP%\.net).
        /// </summary>
        private static void DeleteEmptyDirectories(string root, HashSet<string> exclude)
        {
            var dirs = new List<string>();
            var stack = new Stack<(string Dir, int Depth)>();
            stack.Push((root, 0));
            while (stack.Count > 0)
            {
                var (current, depth) = stack.Pop();
                if (depth > MaxEnumerateDepth) continue;
                string[] subdirs = Array.Empty<string>();
                try { subdirs = Directory.GetDirectories(current); }
                catch { }
                foreach (var d in subdirs)
                {
                    bool isReparse = false;
                    try { isReparse = (File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0; }
                    catch { continue; }
                    if (isReparse) continue;
                    if (exclude != null && exclude.Contains(NormalizeDir(d))) continue;
                    dirs.Add(d);
                    stack.Push((d, depth + 1));
                }
            }
            // Deepest first: children are longer paths than their parents.
            dirs.Sort((a, b) => b.Length.CompareTo(a.Length));
            foreach (var d in dirs)
            {
                try
                {
                    if (Directory.Exists(d) && Directory.GetFileSystemEntries(d).Length == 0)
                        Directory.Delete(d);
                }
                catch { }
            }
        }

        private static string NormalizeDir(string dir)
        {
            try { return Path.GetFullPath(dir).TrimEnd('\\'); }
            catch { return dir.TrimEnd('\\'); }
        }

        private static HashSet<string> ResolveExcludeDirs(CleanupCategory cat)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (cat.ExcludeDirs == null) return set;
            foreach (var raw in cat.ExcludeDirs)
            {
                try { set.Add(NormalizeDir(Environment.ExpandEnvironmentVariables(raw))); }
                catch { }
            }
            return set;
        }
    }
}
