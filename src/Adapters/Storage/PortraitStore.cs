using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using NyangTalk.Application;
using NyangTalk.Domain.Appearance;
using NyangTalk.Shared;

namespace NyangTalk.Adapters.Storage
{
    /// <summary>
    /// Kept cat pictures (70-SPEC 2.2, 2026-12-03): copies of the pictures the game component made, in
    /// &lt;data&gt;\portraits, with the list of looks and people in the document "portraits". Only file names inside that
    /// folder are saved, and nothing outside it is ever deleted. The game's exchange copies stay the component's own.
    /// </summary>
    public sealed class PortraitStore
    {
        public const string DocName = "portraits";
        public const int FormatVersion = 1;
        /// <summary>A pixel counts as part of the cat from this opacity (antialiased edges below it are ignored).</summary>
        public const int VisibleAlpha = 32;

        private readonly IDocumentStore _docs;
        private readonly string _dir;
        /// <summary>Short problem reports for the log (no paths, no Steam IDs).</summary>
        public Action<string> Report = s => { };

        public PortraitStore(IDocumentStore docs, string dir) { _docs = docs; _dir = dir; }

        public string Folder { get { return _dir; } }

        /// <summary>True when the path is a file directly inside the kept-pictures folder.</summary>
        public bool Owns(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try { return string.Equals(Path.GetFullPath(Path.GetDirectoryName(path) ?? "").TrimEnd('\\'), Path.GetFullPath(_dir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }
            catch (ArgumentException) { return false; }
            catch (NotSupportedException) { return false; }
            catch (PathTooLongException) { return false; }
        }

        public static string FileNameFor(AppearanceKey key)
        {
            using (var sha = SHA256.Create())
            {
                var h = sha.ComputeHash(Encoding.UTF8.GetBytes(key.Id));
                return "look-" + string.Concat(h.Take(8).Select(b => b.ToString("x2"))) + ".png";
            }
        }

        // ---------------------------------------------------------------- saving and loading

        /// <summary>
        /// Puts the saved pictures back into <paramref name="cache"/>. A missing, damaged or newer document starts empty;
        /// entries whose file is gone or outside the folder are skipped. Returns the number of pictures restored.
        /// </summary>
        public int Load(PortraitCache cache, DateTime nowUtc)
        {
            string broken;
            var doc = _docs.Load(DocName, out broken);
            if (broken != null) { Report("portraits: saved list damaged, starting empty"); return 0; }
            if (doc == null) { if (!_docs.Exists(DocName)) CleanFolder(cache); return 0; }
            long version = Json.Long(doc, "version", 0);
            if (version != FormatVersion)
            {
                // a newer app's list is left as it is (not saved over) so going back a version loses nothing
                Report("portraits: unknown list format " + version + ", starting empty");
                if (version > FormatVersion) _readOnly = true;
                return 0;
            }
            var entries = new List<PortraitEntry>();
            foreach (var o in Json.List(doc, "looks") ?? new List<object>())
            {
                var d = Json.Obj(o);
                var name = Json.Str(d, "file");
                if (d == null || string.IsNullOrEmpty(name) || name.IndexOfAny(new[] { '\\', '/', ':' }) >= 0) continue;
                var file = Path.Combine(_dir, name);
                if (!File.Exists(file)) continue;
                entries.Add(new PortraitEntry
                {
                    Key = new AppearanceKey(Json.Str(d, "skin"), Json.Str(d, "hat")),
                    File = file,
                    CreatedUtc = Time(Json.Str(d, "created")),
                    Box = Box(d, "box"),
                    FaceBox = File.Exists(PortraitFiles.FaceVariant(file)) ? Box(d, "faceBox") : null
                });
            }
            var people = new List<PortraitPerson>();
            foreach (var o in Json.List(doc, "people") ?? new List<object>())
            {
                var d = Json.Obj(o);
                var id = Json.Str(d, "id");
                if (d == null || string.IsNullOrEmpty(id)) continue;
                // an unreadable time counts as seen now, so a damaged entry is not pruned at the next retention run
                var seen = Time(Json.Str(d, "seen"));
                people.Add(new PortraitPerson { SteamId = id, Look = Look(d, "look"), Good = Look(d, "good"), SeenUtc = seen == DateTime.MinValue ? nowUtc : seen });
            }
            cache.Restore(entries, people);
            CleanFolder(cache);
            return entries.Count;
        }

        /// <summary>
        /// After a list was read correctly (or there never was one): pictures no entry uses — left by a failed delete or
        /// a crash — and unfinished copies are removed. Not run after a damaged or unknown list, so that cannot wipe pictures.
        /// </summary>
        private void CleanFolder(PortraitCache cache)
        {
            int n = DeleteUnlisted(cache);
            if (n > 0) Report("portraits: removed " + n + " unlisted file(s)");
        }

        private bool _readOnly;

        public bool Save(PortraitCache cache)
        {
            if (_readOnly) return true;   // a newer app's list stays untouched (reported once at load)
            var looks = cache.Entries.Where(e => Owns(e.File)).Select(e =>
            {
                var d = new Dictionary<string, object> { { "skin", e.Key.Skin }, { "hat", e.Key.Hat }, { "file", Path.GetFileName(e.File) }, { "created", e.CreatedUtc.ToString("o", CultureInfo.InvariantCulture) } };
                if (e.Box != null) d["box"] = e.Box.ToArray().Cast<object>().ToList();
                if (e.FaceBox != null) d["faceBox"] = e.FaceBox.ToArray().Cast<object>().ToList();
                return (object)d;
            }).ToList();
            var people = cache.People.Select(p =>
            {
                var d = new Dictionary<string, object> { { "id", p.SteamId }, { "seen", p.SeenUtc.ToString("o", CultureInfo.InvariantCulture) } };
                if (p.Look != null) d["look"] = new List<object> { p.Look.Skin, p.Look.Hat };
                if (p.Good != null) d["good"] = new List<object> { p.Good.Skin, p.Good.Hat };
                return (object)d;
            }).ToList();
            return _docs.Save(DocName, new Dictionary<string, object> { { "version", FormatVersion }, { "looks", looks }, { "people", people } });
        }

        private static DateTime Time(string s)
        {
            DateTime t;
            return s != null && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t) ? t : DateTime.MinValue;
        }

        private static AppearanceKey Look(IDictionary<string, object> d, string key)
        {
            var l = Json.List(d, key);
            return l != null && l.Count == 2 ? new AppearanceKey(l[0] as string, l[1] as string) : null;
        }

        private static VisibleBox Box(IDictionary<string, object> d, string key)
        {
            var l = Json.List(d, key);
            if (l == null || l.Count != 4 || l.Any(v => !(v is double || v is long))) return null;
            return VisibleBox.FromArray(l.Select(v => Convert.ToDouble(v, CultureInfo.InvariantCulture)).ToList());
        }

        // ---------------------------------------------------------------- pictures

        /// <summary>
        /// Keeps a copy of a finished picture (and its face companion when present) for <paramref name="key"/>. Returns
        /// null and changes nothing when the source is not a complete readable picture yet (it may still be written).
        /// </summary>
        public PortraitEntry Import(PortraitCache cache, AppearanceKey key, string source, DateTime nowUtc)
        {
            var dest = Path.Combine(_dir, FileNameFor(key));
            VisibleBox box;
            if (!CopyPicture(source, dest, out box)) return null;
            // a face companion left from an earlier copy of this look belongs to another render: make it again
            try { var oldFace = PortraitFiles.FaceVariant(dest); if (File.Exists(oldFace)) File.Delete(oldFace); }
            catch (IOException ex) { Report("portraits: old face copy not replaced (" + ex.GetType().Name + ")"); }
            catch (UnauthorizedAccessException ex) { Report("portraits: old face copy not replaced (" + ex.GetType().Name + ")"); }
            var e = cache.OnRendered(key, dest, nowUtc);
            e.Box = box;
            ImportFace(e, source);
            return e;
        }

        /// <summary>Copies the face-only companion of <paramref name="source"/> once it exists. True when one was added.</summary>
        public bool ImportFace(PortraitEntry e, string source)
        {
            if (e == null || source == null || !Owns(e.File)) return false;
            var from = PortraitFiles.FaceVariant(source);
            var to = PortraitFiles.FaceVariant(e.File);
            if (File.Exists(to) || !File.Exists(from)) return false;
            VisibleBox box;
            if (!CopyPicture(from, to, out box)) return false;
            e.FaceBox = box;
            return true;
        }

        /// <summary>Sources that could not be kept, by path, size and write time: not tried again until the file changes.</summary>
        private readonly HashSet<string> _failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private bool CopyPicture(string source, string dest, out VisibleBox box)
        {
            box = null;
            string stamp;
            try { var info = new FileInfo(source); stamp = source + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            if (_failed.Contains(stamp)) return false;
            string why = Copy(source, dest, out box);
            if (why == null) return true;
            if (why.Length > 0 && _failed.Add(stamp)) Report("portraits: picture not kept (" + why + ")");   // once per file version, no path
            return false;
        }

        /// <summary>Null when kept; "" when the file is still being written (try again); otherwise why it cannot be kept.</summary>
        private string Copy(string source, string dest, out VisibleBox box)
        {
            box = null;
            byte[] bytes;
            try
            {
                using (var fs = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (fs.Length <= 0) return "";
                    if (fs.Length > 4 * 1024 * 1024) return "too large";
                    bytes = new byte[fs.Length];
                    int read = 0, n;
                    while (read < bytes.Length && (n = fs.Read(bytes, read, bytes.Length - read)) > 0) read += n;
                    if (read != bytes.Length) return "";
                }
            }
            catch (IOException) { return ""; }                    // being written by the game component
            catch (UnauthorizedAccessException ex) { return ex.GetType().Name; }
            // an incomplete file is told apart from a broken one by being written again: the stamp then changes
            if (!TryMeasure(bytes, out box)) return "not a readable picture";
            try
            {
                Directory.CreateDirectory(_dir);
                var tmp = dest + ".tmp";
                File.WriteAllBytes(tmp, bytes);
                if (File.Exists(dest)) File.Delete(dest);
                File.Move(tmp, dest);
                return null;
            }
            catch (IOException ex) { return "write " + ex.GetType().Name; }
            catch (UnauthorizedAccessException ex) { return "write " + ex.GetType().Name; }
            catch (NotSupportedException ex) { return "write " + ex.GetType().Name; }
            catch (System.Security.SecurityException ex) { return "write " + ex.GetType().Name; }
        }

        /// <summary>
        /// Deletes kept pictures and their face companions. Only files inside the kept-pictures folder are touched.
        /// Returns how many files were deleted; failures are reported without paths.
        /// </summary>
        public int Delete(IEnumerable<string> files)
        {
            int n = 0;
            foreach (var f in files.Where(Owns).SelectMany(f => new[] { f, PortraitFiles.FaceVariant(f) }).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try { if (File.Exists(f)) { File.Delete(f); n++; } }
                catch (IOException ex) { DeleteFailures++; Report("portraits: delete failed (" + ex.GetType().Name + ")"); }
                catch (UnauthorizedAccessException ex) { DeleteFailures++; Report("portraits: delete failed (" + ex.GetType().Name + ")"); }
            }
            return n;
        }

        /// <summary>Files that could not be deleted so far (they are removed as unlisted at the next start).</summary>
        public int DeleteFailures { get; private set; }

        /// <summary>Removes pictures in the folder that no saved entry uses (left by a crash or an earlier format).</summary>
        public int DeleteUnlisted(PortraitCache cache)
        {
            if (!Directory.Exists(_dir)) return 0;
            var keep = new HashSet<string>(cache.Entries.SelectMany(e => new[] { e.File, PortraitFiles.FaceVariant(e.File) }).Select(Path.GetFileName), StringComparer.OrdinalIgnoreCase);
            string[] all;
            try { all = Directory.GetFiles(_dir); }
            catch (IOException) { return 0; }
            catch (UnauthorizedAccessException) { return 0; }
            return Delete(all.Where(f => !keep.Contains(Path.GetFileName(f))).ToList());
        }

        // ---------------------------------------------------------------- measuring

        /// <summary>Visible (alpha ≥ 32) part of a picture as fractions; false when the bytes are not a readable picture.</summary>
        public static bool TryMeasure(byte[] png, out VisibleBox box)
        {
            box = null;
            try
            {
                using (var ms = new MemoryStream(png))
                using (var img = Image.FromStream(ms))
                {
                    if (img.Width <= 0 || img.Height <= 0 || img.Width > 1024 || img.Height > 1024) return false;   // the component makes 128×128
                    using (var bmp = new Bitmap(img.Width, img.Height, PixelFormat.Format32bppArgb))
                    {
                        using (var g = Graphics.FromImage(bmp)) g.DrawImage(img, 0, 0, img.Width, img.Height);
                        box = Measure(bmp);
                        return true;
                    }
                }
            }
            catch (ArgumentException) { return false; }
            catch (OutOfMemoryException) { return false; }   // GDI+ reports some broken pictures this way
            catch (ExternalException) { return false; }
        }

        public static VisibleBox Measure(Bitmap bmp)
        {
            int w = bmp.Width, h = bmp.Height;
            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            var px = new int[w * h];
            try
            {
                for (int y = 0; y < h; y++) Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), px, y * w, w);
            }
            finally { bmp.UnlockBits(data); }
            int minX = w, minY = h, maxX = -1, maxY = -1;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    if (((px[y * w + x] >> 24) & 0xFF) >= VisibleAlpha)
                    {
                        if (x < minX) minX = x; if (x > maxX) maxX = x;
                        if (y < minY) minY = y; if (y > maxY) maxY = y;
                    }
            if (maxX < 0) return null;
            return new VisibleBox((double)minX / w, (double)minY / h, (double)(maxX - minX + 1) / w, (double)(maxY - minY + 1) / h);
        }
    }
}
