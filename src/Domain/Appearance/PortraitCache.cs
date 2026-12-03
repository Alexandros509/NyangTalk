using System;
using System.Collections.Generic;
using System.Linq;

namespace NyangTalk.Domain.Appearance
{
    /// <summary>A cat look: skin + hat identifiers as read by the game component (70-SPEC 2.2).</summary>
    public sealed class AppearanceKey : IEquatable<AppearanceKey>
    {
        public readonly string Skin;
        public readonly string Hat;
        public AppearanceKey(string skin, string hat) { Skin = skin ?? ""; Hat = hat ?? ""; }
        public string Id { get { return Skin + "|" + Hat; } }
        public bool Equals(AppearanceKey o) { return o != null && o.Skin == Skin && o.Hat == Hat; }
        public override bool Equals(object obj) { return Equals(obj as AppearanceKey); }
        public override int GetHashCode() { return Id.GetHashCode(); }
    }

    /// <summary>The part of a picture that is not transparent, as fractions of the picture side (x, y, width, height).</summary>
    public sealed class VisibleBox
    {
        public double X, Y, W, H;
        public VisibleBox() { }
        public VisibleBox(double x, double y, double w, double h) { X = x; Y = y; W = w; H = h; }

        /// <summary>
        /// Medians of the cat pictures made by the game component, measured on 2026-12-03 from 62 pictures of each kind
        /// (128×128, alpha ≥ 32). Used until this PC has pictures of its own to measure.
        /// </summary>
        public static readonly VisibleBox MeasuredFull = new VisibleBox(0.5234375 - 0.8125 / 2, 0.5625 - 0.484375 / 2, 0.8125, 0.484375);
        public static readonly VisibleBox MeasuredFace = new VisibleBox(0.52734375 - 0.8828125 / 2, 0.5625 - 0.421875 / 2, 0.8828125, 0.421875);

        public double[] ToArray() { return new[] { X, Y, W, H }; }
        public static VisibleBox FromArray(IList<double> a)
        {
            if (a == null || a.Count != 4 || a.Any(v => double.IsNaN(v) || v < 0 || v > 1) || a[2] <= 0 || a[3] <= 0) return null;
            return new VisibleBox(a[0], a[1], a[2], a[3]);
        }
    }

    public sealed class PortraitEntry
    {
        public AppearanceKey Key;
        public string File;          // path of the kept picture (the adapter decides where)
        public DateTime CreatedUtc;
        public VisibleBox Box;       // measured visible part of the full picture, null when unknown
        public VisibleBox FaceBox;   // the same for the face-only companion picture
    }

    /// <summary>A person's place in the kept pictures, for saving and loading.</summary>
    public sealed class PortraitPerson
    {
        public string SteamId;
        public AppearanceKey Look;   // the look last reported for the person
        public AppearanceKey Good;   // the look of the last picture made successfully for the person
        public DateTime SeenUtc;
    }

