using System.Collections.Generic;

namespace RemoteHub.Agent.Service
{
    /// <summary>Failed installs per update version; a version is given up after <c>limit</c> failures until <see cref="Clear"/>.</summary>
    internal sealed class InstallFailures
    {
        private readonly int _limit;
        private readonly Dictionary<string, int> _counts = new Dictionary<string, int>();

        public InstallFailures(int limit) { _limit = limit; }

        public bool GaveUp(string version)
        {
            lock (_counts)
            {
                int n;
                return _counts.TryGetValue(version, out n) && n >= _limit;
            }
        }

        /// <summary>Counts one more failure of <paramref name="version"/> and returns the total.</summary>
        public int Record(string version)
        {
            lock (_counts)
            {
                int n;
                _counts.TryGetValue(version, out n);
                _counts[version] = ++n;
                return n;
            }
        }

        public void Clear() { lock (_counts) _counts.Clear(); }
    }
}
