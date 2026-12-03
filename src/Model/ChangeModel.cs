using System;
using System.Collections.Generic;
using System.IO;
using ClaudeChanges.Data;

namespace ClaudeChanges.Model
{
    internal sealed class ChangeSet
    {
        public string Id;
        public string Session;
        public string Title;
        public string Cwd;
        public DateTime Time;
        public bool IsNewest;
        public List<ChangedFile> Files = new List<ChangedFile>();

        public string SessionShort => string.IsNullOrEmpty(Session) ? "" : (Session.Length > 8 ? Session.Substring(0, 8) + "…" : Session);

        public string TimeText
        {
            get
            {
                var today = DateTime.Today;
                if (Time.Date == today) return Time.ToString("HH:mm");
                if (Time.Date == today.AddDays(-1)) return "Yesterday " + Time.ToString("HH:mm");
                return Time.ToShortDateString() + " " + Time.ToString("HH:mm");
            }
        }

        public string ResumeCommand =>
            string.IsNullOrEmpty(Cwd)
                ? $"claude --resume {Session}"
                : $"Set-Location '{Cwd.Replace("'", "''")}'; claude --resume {Session}";
    }

    internal sealed class ChangedFile
    {
        public ChangeSet Set;
        public string Rel;          // forward slashes, repo-relative
        public string Abs;
        public string Base;         // blob id | HEAD | empty
        public string StatusAtSet;
        public long TouchedTicks;

        // Live state
        public string StatusNow;    // null = clean (committed or reverted)
        public bool Exists;
        public long TicksNow;
        public DiffStat Stat = DiffStat.None;
        public bool BaseMissing;    // pre-turn blob was garbage-collected: HEAD is used instead
        public bool Reviewed;
        public bool ChangedSinceClaude;
        public bool ChangedAgainLater;
        public string ProjectName;
        public string ProjectDir;

        public bool Committed => StatusNow == null;
        public string Name => Path.GetFileName(Abs);
        public string RelDir
        {
            get
            {
                var i = Rel.LastIndexOf('/');
                return i < 0 ? "" : Rel.Substring(0, i);
            }
        }

        public string StatusLetter
        {
            get
            {
                var s = StatusNow ?? StatusAtSet ?? "";
                if (s == "??") return "A";
                if (s.Length < 2) return Committed ? "C" : "M";
                if (s[0] == 'R' || s[1] == 'R') return "R";
                if (s[0] == 'D' || s[1] == 'D') return "D";
                if (s[0] == 'A') return "A";
                return "M";
            }
        }

        public string Key => Set.Id + "|" + Rel;
    }
}
