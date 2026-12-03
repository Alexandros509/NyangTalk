using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NyangTalk.Adapters.Storage;
using NyangTalk.Application;
using NyangTalk.Shared;

namespace NyangTalk.Adapters.GameLink
{
    /// <summary>Write-ahead snapshots survive termination. Unknown changes are preserved and stop recovery.</summary>
    public sealed class InstallJournal
    {
        private readonly string _game, _root, _file;
        private readonly IDocumentStore _docs;
        public static Action<string> Checkpoint;
        public InstallJournal(string game, string root, IDocumentStore docs)
        {
            _game = Path.GetFullPath(game); _root = Path.GetFullPath(root); _docs = docs;
            _file = Path.Combine(_root, "install-recovery-" + Payload.Hash(Encoding.UTF8.GetBytes(_game.ToUpperInvariant())).Substring(0, 24) + ".json");
        }
        public bool Pending { get { return File.Exists(_file); } }
        public string CleanupError { get; private set; }
        public void Begin(Dictionary<string, byte[]> before, IDictionary<string, string> after, HashSet<string> originalDirs)
        {
            if (Pending) throw new IOException("unfinished installation requires recovery");
            var folder = Path.Combine(_root, "install-transactions", Guid.NewGuid().ToString("N"));
            PathBoundary.Check(_root, folder); Directory.CreateDirectory(folder);
            var entries = new List<object>(); int i = 0;
            foreach (var item in before)
            {
                PathBoundary.Check(_game, Path.Combine(_game, item.Key));
                var backup = Path.Combine(folder, (i++).ToString("D4") + ".snapshot");
                if (item.Value != null) AtomicFile.WriteAllBytes(backup, item.Value);
                string expected; after.TryGetValue(item.Key, out expected);
                entries.Add(new Dictionary<string, object> { { "path", item.Key }, { "backup", item.Value == null ? null : backup },
                    { "before", item.Value == null ? null : Payload.Hash(item.Value) }, { "after", expected } });
            }
            string broken; var record = _docs.Load(Installer.RecordDoc, out broken);
            if (broken != null) throw new IOException("install record damaged before transaction");
            var document = new Dictionary<string, object> { { "game", _game }, { "phase", "prepared" }, { "folder", folder },
                { "entries", entries }, { "record_before", record }, { "dirs_before", originalDirs.Cast<object>().ToList() } };
            AtomicFile.WriteAllText(_file, Json.Write(document));
            Hit("prepared");
        }
        public static void Hit(string stage) { var checkpoint = Checkpoint; if (checkpoint != null) checkpoint(stage); }

        public bool Recover()
        {
            if (!Pending) return false;
            PathBoundary.Check(_root, _file);
            var data = Encoding.UTF8.GetString(ExchangeFiles.ReadAllBytes(_file, 1024 * 1024)); object value;
            if (!Json.TryParse(data, out value)) throw new IOException("installation recovery journal unreadable");
            var d = Json.Obj(value);
            if (d == null || !string.Equals(Json.Str(d, "game"), _game, StringComparison.OrdinalIgnoreCase)) throw new IOException("installation recovery game path differs");
            if (Json.Str(d, "phase") != "committed")
            {
                var entries = Json.List(d, "entries"); if (entries == null) throw new IOException("recovery entries missing");
                // Validate every item before restoring any, including both the game and snapshot boundaries.
                foreach (var item in entries)
                {
                    var e = Json.Obj(item); if (e == null || Json.Str(e, "path") == null) throw new IOException("invalid recovery entry");
                    var path = Path.Combine(_game, Json.Str(e, "path")); PathBoundary.Check(_game, path);
                    var backup = Json.Str(e, "backup");
                    if (backup != null) { PathBoundary.Check(_root, backup); if (!File.Exists(backup) || Payload.Hash(File.ReadAllBytes(backup)) != Json.Str(e, "before")) throw new IOException("recovery backup differs"); }
                    if (File.Exists(path))
                    {
                        var hash = ModParking.Sha256(path);
                        if (hash != Json.Str(e, "before") && hash != Json.Str(e, "after")) throw new IOException("modified file kept; recovery stopped: " + Json.Str(e, "path"));
                    }
                }
                foreach (var item in entries)
                {
                    var e = Json.Obj(item); var path = Path.Combine(_game, Json.Str(e, "path")); PathBoundary.Check(_game, path);
                    var backup = Json.Str(e, "backup");
                    if (backup == null) { if (File.Exists(path)) File.Delete(path); }
                    else { Directory.CreateDirectory(Path.GetDirectoryName(path)); PathBoundary.Check(_game, path); AtomicFile.WriteAllBytes(path, File.ReadAllBytes(backup)); }
                }
                var original = Json.Obj(d.ContainsKey("record_before") ? d["record_before"] : null) ?? new Dictionary<string, object>();
                if (!_docs.Save(Installer.RecordDoc, original)) throw new IOException("recovered files but install record not saved");
                var existed = new HashSet<string>((Json.List(d, "dirs_before") ?? new List<object>()).OfType<string>(), StringComparer.OrdinalIgnoreCase);
                var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in entries)
                    for (var p = Path.GetDirectoryName(Path.Combine(_game, Json.Str(Json.Obj(item), "path"))); p != null && p.Length > _game.Length; p = Path.GetDirectoryName(p)) dirs.Add(p);
                foreach (var dir in dirs.OrderByDescending(p => p.Length))
                { PathBoundary.Check(_game, dir); if (!existed.Contains(dir) && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); }
            }
            d["phase"] = "committed"; AtomicFile.WriteAllText(_file, Json.Write(d)); Cleanup(d); return true;
        }
        public void Complete()
        {
            if (!Pending) return;
            var d = Json.Obj(Json.Parse(Encoding.UTF8.GetString(ExchangeFiles.ReadAllBytes(_file, 1024 * 1024))));
            d["phase"] = "committed"; AtomicFile.WriteAllText(_file, Json.Write(d));
            try { Cleanup(d); }
            catch (IOException ex) { CleanupError = ex.Message; }
            catch (UnauthorizedAccessException ex) { CleanupError = ex.Message; }
        }
        private void Cleanup(Dictionary<string, object> d)
        {
            foreach (var item in Json.List(d, "entries") ?? new List<object>())
            { var backup = Json.Str(Json.Obj(item), "backup"); if (backup != null) { PathBoundary.Check(_root, backup); if (File.Exists(backup)) File.Delete(backup); } }
            var folder = Json.Str(d, "folder");
            if (folder != null) { PathBoundary.Check(_root, folder); if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder); }
            File.Delete(_file);
        }
    }

    /// <summary>Injected by termination tests; no recovery is run in the interrupted process.</summary>
    public sealed class InstallInterruption : Exception { }
}
