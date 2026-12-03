using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ClaudeChanges.Data
{
    internal sealed class SetRecord
    {
        public string Id;
        public string Session;
        public string Title;
        public string Cwd;
        public DateTime Time;
        public List<FileRecord> Files = new List<FileRecord>();
    }

    internal sealed class FileRecord
    {
        public string Rel;
        public string Base;          // blob id | "HEAD" | "empty"
        public string Status;        // porcelain XY when the set was recorded
        public long TouchedTicks;    // UTC last-write ticks when the set was recorded
    }

    /// <summary>
    /// Files in &lt;git-dir&gt;/claude-review/ (never tracked by git):
    ///   turns.jsonl    one change set per line, appended by ~/.claude/vs-review/track.ps1
    ///   reviewed.json  review marks written by this extension
    ///   hidden.json    sets removed from / cleared out of the history by this extension
    /// </summary>
    internal sealed class StateStore
    {
        public string StateDir { get; }
        public string TurnsFile => Path.Combine(StateDir, "turns.jsonl");
        private string ReviewedFile => Path.Combine(StateDir, "reviewed.json");
        private string HiddenFile => Path.Combine(StateDir, "hidden.json");

        private Dictionary<string, long> _reviewed = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private HashSet<string> _removed = new HashSet<string>();
        private DateTime _clearedBefore = DateTime.MinValue;

        public StateStore(string stateDir)
        {
            StateDir = stateDir;
            LoadReviewed();
            LoadHidden();
        }

        public List<SetRecord> LoadSets(int maxSets)
        {
            var sets = new List<SetRecord>();
            if (!File.Exists(TurnsFile)) return sets;
            string[] lines;
            try
            {
                using (var fs = new FileStream(TurnsFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8))
                    lines = sr.ReadToEnd().Split('\n');
            }
            catch (IOException) { return sets; }

            for (int i = lines.Length - 1; i >= 0 && sets.Count < maxSets; i--)
            {
                var line = lines[i].Trim();
                if (line.Length == 0) continue;
                var set = ParseSet(line);
                if (set == null || _removed.Contains(set.Id) || set.Time <= _clearedBefore) continue;
                sets.Add(set);
            }
            return sets; // newest first
        }

        private static SetRecord ParseSet(string line)
        {
            try
            {
                var o = JObject.Parse(line);
                var set = new SetRecord
                {
                    Id = (string)o["id"],
                    Session = (string)o["session"] ?? "",
                    Title = (string)o["title"] ?? "",
                    Cwd = (string)o["cwd"] ?? "",
                    Time = ParseTime(o["time"]),
                };
                if (string.IsNullOrEmpty(set.Id)) return null;
                if (o["files"] is JArray files)
                {
                    foreach (var f in files.OfType<JObject>())
                    {
                        var rel = (string)f["rel"];
                        if (string.IsNullOrEmpty(rel)) continue;
                        set.Files.Add(new FileRecord
                        {
                            Rel = rel,
                            Base = (string)f["base"] ?? "HEAD",
                            Status = (string)f["status"] ?? "",
                            TouchedTicks = (long?)f["touchedTicks"] ?? 0,
                        });
                    }
                }
                return set;
            }
            catch (JsonException) { return null; }
        }

        private static DateTime ParseTime(JToken t)
        {
            if (t == null) return DateTime.MinValue;
            if (t.Type == JTokenType.Date) return ((DateTime)t).ToLocalTime();
            return DateTimeOffset.TryParse((string)t, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.LocalDateTime : DateTime.MinValue;
        }

        // ---------------- review marks: key = setId|rel -> file write ticks when marked
        private void LoadReviewed()
        {
            try
            {
                if (File.Exists(ReviewedFile))
                    _reviewed = JsonConvert.DeserializeObject<Dictionary<string, long>>(File.ReadAllText(ReviewedFile))
                                ?? new Dictionary<string, long>();
                _reviewed = new Dictionary<string, long>(_reviewed, StringComparer.OrdinalIgnoreCase);
            }
            catch { _reviewed = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase); }
        }

        public bool IsReviewed(string setId, string rel, long currentTicks) =>
            _reviewed.TryGetValue(setId + "|" + rel, out var t) && t == currentTicks;

        public void SetReviewed(string setId, string rel, long currentTicks, bool reviewed)
        {
            var key = setId + "|" + rel;
            if (reviewed) _reviewed[key] = currentTicks; else _reviewed.Remove(key);
        }

        public void SaveReviewed(IEnumerable<string> liveSetIds)
        {
            var live = new HashSet<string>(liveSetIds);
            var keep = _reviewed.Where(kv => live.Contains(kv.Key.Split('|')[0])).ToDictionary(kv => kv.Key, kv => kv.Value);
            WriteJson(ReviewedFile, keep);
        }

        // ---------------- removed / cleared sets
        private void LoadHidden()
        {
            try
            {
                if (!File.Exists(HiddenFile)) return;
                var o = JObject.Parse(File.ReadAllText(HiddenFile));
                _removed = new HashSet<string>((o["removed"] as JArray)?.Select(x => (string)x) ?? Enumerable.Empty<string>());
                _clearedBefore = ParseTime(o["clearedBefore"]);
            }
            catch { }
        }

        public void RemoveSet(string id)
        {
            _removed.Add(id);
            SaveHidden();
        }

        public void ClearHistory(DateTime newestSetTime)
        {
            _clearedBefore = newestSetTime > _clearedBefore ? newestSetTime : DateTime.Now;
            _removed.Clear();
            SaveHidden();
        }

        private void SaveHidden() =>
            WriteJson(HiddenFile, new JObject
            {
                ["clearedBefore"] = _clearedBefore == DateTime.MinValue ? null : new DateTimeOffset(_clearedBefore).ToString("o"),
                ["removed"] = new JArray(_removed),
            });

        private void WriteJson(string path, object value)
        {
            try
            {
                Directory.CreateDirectory(StateDir);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(value, Formatting.Indented), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
