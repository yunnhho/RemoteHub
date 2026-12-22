using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace RemoteHub.Agent.Service
{
    /// <summary>
    /// Remembers where unfinished uploads left a ".rhpart" (they can be anywhere on the disk) so the service can delete
    /// the ones nobody resumed within <see cref="MaxAge"/>: an abandoned multi-GB part would otherwise fill the disk.
    /// One path (the final file path) per line in %ProgramData%\RemoteHub\parts.txt.
    /// </summary>
    public sealed class PartRegistry
    {
        public static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);
        private static readonly object Gate = new object();
        private readonly string _file;

        public PartRegistry(string file) { _file = file; }

        public void Add(string path) { Change(list => { if (!list.Contains(path, StringComparer.OrdinalIgnoreCase)) list.Add(path); }); }

        public void Remove(string path) { Change(list => list.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase))); }

        /// <summary>
        /// Deletes parts (and their .sha256 records) untouched for <see cref="MaxAge"/>; forgets finished ones. Returns deleted parts.
        /// Never through a link (<see cref="LinkGuard"/>): such a part stays, stays listed and is logged.
        /// </summary>
        public int Sweep(DateTime nowUtc)
        {
            var deleted = 0;
            Change(list => list.RemoveAll(path =>
            {
                var part = path + FileSessionHandler.PartSuffix;
                try
                {
                    bool tooNew;
                    var gone = LinkGuard.DeleteFile(part, nowUtc - MaxAge, out tooNew);
                    if (tooNew) return false;
                    LinkGuard.DeleteFile(path + FileSessionHandler.PartShaSuffix);
                    if (!gone) return true;
                    deleted++;
                    Log.Info("deleted abandoned upload part " + part);
                    return true;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    Log.Warn("cannot clean up " + part, ex);
                    return false;
                }
            }));
            return deleted;
        }

        private void Change(Action<List<string>> change)
        {
            lock (Gate)
            {
                try
                {
                    var list = File.Exists(_file)
                        ? File.ReadAllLines(_file).Where(l => l.Trim().Length > 0).ToList()
                        : new List<string>();
                    change(list);
                    AgentSettings.AtomicWrite(_file, Encoding.UTF8.GetBytes(string.Join("\r\n", list)));
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    Log.Warn("upload part list not updated", ex); // only cleanup bookkeeping: never fail a transfer for it
                }
            }
        }
    }
}
