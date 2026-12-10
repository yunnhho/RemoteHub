using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using RemoteHub.Protocol;

namespace RemoteHub.Agent.Helper
{
    public static class Monitors
    {
        /// <summary>Physical-pixel bounds (process is per-monitor DPI aware via app.manifest).</summary>
        public static List<MonitorInfo> Enumerate()
        {
            return Order(Screen.AllScreens.Select(s => new MonitorInfo
            {
                Name = s.DeviceName,
                X = s.Bounds.X,
                Y = s.Bounds.Y,
                Width = s.Bounds.Width,
                Height = s.Bounds.Height,
                Primary = s.Primary,
            }));
        }

        /// <summary>Contract ordering shared with the Agent service heartbeat (MonitorOrdering): primary first, then x, then y, then name (ordinal).</summary>
        public static List<MonitorInfo> Order(IEnumerable<MonitorInfo> monitors)
        {
            var list = monitors.OrderByDescending(m => m.Primary).ThenBy(m => m.X).ThenBy(m => m.Y).ThenBy(m => m.Name, System.StringComparer.Ordinal)
                .Select(m => new MonitorInfo(m)).ToList();
            for (int i = 0; i < list.Count; i++) list[i].Index = i;
            return list;
        }
    }
}
