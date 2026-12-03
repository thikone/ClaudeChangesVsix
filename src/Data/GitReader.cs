using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ClaudeChanges.Data
{
    internal sealed class GitResult
    {
        public int ExitCode;
        public string Output;
        public byte[] Bytes;
    }

    internal sealed class DiffStat
    {
        public int Added;
        public int Removed;
        public int FirstLine = 1;
        public bool Binary;
        public static readonly DiffStat None = new DiffStat();
    }

    /// <summary>
    /// Read-only git access. Every call uses --no-optional-locks so it never rewrites .git/index.
    /// This class intentionally has no method that stages, commits, checks out or discards anything.
    /// </summary>
    internal static class GitReader
    {
        private static string _git;

        public static string GitExecutable
        {
            get
            {
                if (_git != null) return _git;
                var configured = ClaudeChangesPackage.Options?.GitExecutable;
                if (!string.IsNullOrWhiteSpace(configured) && configured != "git" && File.Exists(configured)) return _git = configured;
                foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
                {
                    try
                    {
                        var p = Path.Combine(dir.Trim(), "git.exe");
                        if (File.Exists(p)) return _git = p;
                    }
                    catch { }
                }
                // Git bundled with Visual Studio
                var ide = Path.GetDirectoryName(Process.GetCurrentProcess().MainModule.FileName);
                var bundled = Path.Combine(ide, @"CommonExtensions\Microsoft\TeamFoundation\Team Explorer\Git\cmd\git.exe");
                return _git = File.Exists(bundled) ? bundled : "git.exe";
            }
        }

        public static void ResetExecutable() => _git = null;

        public static GitResult Run(string workDir, IEnumerable<string> args, bool binary = false, string stdin = null)
        {
            var all = new List<string> { "--no-optional-locks", "-c", "core.quotepath=false" };
            all.AddRange(args);
            var psi = new ProcessStartInfo(GitExecutable, string.Join(" ", all.Select(Quote)))
            {
                WorkingDirectory = workDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                RedirectStandardInput = stdin != null,
            };
            psi.EnvironmentVariables["GIT_OPTIONAL_LOCKS"] = "0";
            psi.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
            using (var p = Process.Start(psi))
            {
                var errTask = p.StandardError.ReadToEndAsync();
                if (stdin != null)
                {
                    // Write asynchronously: git may produce output before it has read all input.
                    var input = new UTF8Encoding(false).GetBytes(stdin);
                    System.Threading.Tasks.Task.Run(() =>
                    {
                        try { p.StandardInput.BaseStream.Write(input, 0, input.Length); p.StandardInput.Close(); } catch { }
                    });
                }
                var result = new GitResult();
                if (binary)
                {
                    using (var ms = new MemoryStream())
                    {
                        p.StandardOutput.BaseStream.CopyTo(ms);
                        result.Bytes = ms.ToArray();
                    }
                }
                else
                {
                    result.Output = p.StandardOutput.ReadToEnd();
                }
                p.WaitForExit();
                errTask.Wait();
                result.ExitCode = p.ExitCode;
                return result;
            }
        }

        private static string Quote(string a)
        {
            if (a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return a;
            var sb = new StringBuilder("\"");
            int backslashes = 0;
            foreach (var c in a)
            {
                if (c == '\\') { backslashes++; continue; }
                if (c == '"') { sb.Append('\\', backslashes * 2 + 1); sb.Append('"'); backslashes = 0; continue; }
                sb.Append('\\', backslashes); backslashes = 0; sb.Append(c);
            }
            sb.Append('\\', backslashes * 2).Append('"');
            return sb.ToString();
        }

        /// <summary>Root and absolute git dir for a directory, or null when it is not in a work tree.</summary>
        public static (string Root, string GitDir) FindRepo(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return (null, null);
            var r = Run(dir, new[] { "rev-parse", "--show-toplevel", "--absolute-git-dir" });
            if (r.ExitCode != 0) return (null, null);
            var lines = r.Output.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToArray();
            if (lines.Length < 2) return (null, null);
            return (Path.GetFullPath(lines[0]), Path.GetFullPath(lines[1]));
        }

        /// <summary>Dirty files: repo-relative path (forward slashes) -> XY status ("??" = untracked).</summary>
        public static Dictionary<string, string> Status(string root, IEnumerable<string> rels = null)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var args = new List<string> { "status", "--porcelain=v1", "-z", "-uall" };
            if (rels != null)
            {
                var list = rels.ToList();
                if (list.Count == 0) return map;
                args.Add("--");
                args.AddRange(list);
            }
            var r = Run(root, args);
            if (r.ExitCode != 0) return map;
            var parts = r.Output.Split('\0');
            for (int i = 0; i < parts.Length; i++)
            {
                var e = parts[i];
                if (e.Length < 4) continue;
                var xy = e.Substring(0, 2);
                map[e.Substring(3)] = xy;
                if (xy[0] == 'R' || xy[0] == 'C') i++;
            }
            return map;
        }

        public static bool ObjectExists(string root, string id) =>
            Run(root, new[] { "cat-file", "-e", id }).ExitCode == 0;

        /// <summary>Content of a blob id or a "HEAD:path" spec; null when missing.</summary>
        public static byte[] ReadBlob(string root, string spec)
        {
            var r = Run(root, new[] { "cat-file", "blob", spec }, binary: true);
            return r.ExitCode == 0 ? r.Bytes : null;
        }

        /// <summary>Many blobs in one call (git cat-file --batch). Missing ids are absent from the result.</summary>
        public static Dictionary<string, byte[]> ReadBlobs(string root, IEnumerable<string> ids)
        {
            var result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var list = ids.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (list.Count == 0) return result;
            var r = Run(root, new[] { "cat-file", "--batch" }, binary: true, stdin: string.Join("\n", list) + "\n");
            var b = r.Bytes ?? new byte[0];
            int pos = 0;
            while (pos < b.Length)
            {
                int nl = Array.IndexOf(b, (byte)'\n', pos);
                if (nl < 0) break;
                var header = Encoding.ASCII.GetString(b, pos, nl - pos).Split(' ');
                pos = nl + 1;
                if (header.Length == 3 && long.TryParse(header[2], out var size))
                {
                    if (pos + size > b.Length) break;
                    var content = new byte[size];
                    Buffer.BlockCopy(b, pos, content, 0, (int)size);
                    result[header[0]] = content;
                    pos += (int)size + 1; // trailing LF
                }
            }
            return result;
        }

        private static readonly Regex PairIndex = new Regex(@"(?:^|/)[bw]/(\d+)/");

        /// <summary>
        /// Stats for many base/working pairs in one call. Layout under tempRoot: b/&lt;n&gt;/&lt;name&gt; (base) and
        /// w/&lt;n&gt;/&lt;name&gt; (working copy); a missing side means added/deleted. Returns n -> stats.
        /// </summary>
        public static Dictionary<int, DiffStat> DiffPairs(string tempRoot)
        {
            var result = new Dictionary<int, DiffStat>();
            var r = Run(tempRoot, new[] { "diff", "--no-index", "-U0", "-p", "--numstat", "--no-color", "--no-ext-diff", "--no-renames", "--", "b", "w" });
            if (r.ExitCode != 0 && r.ExitCode != 1) return result;
            var map = new Dictionary<string, DiffStat>(StringComparer.OrdinalIgnoreCase);
            ParseNumstatPatch(r.Output, map);
            foreach (var kv in map)
            {
                var m = PairIndex.Match(kv.Key);
                if (m.Success) result[int.Parse(m.Groups[1].Value)] = kv.Value;
            }
            return result;
        }

        /// <summary>Stats for working-tree files against HEAD, one git call for all of them.</summary>
        public static Dictionary<string, DiffStat> DiffAgainstHead(string root, IList<string> rels)
        {
            var result = new Dictionary<string, DiffStat>(StringComparer.OrdinalIgnoreCase);
            if (rels.Count == 0) return result;
            var args = new List<string> { "diff", "-U0", "-p", "--numstat", "--no-color", "--no-ext-diff", "HEAD", "--" };
            args.AddRange(rels);
            var r = Run(root, args);
            if (r.ExitCode != 0) return result;
            ParseNumstatPatch(r.Output, result);
            return result;
        }

        /// <summary>Stats for one working file against an arbitrary base file (git diff --no-index).</summary>
        public static DiffStat DiffFiles(string workDir, string baseFile, string workFile)
        {
            var r = Run(workDir, new[] { "diff", "--no-index", "-U0", "-p", "--numstat", "--no-color", "--no-ext-diff", "--", baseFile, workFile });
            if (r.ExitCode != 0 && r.ExitCode != 1) return null;
            var map = new Dictionary<string, DiffStat>(StringComparer.OrdinalIgnoreCase);
            ParseNumstatPatch(r.Output, map);
            return map.Values.FirstOrDefault() ?? new DiffStat();
        }

        private static readonly Regex NumstatLine = new Regex(@"^(\d+|-)\t(\d+|-)\t(.+)$");
        private static readonly Regex HunkLine = new Regex(@"^@@ -\S+ \+(\d+)");

        // "git diff --numstat -p" prints all numstat lines first, then the patches.
        private static void ParseNumstatPatch(string output, Dictionary<string, DiffStat> result)
        {
            var order = new List<DiffStat>();
            DiffStat current = null;
            int patchIndex = -1;
            foreach (var raw in output.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                var m = NumstatLine.Match(line);
                if (patchIndex < 0 && m.Success)
                {
                    var st = new DiffStat
                    {
                        Binary = m.Groups[1].Value == "-",
                        Added = m.Groups[1].Value == "-" ? 0 : int.Parse(m.Groups[1].Value),
                        Removed = m.Groups[2].Value == "-" ? 0 : int.Parse(m.Groups[2].Value),
                        FirstLine = 0,
                    };
                    result[NormalizeNumstatPath(m.Groups[3].Value)] = st;
                    order.Add(st);
                    continue;
                }
                if (line.StartsWith("diff --git ", StringComparison.Ordinal))
                {
                    patchIndex++;
                    current = patchIndex < order.Count ? order[patchIndex] : null;
                    continue;
                }
                if (current != null && current.FirstLine == 0)
                {
                    var h = HunkLine.Match(line);
                    if (h.Success) current.FirstLine = Math.Max(1, int.Parse(h.Groups[1].Value));
                }
            }
            foreach (var st in order) if (st.FirstLine == 0) st.FirstLine = 1;
        }

        // Renames appear as "old => new" or "dir/{old => new}/file"; keep the new path.
        private static string NormalizeNumstatPath(string p)
        {
            var brace = Regex.Match(p, @"^(.*)\{(.*) => (.*)\}(.*)$");
            if (brace.Success) return (brace.Groups[1].Value + brace.Groups[3].Value + brace.Groups[4].Value).Replace("//", "/");
            var arrow = p.IndexOf(" => ", StringComparison.Ordinal);
            if (arrow < 0) return p;
            var newSide = p.Substring(arrow + 4);
            return newSide == "/dev/null" ? p.Substring(0, arrow) : newSide;
        }
    }
}