    /// <summary>
    /// Policy for cat portraits (70-SPEC 2.2, 2026-12-03): one render per look; each person keeps the last picture made
    /// successfully, through leaving, disconnects, room changes and restarts; a replaced picture nobody uses any more is
    /// removed after 30 s; people not seen again within the record retention lose their pictures; "고양이 그림 지우기"
    /// removes everything. Turning the character display off removes nothing. File I/O happens in the adapter.
    /// </summary>
    public sealed class PortraitCache
    {
        public static readonly TimeSpan ReplaceGrace = TimeSpan.FromSeconds(30);
        private readonly Dictionary<AppearanceKey, PortraitEntry> _byKey = new Dictionary<AppearanceKey, PortraitEntry>();
        private readonly Dictionary<string, AppearanceKey> _person = new Dictionary<string, AppearanceKey>(StringComparer.Ordinal);
        private readonly Dictionary<string, PortraitEntry> _lastGood = new Dictionary<string, PortraitEntry>(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTime> _seen = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        private readonly HashSet<AppearanceKey> _requested = new HashSet<AppearanceKey>();
        private readonly Dictionary<AppearanceKey, DateTime> _unusedSince = new Dictionary<AppearanceKey, DateTime>();

        /// <summary>Counts changes that must be saved (pictures, looks, people); "seen" times alone do not count.</summary>
        public int Changes { get; private set; }

        /// <summary>Records a person's current look. Returns true if a new render is needed for that look.</summary>
        public bool SetLook(string steamId, AppearanceKey key, DateTime nowUtc)
        {
            _seen[steamId] = nowUtc;
            AppearanceKey old;
            if (!_person.TryGetValue(steamId, out old) || !old.Equals(key)) { _person[steamId] = key; Changes++; }
            PortraitEntry ready;
            if (_byKey.TryGetValue(key, out ready))
            {
                PortraitEntry had;
                if (!_lastGood.TryGetValue(steamId, out had) || had != ready) { _lastGood[steamId] = ready; Changes++; }
            }
            MarkUnused(nowUtc);
            if (ready != null || _requested.Contains(key)) return false;
            _requested.Add(key);
            return true;
        }

        public PortraitEntry OnRendered(AppearanceKey key, string file, DateTime nowUtc)
        {
            _requested.Remove(key);
            var e = new PortraitEntry { Key = key, File = file, CreatedUtc = nowUtc };
            _byKey[key] = e;
            foreach (var kv in _person.Where(p => p.Value.Equals(key)).ToList()) _lastGood[kv.Key] = e;
            Changes++;
            MarkUnused(nowUtc);
            return e;
        }

        /// <summary>Render failure keeps whatever the person had before.</summary>
        public void OnRenderFailed(AppearanceKey key) { _requested.Remove(key); }

        /// <summary>Picture to draw, or null → initial-letter circle (only people who never had a picture).</summary>
        public PortraitEntry For(string steamId)
        {
            if (steamId == null) return null;
            AppearanceKey k;
            PortraitEntry e;
            if (_person.TryGetValue(steamId, out k) && _byKey.TryGetValue(k, out e)) return e;
            return _lastGood.TryGetValue(steamId, out e) ? e : null;
        }

        /// <summary>The kept picture of a look, or null.</summary>
        public PortraitEntry Entry(AppearanceKey key) { PortraitEntry e; return key != null && _byKey.TryGetValue(key, out e) ? e : null; }

        public IEnumerable<PortraitEntry> Entries { get { return _byKey.Values; } }

        /// <summary>A kept picture whose file disappeared: forget it so the next report makes or brings a new one.</summary>
        public void Forget(AppearanceKey key)
        {
            PortraitEntry e;
            if (key == null || !_byKey.TryGetValue(key, out e)) return;
            _byKey.Remove(key);
            _unusedSince.Remove(key);
            foreach (var id in _lastGood.Where(p => p.Value == e).Select(p => p.Key).ToList()) _lastGood.Remove(id);
            Changes++;
        }

        /// <summary>Pictures nobody uses any more (replaced, or their people forgotten) are removed 30 s after that happened.</summary>
        public List<string> Sweep(DateTime nowUtc)
        {
            MarkUnused(nowUtc);
            var files = new List<string>();
            foreach (var kv in _unusedSince.ToList())
            {
                var key = kv.Key;
                if (nowUtc - kv.Value < ReplaceGrace) continue;
                files.Add(_byKey[key].File);
                _byKey.Remove(key);
                _unusedSince.Remove(key);
                Changes++;
            }
            return files;
        }

        /// <summary>Notes when each picture stopped being used, so the 30 s count from the replacement itself.</summary>
        private void MarkUnused(DateTime nowUtc)
        {
            var used = new HashSet<AppearanceKey>(_person.Values);
            foreach (var e in _lastGood.Values) used.Add(e.Key);
            foreach (var key in _byKey.Keys)
            {
                if (used.Contains(key)) _unusedSince.Remove(key);
                else if (!_unusedSince.ContainsKey(key)) _unusedSince[key] = nowUtc;
            }
        }

        /// <summary>People not seen again within the retention period are forgotten; their pictures then go through <see cref="Sweep"/>.</summary>
        public int Prune(DateTime nowUtc, int retentionDays)
        {
            if (retentionDays <= 0) return 0;
            var limit = nowUtc.AddDays(-retentionDays);
            var gone = _seen.Where(p => p.Value < limit).Select(p => p.Key).ToList();
            foreach (var id in gone) { _seen.Remove(id); _person.Remove(id); _lastGood.Remove(id); }
            if (gone.Count > 0) { Changes++; MarkUnused(nowUtc); }
            return gone.Count;
        }

        /// <summary>"고양이 그림 지우기": every kept picture goes (returns the files to delete).</summary>
        public List<string> Clear()
        {
            var files = _byKey.Values.Select(e => e.File).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            _byKey.Clear(); _person.Clear(); _requested.Clear(); _lastGood.Clear(); _seen.Clear(); _unusedSince.Clear();
            Changes++;
            return files;
        }

        public int RenderedCount { get { return _byKey.Count; } }

        /// <summary>Median visible part of the kept pictures (full or face-only), or null when none was measured.</summary>
        public VisibleBox MedianBox(bool face)
        {
            var boxes = _byKey.Values.Select(e => face ? e.FaceBox : e.Box).Where(b => b != null).ToList();
            if (boxes.Count == 0) return null;
            Func<Func<VisibleBox, double>, double> med = f => { var v = boxes.Select(f).OrderBy(x => x).ToList(); return v[(v.Count - 1) / 2]; };
            double w = med(b => b.W), h = med(b => b.H), cx = med(b => b.X + b.W / 2), cy = med(b => b.Y + b.H / 2);
            return new VisibleBox(cx - w / 2, cy - h / 2, w, h);
        }

        // ---------------------------------------------------------------- saving

        public List<PortraitPerson> People
        {
            get
            {
                return _seen.Keys.Concat(_person.Keys).Concat(_lastGood.Keys).Distinct(StringComparer.Ordinal).Select(id =>
                {
                    AppearanceKey look; PortraitEntry good; DateTime seen;
                    _person.TryGetValue(id, out look); _lastGood.TryGetValue(id, out good); _seen.TryGetValue(id, out seen);
                    return new PortraitPerson { SteamId = id, Look = look, Good = good == null ? null : good.Key, SeenUtc = seen };
                }).ToList();
            }
        }

        /// <summary>Puts back saved pictures and people (start-up). Entries without a file are skipped by the caller.</summary>
        public void Restore(IEnumerable<PortraitEntry> entries, IEnumerable<PortraitPerson> people)
        {
            foreach (var e in entries) if (e != null && e.Key != null && e.File != null) _byKey[e.Key] = e;
            foreach (var p in people)
            {
                if (p == null || string.IsNullOrEmpty(p.SteamId)) continue;
                _seen[p.SteamId] = p.SeenUtc;
                if (p.Look != null) _person[p.SteamId] = p.Look;
                PortraitEntry good;
                if (p.Good != null && _byKey.TryGetValue(p.Good, out good)) _lastGood[p.SteamId] = good;
            }
        }
    }
}
